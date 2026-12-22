namespace JSONColdStore.Storage;

/// <summary>
/// Names and enumerates record files. A record is stored either as a plain
/// <c>.json</c> text file or as a <c>.jcs</c> envelope; the extension records which
/// writer produced it, while the content decides how a file is read.
/// </summary>
internal static class JsonColdStoreRecordFiles
{
    internal const string PlainExtension = ".json";
    internal const string EnvelopeExtension = ".jcs";

    /// <summary>
    /// Whether records written with these options need the binary envelope: compression,
    /// encryption and checksums are all carried by the envelope header.
    /// </summary>
    internal static bool UsesEnvelope(JsonColdStoreOptions options) =>
        options.Compression != JsonColdStoreCompression.None
        || options.Encryption is not null
        || options.Integrity.EnableChecksums;

    internal static string GetExtension(bool envelope) =>
        envelope ? EnvelopeExtension : PlainExtension;

    internal static bool IsRecordFileName(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, PlainExtension, StringComparison.Ordinal)
            || string.Equals(extension, EnvelopeExtension, StringComparison.Ordinal);
    }

    internal static bool IsPlainPath(string path) =>
        string.Equals(Path.GetExtension(path), PlainExtension, StringComparison.Ordinal);

    /// <summary>
    /// Lists record files in name order. When one record id exists under several names (sealed, readable or
    /// encoded, .json or .jcs) only the first in read order is listed.
    /// </summary>
    internal static IEnumerable<string> Enumerate(string directory, JsonColdStoreRecordNames names) =>
        Enumerate(Directory.EnumerateFiles(directory), names);

    /// <summary>The same order and the same choice between spellings for any list of files of one folder.</summary>
    internal static IEnumerable<string> Enumerate(IEnumerable<string> allFiles, JsonColdStoreRecordNames names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = allFiles
            .Where(IsRecordFileName)
            .OrderBy(ReadPriority)
            .ThenBy(path => path, StringComparer.Ordinal)
            .Where(path => seen.Add(names.TryId(Path.GetFileNameWithoutExtension(path)) ?? path))
            .OrderBy(path => path, StringComparer.Ordinal);
        foreach (var file in files)
            yield return file;
    }

    /// <summary>Read order: sealed, then readable, then encoded; .json before .jcs.</summary>
    private static int ReadPriority(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var kind = JsonColdStoreSealedNames.IsSealed(name) || JsonColdStoreSealedNames.IsLong(name) ? 0
            : name.Contains('_') ? 4
            : 2;
        return kind + (IsPlainPath(path) ? 0 : 1);
    }

    /// <summary>
    /// Other paths in the same directory that can hold the same record. Without a record id the path's own name
    /// has to give it.
    /// </summary>
    internal static IEnumerable<string> GetSiblingPaths(
        string recordPath,
        JsonColdStoreRecordNames names,
        string? recordId = null)
    {
        var directory = Path.GetDirectoryName(recordPath)!;
        var stem = Path.GetFileNameWithoutExtension(recordPath);
        var stems = new List<string> { stem };
        recordId ??= names.TryId(stem);
        if (recordId is not null)
            stems.AddRange(names.AllNames(recordId));

        foreach (var name in stems.Distinct(StringComparer.Ordinal))
        {
            foreach (var extension in new[] { PlainExtension, EnvelopeExtension })
            {
                var candidate = Path.Combine(directory, name + extension);
                if (!string.Equals(candidate, recordPath, StringComparison.Ordinal))
                    yield return candidate;
            }
        }
    }

    internal static bool Any(string directory) =>
        Directory.EnumerateFiles(directory).Any(IsRecordFileName);

    /// <summary>Whether the segments name a file directly under an entity's records directory.</summary>
    internal static bool IsRecordPathSegments(IReadOnlyList<string> segments) =>
        segments.Count == 4
        && string.Equals(segments[0], "entities", StringComparison.Ordinal)
        && string.Equals(segments[2], "records", StringComparison.Ordinal)
        && IsRecordFileName(segments[3]);
}
