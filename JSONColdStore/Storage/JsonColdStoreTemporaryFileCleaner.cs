namespace JSONColdStore.Storage;

internal static class JsonColdStoreTemporaryFileCleaner
{
    /// <summary>
    /// Whether the file is one <see cref="JsonColdStoreAtomicFileWriter"/> had not renamed yet: its name ends in
    /// ".tmp-" and 32 lowercase hex digits, or is only that. An old-layout record can have ".tmp-" in its key; its
    /// name ends in ".json".
    /// </summary>
    internal static bool IsTemporaryFile(string path)
    {
        const int digits = 32;
        const string mark = ".tmp-";
        var name = Path.GetFileName(path.AsSpan());
        return name.Length >= mark.Length + digits
            && name[^(mark.Length + digits)..].StartsWith(mark, StringComparison.Ordinal)
            && name[^digits..].IndexOfAnyExcept("0123456789abcdef".AsSpan()) < 0;
    }

    /// <param name="databaseDirectory">The store's folder.</param>
    /// <param name="root">The folder of the store around it, for a snapshot.</param>
    internal static int DeleteOrphanedAtomicTempFiles(string databaseDirectory, string? root = null)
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
                if (!IsTemporaryFile(file))
                    continue;

                try
                {
                    if (JsonColdStoreSafeFiles.DeleteFile(root ?? databaseDirectory, file))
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
