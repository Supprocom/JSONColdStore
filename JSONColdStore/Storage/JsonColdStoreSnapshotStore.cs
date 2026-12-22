using System.Globalization;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreSnapshotStore
{
    private const string SnapshotDirectoryName = "_snapshots";
    private const string LockDirectoryName = "_locks";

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

        var snapshotName = DateTimeOffset.UtcNow.ToString(
            "yyyyMMddHHmmssfffffff",
            CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N");
        var snapshotDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options.DatabaseDirectory,
            SnapshotDirectoryName,
            snapshotName);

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
                    snapshotDirectory,
                    targetSegments);

                JsonColdStoreSafeFiles.CreateFolder(_options.DatabaseDirectory, Path.GetDirectoryName(targetPath)!);
                await CopyFileAsync(sourceFile, targetPath, cancellationToken).ConfigureAwait(false);
                copiedFiles++;
            }

            var deletedSnapshots = PruneSnapshots(snapshotRoot, snapshotDirectory);
            return new JsonColdStoreSnapshotResult(
                snapshotDirectory,
                copiedFiles,
                deletedSnapshots);
        }
        catch
        {
            DeleteIncompleteSnapshot(snapshotDirectory);
            throw;
        }
    }

    private async Task CopyFileAsync(
        string sourcePath,
        string targetPath,
        CancellationToken cancellationToken)
    {
        await using var source = JsonColdStoreSafeFiles.OpenRead(_options.DatabaseDirectory, sourcePath);
        await using var target = JsonColdStoreSafeFiles.CreateNew(_options.DatabaseDirectory, targetPath);

        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
        if (_options.FsyncOnWrite)
            target.Flush(flushToDisk: true);
    }

    private int PruneSnapshots(string snapshotRoot, string currentSnapshotDirectory)
    {
        var retentionCount = _options.Snapshots.RetentionCount;
        var snapshotDirectories = Directory.EnumerateDirectories(snapshotRoot)
            .Where(directory => !JsonColdStoreDirectoryWalker.IsReparsePoint(directory))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
        var deleted = 0;

        foreach (var directory in snapshotDirectories.Skip(retentionCount))
        {
            if (string.Equals(directory, currentSnapshotDirectory, StringComparison.OrdinalIgnoreCase))
                continue;

            if (DeleteSnapshotDirectoryIfSafe(directory))
                deleted++;
        }

        return deleted;
    }

    private void DeleteIncompleteSnapshot(string snapshotDirectory)
    {
        DeleteSnapshotDirectoryIfSafe(snapshotDirectory);
    }

    private bool DeleteSnapshotDirectoryIfSafe(string snapshotDirectory)
    {
        try
        {
            if (Directory.Exists(snapshotDirectory)
                && !JsonColdStoreDirectoryWalker.IsReparsePoint(snapshotDirectory))
            {
                JsonColdStoreDirectoryGuard.ThrowIfContainsReparsePoint(snapshotDirectory);
                JsonColdStoreSafeFiles.DeleteFolder(_options.DatabaseDirectory, snapshotDirectory, recursive: true);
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
        foreach (var file in JsonColdStoreDirectoryWalker.EnumerateFiles(
                     directory,
                     "*",
                     IsSkippedSnapshotDirectory,
                     IsLeftOut))
        {
            if (!JsonColdStoreTemporaryFileCleaner.IsTemporaryFile(file))
                yield return file;
        }
    }

    // A link beside the store's own folders is left out. One among the records would leave records out of a snapshot
    // that looks complete, so there is none.
    private bool IsLeftOut(string path)
    {
        if (!JsonColdStoreDirectoryWalker.IsReparsePoint(path))
            return false;

        var relative = Path.GetRelativePath(_options.DatabaseDirectory, path);
        if (!_recordFolders.Contains(relative.Split(Path.DirectorySeparatorChar)[0]))
            return true;

        throw new JsonColdStoreUnsafePathException(
            $"The JSONColdStore snapshot was not made: '{relative}' is a link or can't be looked at, so the snapshot would be incomplete.");
    }

    private static bool IsSkippedSnapshotDirectory(string directory)
    {
        var name = Path.GetFileName(directory);
        return string.Equals(name, SnapshotDirectoryName, StringComparison.Ordinal)
            || string.Equals(name, LockDirectoryName, StringComparison.Ordinal);
    }
}
