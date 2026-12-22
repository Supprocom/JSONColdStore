using System.Security.Cryptography;

namespace JSONColdStore.Storage;

/// <summary>
/// The list an old-layout folder has in a converted store: <c>&lt;Type&gt;/_old-hashes.json</c>, record id to the
/// lowercase hex SHA-256 of the record's file. The one document of a shared type is listed by its file name. Names
/// starting with '_' are never read as records, and the list is not that document.
/// </summary>
internal static class JsonColdStoreOldLayout
{
    internal const string FileName = "_old-hashes.json";

    internal const string SharedRowsFileName = "_rows.json";

    internal static string[] Segments(string folder) => [folder, FileName];

    /// <summary>A folder the store makes for itself in its root, never one of the old layout, whatever a type is named.</summary>
    internal static bool IsStoreFolder(string name) =>
        name is "entities" or "_events" or JsonColdStoreDatabaseLock.LockDirectoryName or "_quarantine" or "_snapshots"
            or "_transactions";

    internal static bool IsNotTheList(string path) =>
        !string.Equals(Path.GetFileName(path), FileName, StringComparison.Ordinal);

    /// <summary>The old-layout folders of the store that have a list.</summary>
    internal static IEnumerable<string> ListedFolders(JsonColdStoreOptions options)
    {
        var root = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory);
        return Directory.EnumerateDirectories(root)
            .Where(directory => !JsonColdStoreFileSystem.IsReparsePoint(directory)
                && JsonColdStoreFileSystem.FileExists(Path.Combine(directory, FileName)))
            .Select(directory => Path.GetFileName(directory))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// The record files of an old-layout folder, each with its id, or null where a long name can't be matched to
    /// one. Sealed names come first: of two files of one record, a read takes the sealed one.
    /// </summary>
    internal static IEnumerable<(string? RecordId, string Path)> Files(
        JsonColdStoreOptions options,
        string folder,
        JsonColdStoreRecordNames names,
        Func<string, byte[], IEnumerable<string>>? findIds = null)
    {
        var directory = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, folder);
        if (!JsonColdStoreFileSystem.DirectoryExists(directory) || JsonColdStoreFileSystem.IsReparsePoint(directory))
            yield break;

        var files = Directory.EnumerateFiles(directory, "*.json")
            .OrderByDescending(file => JsonColdStoreSealedNames.IsSealed(Path.GetFileNameWithoutExtension(file))
                || JsonColdStoreSealedNames.IsLong(Path.GetFileNameWithoutExtension(file)))
            .ThenBy(file => file, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            if (string.Equals(fileName, SharedRowsFileName, StringComparison.Ordinal))
            {
                yield return (SharedRowsFileName, file);
                continue;
            }

            if (!JsonColdStoreLegacyRecordNames.TryGetRecordIdFromFileName(fileName, out var stem))
                continue;

            string? recordId = names.OldLayoutId(stem);
            if (names.Sealed
                && JsonColdStoreSealedNames.IsLong(stem)
                && string.Equals(recordId, stem, StringComparison.Ordinal))
            {
                recordId = findIds is null ? null : Find(options, names, file, stem, findIds);
            }

            yield return (recordId, file);
        }
    }

    /// <summary>The path a record's file has, for a message about one that is not there.</summary>
    internal static string PathOf(
        JsonColdStoreOptions options,
        string folder,
        JsonColdStoreRecordNames names,
        string recordId) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            options.DatabaseDirectory,
            folder,
            string.Equals(recordId, SharedRowsFileName, StringComparison.Ordinal)
                ? SharedRowsFileName
                : names.OldLayoutName(recordId) + ".json");

    internal static bool CanBeRead(JsonColdStoreOptions options, string path)
    {
        try
        {
            _ = new JsonColdStoreLegacyRecordStore(options).Decode(JsonColdStoreSafeFiles.ReadAllBytes(options.RootDirectory, path));
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException
            or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The list as a conversion that is still running has written it: nothing is compared yet.</summary>
    internal static Dictionary<string, string> ReadUnchecked(JsonColdStoreOptions options, string folder)
    {
        var segments = Segments(folder);
        var bytes = JsonColdStoreHeads.ReadIfExists(
            options.RootDirectory,
            JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, segments));
        return bytes is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonColdStoreHeads.DecodeHashes(options, segments, bytes);
    }

    // The key is in the record, and a name is only that of the id it was made from.
    private static string? Find(
        JsonColdStoreOptions options,
        JsonColdStoreRecordNames names,
        string file,
        string stem,
        Func<string, byte[], IEnumerable<string>> findIds)
    {
        byte[] record;
        try
        {
            record = new JsonColdStoreLegacyRecordStore(options).Decode(JsonColdStoreSafeFiles.ReadAllBytes(options.RootDirectory, file));
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException
            or InvalidOperationException)
        {
            return null;
        }

        return findIds(names.Folder, record)
            .FirstOrDefault(recordId => string.Equals(names.OldLayoutName(recordId), stem, StringComparison.Ordinal));
    }
}
