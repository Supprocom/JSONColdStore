namespace JSONColdStore.Storage;

internal static class JsonColdStoreTemporaryFileCleaner
{
    internal static int DeleteOrphanedAtomicTempFiles(string databaseDirectory)
    {
        if (!JsonColdStoreFileSystem.DirectoryExists(databaseDirectory))
            return 0;
        if (JsonColdStoreFileSystem.IsReparsePoint(databaseDirectory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore temporary-file cleanup root cannot be a reparse point.");
        }

        // Lenient on purpose: this only deletes leftovers of interrupted writes. A folder or file that can't be looked at
        // is left alone (its leftovers stay for a later start); nothing is read, written or hidden because of it.
        var deleted = 0;
        try
        {
            foreach (var file in JsonColdStoreDirectoryWalker.EnumerateFiles(
                         databaseDirectory,
                         "*",
                         IsSnapshotDirectory,
                         JsonColdStoreFileSystem.IsReparsePointOrUnreadable))
            {
                if (!Path.GetFileName(file).Contains(".tmp-", StringComparison.Ordinal))
                    continue;

                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return deleted;
    }

    private static bool IsSnapshotDirectory(string directory) =>
        string.Equals(Path.GetFileName(directory), "_snapshots", StringComparison.Ordinal);
}
