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
            token => JsonColdStoreSafeFiles.ReadAllBytesAsync(options.DatabaseDirectory, path, token),
            IsTransientReadException,
            cancellationToken);
    }

    private static bool IsTransientReadException(Exception exception) =>
        exception is IOException
        || (exception is UnauthorizedAccessException and not JsonColdStoreUnsafePathException);
}
