using System.Diagnostics;
using System.Text.Json;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreDatabaseLock : IDisposable
{
    internal const string LockDirectoryName = "_locks";
    internal const string WriterLockFileName = "write.lock";
    internal const string OwnerFileName = "write.owner.json";

    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions LockJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly FileStream _stream;
    private readonly string _lockPath;
    private readonly string? _ownerPath;
    private bool _disposed;

    private JsonColdStoreDatabaseLock(FileStream stream, string lockPath, string? ownerPath)
    {
        _stream = stream;
        _lockPath = lockPath;
        _ownerPath = ownerPath;
    }

    internal static async Task<JsonColdStoreDatabaseLock> AcquireAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        JsonColdStoreDirectoryGuard.CreateDatabaseRoot(options);
        JsonColdStoreDirectoryGuard.CreateDirectory(
            options.DatabaseDirectory,
            LockDirectoryName);

        var lockPath = JsonColdStorePathValidator.GetSafeChildPath(
            options.DatabaseDirectory,
            LockDirectoryName,
            WriterLockFileName);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            lockPath,
            "The JSONColdStore writer lock file cannot be a reparse point.");

        var ownerPath = Path.Combine(Path.GetDirectoryName(lockPath)!, OwnerFileName);
        var stopwatch = Stopwatch.StartNew();
        var delay = InitialRetryDelay;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stream = TryOpen(lockPath, out var busy);
            if (stream is not null)
            {
                var lockInfo = JsonColdStoreLockInfo.Create();
                var lockBytes = JsonSerializer.SerializeToUtf8Bytes(lockInfo, LockJsonOptions);
                try
                {
                    stream.SetLength(0);
                    await stream.WriteAsync(lockBytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);

                    if (OperatingSystem.IsWindows())
                        return new JsonColdStoreDatabaseLock(stream, lockPath, null);

                    // The exclusive flock also blocks readers, so the owner is
                    // published in a plain side file for lock-failure messages.
                    if (PathNamesStream(stream, lockPath))
                    {
                        await File.WriteAllBytesAsync(ownerPath, lockBytes, cancellationToken);
                        return new JsonColdStoreDatabaseLock(stream, lockPath, ownerPath);
                    }

                    // The previous holder unlinked the file after we opened it.
                    await stream.DisposeAsync();
                    continue;
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            }

            // The holder deleted the store and its folder: the next attempt starts a new one.
            if (busy is DirectoryNotFoundException)
            {
                JsonColdStoreDirectoryGuard.CreateDatabaseRoot(options);
                JsonColdStoreDirectoryGuard.CreateDirectory(options.DatabaseDirectory, LockDirectoryName);
            }

            if (stopwatch.Elapsed >= options.WriterLockTimeout)
                throw CreateLockFailure(lockPath, ownerPath, busy!);

            var remaining = options.WriterLockTimeout - stopwatch.Elapsed;
            await Task.Delay(delay < remaining ? delay : remaining, cancellationToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    private static FileStream? TryOpen(string lockPath, out Exception? busy)
    {
        busy = null;
        try
        {
            // .NET takes an exclusive flock on Unix only for FileShare.None; any
            // other share mode takes a shared flock that two writers could both hold.
            return new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                OperatingSystem.IsWindows()
                    ? FileShare.Read | FileShare.Delete
                    : FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous);
        }
        catch (IOException ex)
        {
            busy = ex;
        }
        catch (UnauthorizedAccessException ex)
        {
            busy = ex;
        }

        return null;
    }

    // Dispose unlinks the lock file, so a waiter may have opened and then locked
    // an already-unlinked inode. The flock blocks reading the path, so identity is
    // proven through metadata instead: stamp a random last-write time through our
    // handle and require the path to report that same time.
    private static bool PathNamesStream(FileStream stream, string lockPath)
    {
        var stamp = new DateTime(
            DateTime.UnixEpoch.Ticks + Random.Shared.NextInt64(1, TimeSpan.TicksPerDay * 365),
            DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(stream.SafeFileHandle, stamp);
        // A look that fails is thrown: answered "no", the caller would open the file again and again without a timeout.
        return JsonColdStoreFileSystem.FileExists(lockPath) && File.GetLastWriteTimeUtc(lockPath) == stamp;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownerPath is not null)
            TryDeleteFile(_ownerPath);

        // Unlinked while the lock is still held: once it is released, the file of that name can be the next
        // writer's. On Windows the handle shares deletion for this.
        TryDeleteFile(_lockPath);
        _stream.Dispose();
    }

    private static InvalidOperationException CreateLockFailure(string lockPath, string ownerPath, Exception innerException)
    {
        var owner = TryReadLockOwner(lockPath) ?? TryReadLockOwner(ownerPath);
        var message = owner is null
            ? "The JSONColdStore database writer lock is already held."
            : $"The JSONColdStore database writer lock is already held by process {owner.ProcessId}.";

        return new InvalidOperationException(message, innerException);
    }

    private static JsonColdStoreLockInfo? TryReadLockOwner(string lockPath)
    {
        try
        {
            if (JsonColdStoreDirectoryWalker.IsReparsePoint(lockPath))
                return null;

            using var stream = new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var json = memory.ToArray();
            return JsonSerializer.Deserialize<JsonColdStoreLockInfo>(json, LockJsonOptions);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string lockPath)
    {
        try
        {
            // Deleting a file that isn't there does nothing, so it isn't looked for first.
            File.Delete(lockPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record JsonColdStoreLockInfo(
    int ProcessId,
    string MachineName,
    DateTimeOffset AcquiredAt,
    string ProviderVersion)
{
    internal static JsonColdStoreLockInfo Create() => new(
        Environment.ProcessId,
        Environment.MachineName,
        DateTimeOffset.UtcNow,
        JsonColdStoreProviderInfo.Version);
}
