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

        var tempPath = GetTempPath(targetPath);
        try
        {
            await using (var stream = JsonColdStoreSafeFiles.CreateNew(root, tempPath))
            {
                await stream.WriteAsync(data, cancellationToken);
                if (fsync)
                    stream.Flush(flushToDisk: true);
            }

            // Set before the rename, so the file never shows another time at its name.
            if (lastWriteTimeUtc is not null)
                JsonColdStoreSafeFiles.SetLastWriteTimeUtc(root, tempPath, lastWriteTimeUtc.Value);

            JsonColdStoreSafeFiles.Move(root, tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(root, tempPath);
            throw;
        }
    }

    /// <summary>Writes a small file into a folder that is there, in place of one that has the name.</summary>
    internal static void Write(string root, string targetPath, ReadOnlySpan<byte> data)
    {
        var tempPath = GetTempPath(targetPath);
        try
        {
            using (var stream = JsonColdStoreSafeFiles.CreateNew(root, tempPath))
                stream.Write(data);

            JsonColdStoreSafeFiles.Move(root, tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(root, tempPath);
            throw;
        }
    }

    // A record file name can already be close to the 255 characters a name may have, so the suffix
    // does not always fit behind it. Both forms end in it, which the cleanup looks for.
    private static string GetTempPath(string targetPath)
    {
        var suffix = ".tmp-" + Guid.NewGuid().ToString("N");
        return System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(targetPath)) + suffix.Length
            <= JsonColdStoreNameEncoder.MaxFileNameLength
                ? targetPath + suffix
                : Path.Combine(Path.GetDirectoryName(targetPath)!, suffix);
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

    private static void TryDeleteTempFile(string root, string tempPath)
    {
        try
        {
            JsonColdStoreSafeFiles.DeleteFile(root, tempPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
