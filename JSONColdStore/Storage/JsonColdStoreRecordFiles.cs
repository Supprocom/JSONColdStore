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
    /// Lists record files in name order. When one record id exists under several names (readable or
    /// encoded, .json or .jcs) only the first in read order is listed.
    /// </summary>
    internal static IEnumerable<string> Enumerate(string directory) =>
        Enumerate(Directory.EnumerateFiles(directory));

    /// <summary>The same order and the same choice between spellings for any list of files.</summary>
    internal static IEnumerable<string> Enumerate(IEnumerable<string> allFiles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = allFiles
            .Where(IsRecordFileName)
            .OrderBy(ReadPriority)
            .ThenBy(path => path, StringComparer.Ordinal)
            .Where(path => seen.Add(TryGetRecordId(path) ?? path))
            .OrderBy(path => path, StringComparer.Ordinal);
        foreach (var file in files)
            yield return file;
    }

    /// <summary>Read order: readable before encoded, .json before .jcs.</summary>
    private static int ReadPriority(string path) =>
        (Path.GetFileNameWithoutExtension(path).Contains('_') ? 2 : 0) + (IsPlainPath(path) ? 0 : 1);

    private static string? TryGetRecordId(string path)
    {
        try
        {
            return JsonColdStoreNameEncoder.DecodeRecordName(Path.GetFileNameWithoutExtension(path));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Other paths in the same directory that can hold the same record.</summary>
    internal static IEnumerable<string> GetSiblingPaths(string recordPath)
    {
        var directory = Path.GetDirectoryName(recordPath)!;
        var stem = Path.GetFileNameWithoutExtension(recordPath);
        var names = new List<string> { stem };
        var recordId = TryGetRecordId(recordPath);
        if (recordId is not null && !JsonColdStoreNameEncoder.IsExactId(recordId))
        {
            if (JsonColdStoreNameEncoder.TryGetReadableRecordName(recordId) is { } readable)
                names.Add(readable);

            names.Add(JsonColdStoreNameEncoder.EncodePathSegment(recordId));
        }

        foreach (var name in names.Distinct(StringComparer.Ordinal))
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
