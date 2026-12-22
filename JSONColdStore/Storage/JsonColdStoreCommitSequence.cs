using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// Lets a reader tell whether a save was applied while it was reading. The journal counts every
/// published save in <c>_transactions/commits.json</c> and keeps a manifest in
/// <c>_transactions/pending/</c> while one is being applied. A read is trusted when no manifest
/// existed before it and the counter and the manifests are unchanged after it.
/// </summary>
internal static class JsonColdStoreCommitSequence
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions CounterJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>Reads without creating anything; a missing counter file is 0.</summary>
    internal static long ReadCount(JsonColdStoreOptions options)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(
            options.DatabaseDirectory,
            "_transactions",
            "commits.json");
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            // The counter is replaced by rename at every commit, and on Windows a look during the swap can fail with
            // "access denied" or a sharing violation. The look, the link check and the read are repeated together, for as
            // long as a writer may be waited for; then the error is thrown with its path. It is never read as "no commits yet".
            // A real link is thrown at once.
            try
            {
                if (!JsonColdStoreFileSystem.FileExists(path))
                    return 0;

                JsonColdStoreFileGuard.ThrowIfReparsePoint(
                    path,
                    "The JSONColdStore commit counter cannot be a reparse point.");
                var counter = JsonSerializer.Deserialize<JsonColdStoreCommitCounter>(
                    JsonColdStoreFileReader.ReadAllBytesShared(path),
                    CounterJsonOptions);
                return counter?.Commits ?? 0;
            }
            catch (FileNotFoundException)
            {
                return 0;
            }
            catch (JsonColdStoreUnsafePathException exception) when (exception.InnerException is null)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                && stopwatch.Elapsed < options.WriterLockTimeout)
            {
                Thread.Sleep(5);
            }
        }
    }

    internal static bool HasPendingManifest(JsonColdStoreOptions options)
    {
        var directory = JsonColdStorePathValidator.GetSafeChildPath(
            options.DatabaseDirectory,
            "_transactions",
            "pending");
        return JsonColdStoreFileSystem.DirectoryExists(directory)
            && Directory.EnumerateFiles(directory, "*.json").Any();
    }

    internal static async Task IncrementAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        var next = new JsonColdStoreCommitCounter(ReadCount(options) + 1);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            options,
            ["_transactions", "commits.json"],
            JsonSerializer.SerializeToUtf8Bytes(next, CounterJsonOptions),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="read"/> until it completes with no save applied around it. It waits
    /// while a save is being applied and repeats the whole read when one was applied during it,
    /// for up to the writer lock timeout.
    /// </summary>
    internal static Task<TResult> ReadConsistentAsync<TResult>(
        JsonColdStoreOptions options,
        Func<CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken) =>
        ReadConsistentAsync(options, read, atStep: null, cancellationToken);

    /// <summary>
    /// The same read, with <paramref name="atStep"/> called between its steps so a test can let a save
    /// happen at each of them.
    /// </summary>
    internal static async Task<TResult> ReadConsistentAsync<TResult>(
        JsonColdStoreOptions options,
        Func<CancellationToken, Task<TResult>> read,
        Action<JsonColdStoreReadStep>? atStep,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(read);

        var stopwatch = Stopwatch.StartNew();
        var delay = InitialRetryDelay;
        Exception? cannotWrite = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var before = ReadCount(options);
            atStep?.Invoke(JsonColdStoreReadStep.AfterFirstCount);
            var pendingBefore = HasPendingManifest(options);
            atStep?.Invoke(JsonColdStoreReadStep.AfterFirstPendingLook);
            if (pendingBefore)
            {
                // A save whose writer is gone is finished here, and the read starts again with a fresh count.
                var (finished, noPermission) = await JsonColdStoreDatabaseSession
                    .TryFinishPendingSaveAsync(options, cancellationToken).ConfigureAwait(false);
                if (finished)
                    continue;

                // Without write access the lock can't be taken, so a writer at work looks the same: wait for it.
                cannotWrite = noPermission ?? cannotWrite;
                if (stopwatch.Elapsed >= options.WriterLockTimeout)
                {
                    throw cannotWrite is null
                        ? new InvalidOperationException("The JSONColdStore store is still being written.")
                        : JsonColdStoreDatabaseSession.CannotFinish(
                            cannotWrite,
                            " This process may not write to the folder, so it can't finish the save itself.");
                }
            }
            else
            {
                TResult result = default!;
                Exception? failure = null;
                try
                {
                    result = await read(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A read that raced a save can fail on a file the save just replaced.
                    failure = ex;
                }

                // Pending first, then the count: a save increments the counter before it removes its
                // manifest, so a manifest seen gone means the count is already higher. The other order
                // can read the old count, lose the manifest to the end of the save, and accept a mixed read.
                atStep?.Invoke(JsonColdStoreReadStep.AfterRead);
                var pendingAfter = HasPendingManifest(options);
                atStep?.Invoke(JsonColdStoreReadStep.BetweenFinalLooks);
                if (!pendingAfter && ReadCount(options) == before)
                {
                    if (failure is not null)
                        ExceptionDispatchInfo.Capture(failure).Throw();

                    return result;
                }

                if (stopwatch.Elapsed >= options.WriterLockTimeout)
                    throw new InvalidOperationException("The JSONColdStore store changed during the read.");
            }

            atStep?.Invoke(JsonColdStoreReadStep.Waiting);
            var remaining = options.WriterLockTimeout - stopwatch.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }
}

internal sealed record JsonColdStoreCommitCounter(long Commits);

/// <summary>The places in a consistent read where a test lets a save happen.</summary>
internal enum JsonColdStoreReadStep
{
    AfterFirstCount,
    AfterFirstPendingLook,
    AfterRead,
    BetweenFinalLooks,
    Waiting,
}
