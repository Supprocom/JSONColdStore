namespace JSONColdStore.Storage;

internal static class JsonColdStoreAtomicFileWriter
{
    internal static Task WriteAsync(
        JsonColdStoreOptions options,
        IEnumerable<string> pathSegments,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default,
        DateTime? lastWriteTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var segments = MaterializePathSegments(pathSegments);
        var targetPath = ResolvePath(options.DatabaseDirectory, segments);
        return JsonColdStoreRetryPolicy.ExecuteAsync(
            options.FlushRetry,
            token => WriteResolvedPathAsync(
                options.RootDirectory,
                targetPath,
                data,
                options.FsyncOnWrite,
                token,
                lastWriteTimeUtc),
            IsTransientWriteException,
            cancellationToken);
    }

    internal static async Task WriteAsync(
        string databaseDirectory,
        IEnumerable<string> pathSegments,
        ReadOnlyMemory<byte> data,
        bool fsync,
        CancellationToken cancellationToken = default)
    {
        var segments = MaterializePathSegments(pathSegments);
        var targetPath = ResolvePath(databaseDirectory, segments);
        await WriteResolvedPathAsync(
            databaseDirectory,
            targetPath,
            data,
            fsync,
            cancellationToken);
    }

    private static async Task WriteResolvedPathAsync(
        string root,
        string targetPath,
        ReadOnlyMemory<byte> data,
        bool fsync,
        CancellationToken cancellationToken,
        DateTime? lastWriteTimeUtc = null)
    {
        _ = JsonColdStoreDirectoryGuard.CreateDatabaseRoot(root, ownerOnly: false);
        JsonColdStoreSafeFiles.CreateFolder(root, Path.GetDirectoryName(targetPath)!);

        // A record file name can already be close to the 255 characters a name may have, so the suffix
        // does not always fit behind it. Both forms end in it, which the cleanup looks for.
        var suffix = ".tmp-" + Guid.NewGuid().ToString("N");
        var tempPath = System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(targetPath)) + suffix.Length
            <= JsonColdStoreNameEncoder.MaxFileNameLength
                ? targetPath + suffix
                : Path.Combine(Path.GetDirectoryName(targetPath)!, suffix);
        try
        {
            await using (var stream = JsonColdStoreSafeFiles.CreateNew(root, tempPath))
            {
                await stream.WriteAsync(data, cancellationToken);
                if (fsync)
                    stream.Flush(flushToDisk: true);
            }

            if (lastWriteTimeUtc is { } time)
                JsonColdStoreSafeFiles.SetLastWriteTimeUtc(root, tempPath, time);

            JsonColdStoreSafeFiles.Move(root, tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(root, tempPath);
            throw;
        }
    }

    internal static async Task<byte[]> ReadAsync(
        string databaseDirectory,
        IEnumerable<string> pathSegments,
        CancellationToken cancellationToken = default)
    {
        var targetPath = ResolvePath(databaseDirectory, pathSegments);
        return await JsonColdStoreSafeFiles.ReadAllBytesAsync(databaseDirectory, targetPath, cancellationToken);
    }

    internal static async Task<byte[]> ReadAsync(
        JsonColdStoreOptions options,
        IEnumerable<string> pathSegments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var targetPath = ResolvePath(options.DatabaseDirectory, pathSegments);
        return await JsonColdStoreFileReader.ReadAllBytesAsync(options, targetPath, cancellationToken);
    }

    private static string ResolvePath(string databaseDirectory, IEnumerable<string> pathSegments)
    {
        ArgumentNullException.ThrowIfNull(pathSegments);
        return JsonColdStorePathValidator.GetSafeChildPath(databaseDirectory, [.. pathSegments]);
    }

    private static string[] MaterializePathSegments(IEnumerable<string> pathSegments)
    {
        ArgumentNullException.ThrowIfNull(pathSegments);

        var segments = pathSegments.ToArray();
        if (segments.Length == 0)
            throw new ArgumentException("At least one target path segment is required.", nameof(pathSegments));

        return segments;
    }

    internal static bool IsTransientWriteException(Exception exception) =>
        exception is IOException
        || (exception is UnauthorizedAccessException and not JsonColdStoreUnsafePathException);

    /// <summary>
    /// Writes a small file of the store in place of any that is there, without the rename of an atomic write.
    /// </summary>
    internal static void Replace(string databaseDirectory, string path, ReadOnlySpan<byte> data)
    {
        JsonColdStoreSafeFiles.DeleteFile(databaseDirectory, path);
        using var stream = JsonColdStoreSafeFiles.CreateNew(databaseDirectory, path);
        stream.Write(data);
    }

    private static void TryDeleteTempFile(string databaseDirectory, string tempPath)
    {
        try
        {
            JsonColdStoreSafeFiles.DeleteFile(databaseDirectory, tempPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
