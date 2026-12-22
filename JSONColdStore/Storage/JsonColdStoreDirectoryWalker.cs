namespace JSONColdStore.Storage;

internal static class JsonColdStoreDirectoryWalker
{
    internal static IEnumerable<string> EnumerateFiles(
        string directory,
        string searchPattern = "*",
        Func<string, bool>? shouldSkipDirectory = null) =>
        EnumerateFiles(
            directory,
            searchPattern,
            shouldSkipDirectory,
            IsReparsePoint);

    internal static IEnumerable<string> EnumerateFiles(
        string directory,
        string searchPattern,
        Func<string, bool>? shouldSkipDirectory,
        Func<string, bool> isReparsePoint)
    {
        ArgumentNullException.ThrowIfNull(isReparsePoint);

        if (!JsonColdStoreFileSystem.DirectoryExists(directory))
            yield break;

        foreach (var file in Directory.EnumerateFiles(directory, searchPattern).Order(StringComparer.Ordinal))
        {
            if (!isReparsePoint(file))
                yield return file;
        }

        foreach (var childDirectory in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            if (shouldSkipDirectory?.Invoke(childDirectory) == true)
                continue;

            if (isReparsePoint(childDirectory))
                continue;

            foreach (var file in EnumerateFiles(
                         childDirectory,
                         searchPattern,
                         shouldSkipDirectory,
                         isReparsePoint))
            {
                yield return file;
            }
        }
    }

    /// <summary>
    /// Whether the path is a link, which is skipped. A path that can't be looked at is an error naming it,
    /// never "skip it": a walker that skipped what it can't see would leave records out of a copy, a count or a rebuild.
    /// </summary>
    internal static bool IsReparsePoint(string path) => JsonColdStoreFileSystem.IsReparsePoint(path);
}
