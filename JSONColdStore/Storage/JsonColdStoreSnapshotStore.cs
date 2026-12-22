using System.Globalization;
using System.Text.Json;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreSnapshotStore
{
    private const string SnapshotDirectoryName = "_snapshots";
    private const string LockDirectoryName = "_locks";
    private const string MetadataFileName = "_snapshot.json";

    /// <summary>A snapshot being copied. It is renamed to its final name when it is complete.</summary>
    internal const string IncompletePrefix = ".incomplete-";

    private readonly JsonColdStoreOptions _options;
    private readonly HashSet<string> _recordFolders;

    /// <param name="options">The store's options.</param>
    /// <param name="legacyFolders">The folders of the old layout that hold records of this model.</param>
    internal JsonColdStoreSnapshotStore(
        JsonColdStoreOptions options,
        IReadOnlyCollection<string>? legacyFolders = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _recordFolders = new HashSet<string>(legacyFolders ?? [], StringComparer.Ordinal) { "entities" };
    }

    internal async Task<JsonColdStoreSnapshotResult> CreateSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshotRoot = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options.DatabaseDirectory,
            SnapshotDirectoryName);

        // Only a snapshot's own writer lock holds this, so what is left here is from a snapshot that died.
        foreach (var leftover in Directory.EnumerateDirectories(snapshotRoot, IncompletePrefix + "*"))
            DeleteSnapshotDirectoryIfSafe(leftover);

        var snapshotName = DateTimeOffset.UtcNow.ToString(
            "yyyyMMddHHmmssfffffff",
            CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N");
        var incompleteDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options.DatabaseDirectory,
            SnapshotDirectoryName,
            IncompletePrefix + snapshotName);

        try
        {
            var copiedFiles = 0;
            foreach (var sourceFile in EnumerateSnapshotSourceFiles(_options.DatabaseDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(_options.DatabaseDirectory, sourceFile);
                var targetSegments = relativePath.Split(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
                    incompleteDirectory,
                    targetSegments);

                CreateSafeSnapshotTargetDirectory(incompleteDirectory, targetSegments);
                await CopyFileAsync(sourceFile, targetPath, cancellationToken).ConfigureAwait(false);
                copiedFiles++;
            }

            await WriteMetadataAsync(incompleteDirectory, copiedFiles, cancellationToken).ConfigureAwait(false);

            // The rename is the commit point: before it there is no snapshot, after it a complete one.
            var snapshotDirectory = Path.Combine(snapshotRoot, snapshotName);
            Directory.Move(incompleteDirectory, snapshotDirectory);

            var deletedSnapshots = PruneSnapshots(snapshotRoot);
            return new JsonColdStoreSnapshotResult(
                snapshotDirectory,
                copiedFiles,
                deletedSnapshots);
        }
        catch
        {
            DeleteIncompleteSnapshot(incompleteDirectory);
            throw;
        }
    }

    private async Task WriteMetadataAsync(
        string snapshotDirectory,
        int files,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { files, created = DateTimeOffset.UtcNow });
        await using var target = new FileStream(
            Path.Combine(snapshotDirectory, MetadataFileName),
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await target.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (_options.FsyncOnWrite)
            target.Flush(flushToDisk: true);
    }

    private async Task CopyFileAsync(
        string sourcePath,
        string targetPath,
        CancellationToken cancellationToken)
    {
        if (IsReparsePointStrict(sourcePath))
            throw new JsonColdStoreUnsafePathException("The snapshot source file cannot be a reparse point.");

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var target = new FileStream(
            targetPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
        if (_options.FsyncOnWrite)
            target.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Counts only folders with <c>_snapshot.json</c>: the newest N of them stay, and so does everything
    /// newer than the Nth. Older folders go, those of 0.2.0 without the file too, so a folder that may
    /// be incomplete never pushes out a complete one.
    /// </summary>
    private int PruneSnapshots(string snapshotRoot)
    {
        // Lenient on purpose: pruning only deletes. A folder that can't be looked at ends the pruning with nothing
        // deleted, so what can't be seen is kept, and the snapshot that was just made is not reported as failed.
        try
        {
            return PruneSnapshotsCore(snapshotRoot);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private int PruneSnapshotsCore(string snapshotRoot)
    {
        var folders = Directory.EnumerateDirectories(snapshotRoot)
            .Where(directory => !Path.GetFileName(directory).StartsWith(IncompletePrefix, StringComparison.Ordinal)
                && !JsonColdStoreFileSystem.IsReparsePoint(directory))
            .ToArray();
        var complete = folders
            .Where(directory => JsonColdStoreFileSystem.FileExists(Path.Combine(directory, MetadataFileName)))
            .Select(Path.GetFileName)
            .OrderByDescending(name => name, StringComparer.Ordinal)
            .ToArray();
        var retentionCount = _options.Snapshots.RetentionCount;
        if (complete.Length < retentionCount)
            return 0;

        var oldestKept = complete[retentionCount - 1]!;
        var deleted = 0;
        foreach (var directory in folders)
        {
            if (string.CompareOrdinal(Path.GetFileName(directory), oldestKept) < 0
                && DeleteSnapshotDirectoryIfSafe(directory))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private static void DeleteIncompleteSnapshot(string snapshotDirectory)
    {
        DeleteSnapshotDirectoryIfSafe(snapshotDirectory);
    }

    internal static bool DeleteSnapshotDirectoryIfSafe(string snapshotDirectory)
    {
        try
        {
            if (JsonColdStoreFileSystem.DirectoryExists(snapshotDirectory)
                && !JsonColdStoreFileSystem.IsReparsePoint(snapshotDirectory))
            {
                JsonColdStoreDirectoryGuard.ThrowIfContainsReparsePoint(snapshotDirectory);
                Directory.Delete(snapshotDirectory, recursive: true);
                return true;
            }
        }
        catch (JsonColdStoreUnsafePathException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return false;
    }

    private IEnumerable<string> EnumerateSnapshotSourceFiles(string directory)
    {
        // What cannot be looked at stops the snapshot: a copy without it would look complete.
        foreach (var file in JsonColdStoreDirectoryWalker.EnumerateFiles(
                     directory,
                     "*",
                     IsSkippedSnapshotDirectory,
                     IsLeftOut))
        {
            var isMetadataOfRestoredStore = string.Equals(
                Path.GetRelativePath(directory, file),
                MetadataFileName,
                StringComparison.Ordinal);
            if (!IsTemporaryFile(file) && !isMetadataOfRestoredStore)
                yield return file;
        }
    }

    private static bool IsReparsePointStrict(string path) => JsonColdStoreFileSystem.IsReparsePoint(path);

    // A link beside the store's own folders is left out. One among the records would leave records out of a snapshot
    // that looks complete, so there is none.
    private bool IsLeftOut(string path)
    {
        if (!IsReparsePointStrict(path))
            return false;

        var relative = Path.GetRelativePath(_options.DatabaseDirectory, path);
        if (!_recordFolders.Contains(relative.Split(Path.DirectorySeparatorChar)[0]))
            return true;

        throw new JsonColdStoreUnsafePathException(
            $"The JSONColdStore snapshot was not made: '{relative}' is a link, so the snapshot would be incomplete.");
    }

    private static bool IsSkippedSnapshotDirectory(string directory)
    {
        var name = Path.GetFileName(directory);
        return string.Equals(name, SnapshotDirectoryName, StringComparison.Ordinal)
            || string.Equals(name, LockDirectoryName, StringComparison.Ordinal);
    }

    private static void CreateSafeSnapshotTargetDirectory(
        string snapshotDirectory,
        IReadOnlyList<string> targetSegments)
    {
        if (targetSegments.Count <= 1)
        {
            JsonColdStoreDirectoryGuard.CreateDirectory(snapshotDirectory);
            return;
        }

        JsonColdStoreDirectoryGuard.CreateDirectory(
            snapshotDirectory,
            [.. targetSegments.Take(targetSegments.Count - 1)]);
    }

    private static bool IsTemporaryFile(string path) =>
        Path.GetFileName(path).Contains(".tmp-", StringComparison.Ordinal);
}
