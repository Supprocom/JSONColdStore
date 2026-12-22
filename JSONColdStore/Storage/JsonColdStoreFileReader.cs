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

        return JsonColdStoreRetryPolicy.ExecuteAsync(
            options.ReadRetry,
            token =>
            {
                // Before every try: between two of them the file can be exchanged for a link.
                JsonColdStoreFileGuard.ThrowIfReparsePoint(
                    path,
                    "The JSONColdStore file read target cannot be a reparse point.");
                return ReadAllBytesSharedAsync(path, token);
            },
            IsTransientReadException,
            cancellationToken);
    }

    /// <summary>Opens a store file for reading without stopping a writer that replaces or deletes it.</summary>
    internal static FileStream OpenShared(string path, bool asynchronous = false) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, asynchronous);

    internal static async Task<byte[]> ReadAllBytesSharedAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = OpenShared(path, asynchronous: true);
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    internal static byte[] ReadAllBytesShared(string path)
    {
        using var stream = OpenShared(path);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool IsTransientReadException(Exception exception) =>
        exception is IOException
        || (exception is UnauthorizedAccessException and not JsonColdStoreUnsafePathException);
}
