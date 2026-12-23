using System.Buffers;
namespace JSONColdStore.Storage;

internal static class JsonColdStoreLegacyRecordNames
{
    internal static bool TryGetRecordIdFromFileName(string? fileName, out string recordId)
    {
        recordId = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var safeFileName = Path.GetFileName(fileName);
        if (!string.Equals(safeFileName, fileName, StringComparison.Ordinal))
            return false;
        if (safeFileName.StartsWith('_'))
            return false;

        var candidate = Path.GetFileNameWithoutExtension(safeFileName);
        if (!IsSafeRecordId(candidate))
            return false;

        recordId = candidate;
        return true;
    }

    internal static bool IsSafeRecordFile(string path) =>
        TryGetRecordIdFromFileName(Path.GetFileName(path), out _);

    // Fixed set so a name accepted on Linux is also a valid file name on Windows.
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(
        "\"<>|:*?" + string.Concat(Enumerable.Range(0, 32).Select(static c => (char)c)));

    internal static bool IsSafeRecordId(string? recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            return false;
        if (recordId is "." or "..")
            return false;
        if (recordId.StartsWith('_'))
            return false;
        if (recordId.Contains('\\') || recordId.Contains('/'))
            return false;
        if (recordId.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0)
            return false;

        // Windows takes "con", "nul", "com1" and the like, with or without an extension, for a device, not a file,
        // so no such file can exist there. On other systems an old-layout store can hold one, and it is a record.
        if (OperatingSystem.IsWindows())
        {
            var dot = recordId.IndexOf('.');
            if (JsonColdStoreNameEncoder.IsReservedDeviceName(dot < 0 ? recordId : recordId[..dot]))
                return false;

            // The system may take more names for a device, "con " with a space at the end or "CONIN$" for example. Its path
            // is then not the one in the folder, and no such file can be there either.
            var path = @"C:\store\" + recordId + ".json";
            if (!string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal))
                return false;
        }

        return string.Equals(Path.GetFileName(recordId), recordId, StringComparison.Ordinal);
    }
}
