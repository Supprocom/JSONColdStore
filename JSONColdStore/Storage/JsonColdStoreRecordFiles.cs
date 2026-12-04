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
    /// Lists record files in a directory in name order. When one record id exists under
    /// both extensions only the <c>.json</c> file is listed, matching the read order.
    /// </summary>
    internal static IEnumerable<string> Enumerate(string directory)
    {
        var files = Directory.EnumerateFiles(directory)
            .Where(IsRecordFileName)
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();

        string? previousStem = null;
        foreach (var file in files)
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(stem, previousStem, StringComparison.Ordinal))
                continue;

            previousStem = stem;
            yield return file;
        }
    }

    internal static bool Any(string directory) =>
        Directory.EnumerateFiles(directory).Any(IsRecordFileName);

    /// <summary>Returns the same record path with the other extension.</summary>
    internal static string GetAlternatePath(string recordPath) =>
        Path.ChangeExtension(recordPath, IsPlainPath(recordPath) ? EnvelopeExtension : PlainExtension);

    internal static string[] WithExtension(string[] pathSegments, string extension)
    {
        var copy = (string[])pathSegments.Clone();
        copy[^1] = Path.GetFileNameWithoutExtension(copy[^1]) + extension;
        return copy;
    }

    /// <summary>Whether the segments name a file directly under an entity's records directory.</summary>
    internal static bool IsRecordPathSegments(IReadOnlyList<string> segments) =>
        segments.Count == 4
        && string.Equals(segments[0], "entities", StringComparison.Ordinal)
        && string.Equals(segments[2], "records", StringComparison.Ordinal)
        && IsRecordFileName(segments[3]);
}
