namespace JSONColdStore.Storage;

internal static class JsonColdStoreFileReader
{
    internal static Task<byte[]> ReadAllBytesAsync(
        JsonColdStoreOptions options,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            path,
            "The JSONColdStore file read target cannot be a reparse point.");

        return JsonColdStoreRetryPolicy.ExecuteAsync(
            options.ReadRetry,
            token => File.ReadAllBytesAsync(path, token),
            IsTransientReadException,
            cancellationToken);
    }

    /// <summary>Reads a store file without stopping a writer that replaces or deletes it.</summary>
    internal static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool IsTransientReadException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;
}
