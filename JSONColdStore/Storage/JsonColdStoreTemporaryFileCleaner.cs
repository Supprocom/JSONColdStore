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

    internal static int DeleteOrphanedAtomicTempFiles(string databaseDirectory, string? root = null)
    {
        if (!Directory.Exists(databaseDirectory))
            return 0;
        if (JsonColdStoreDirectoryWalker.IsReparsePoint(databaseDirectory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore temporary-file cleanup root cannot be a reparse point.");
        }

        var deleted = 0;
        foreach (var file in JsonColdStoreDirectoryWalker.EnumerateFiles(
                     databaseDirectory,
                     shouldSkipDirectory: IsSnapshotDirectory))
        {
            if (!IsTemporaryFile(file))
                continue;

            try
            {
                JsonColdStoreSafeFiles.DeleteFile(root ?? databaseDirectory, file);
                deleted++;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return deleted;
    }

    private static bool IsSnapshotDirectory(string directory) =>
        string.Equals(Path.GetFileName(directory), "_snapshots", StringComparison.Ordinal);
}
