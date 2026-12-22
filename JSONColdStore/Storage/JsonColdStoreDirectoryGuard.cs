namespace JSONColdStore.Storage;

internal static class JsonColdStoreDirectoryGuard
{
    internal static string CreateDirectory(
        string databaseDirectory,
        params ReadOnlySpan<string> pathSegments)
    {
        var root = CreateDatabaseRoot(databaseDirectory);

        if (pathSegments.Length == 0)
            return root;

        var directorySegments = new List<string>(pathSegments.Length);
        foreach (var segment in pathSegments)
        {
            directorySegments.Add(segment);
            var directory = JsonColdStorePathValidator.GetSafeChildPath(
                root,
                [.. directorySegments]);

            if (JsonColdStoreFileSystem.DirectoryExists(directory))
            {
                ThrowIfReparsePoint(directory);
                continue;
            }

            Directory.CreateDirectory(directory);
            ThrowIfReparsePoint(directory);
        }

        return JsonColdStorePathValidator.GetSafeChildPath(root, pathSegments);
    }

    /// <summary>
    /// Throws when a folder between the store's root and the last segment is a link. A check of the file alone
    /// follows such a link and finds an ordinary file outside the store.
    /// </summary>
    internal static void ThrowIfLinkInFolders(string databaseDirectory, IReadOnlyList<string> pathSegments)
    {
        for (var length = 1; length < pathSegments.Count; length++)
        {
            var folder = JsonColdStorePathValidator.GetSafeChildPath(
                databaseDirectory,
                [.. pathSegments.Take(length)]);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(
                folder,
                "The JSONColdStore path cannot contain reparse-point child directories.");
        }
    }

    /// <summary>
    /// Creates the store's folder where it is missing. On Linux and macOS the new folder of a store with an
    /// encryption key is for its owner only, and with it all it holds. An existing folder keeps its permissions.
    /// </summary>
    internal static string CreateDatabaseRoot(JsonColdStoreOptions options) =>
        CreateDatabaseRoot(options.DatabaseDirectory, ownerOnly: options.Encryption is not null);

    private static string CreateDatabaseRoot(string databaseDirectory, bool ownerOnly = false)
    {
        var root = JsonColdStorePathValidator.NormalizeDatabaseDirectory(databaseDirectory);
        try
        {
            if (ownerOnly && !OperatingSystem.IsWindows() && !JsonColdStoreFileSystem.DirectoryExists(root))
            {
                // The folders above it are created as usual.
                if (Path.GetDirectoryName(root) is { } parent)
                    Directory.CreateDirectory(parent);
                Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            else
            {
                Directory.CreateDirectory(root);
            }
        }
        catch (IOException ex) when (JsonColdStoreFileSystem.FileExists(root))
        {
            throw new IOException(
                $"The store folder '{root}' can't be created, because a file with that name is in the way. "
                + "Choose another folder name in UseJsonColdStoreDatabase, or move the file.",
                ex);
        }

        ThrowIfDatabaseRootIsReparsePoint(root);
        return root;
    }

    internal static bool ExistingDatabaseRootIsSafe(string databaseDirectory)
    {
        var root = JsonColdStorePathValidator.NormalizeDatabaseDirectory(databaseDirectory);
        return JsonColdStoreFileSystem.DirectoryExists(root) && !JsonColdStoreFileSystem.IsReparsePoint(root);
    }

    internal static void ThrowIfExistingDatabaseRootIsReparsePoint(string databaseDirectory)
    {
        var root = JsonColdStorePathValidator.NormalizeDatabaseDirectory(databaseDirectory);
        if (!JsonColdStoreFileSystem.DirectoryExists(root))
            return;

        ThrowIfDatabaseRootIsReparsePoint(root);
    }

    internal static void ThrowIfReparsePoint(string path)
    {
        if (JsonColdStoreFileSystem.IsReparsePoint(path))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore path cannot contain reparse-point child directories.");
        }
    }

    internal static void ThrowIfContainsReparsePoint(
        string directory,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfContainsReparsePointCore(directory, cancellationToken);
        }
        catch (JsonColdStoreUnsafePathException)
        {
            throw;
        }
        catch (IOException)
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore directory cannot be safely inspected before deletion.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore directory cannot be safely inspected before deletion.");
        }
    }

    private static void ThrowIfDatabaseRootIsReparsePoint(string root)
    {
        if (JsonColdStoreFileSystem.IsReparsePoint(root))
        {
            throw new JsonColdStoreUnsafePathException(
                "The configured JSONColdStore database directory cannot be a reparse point.");
        }
    }

    private static void ThrowIfContainsReparsePointCore(
        string directory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (JsonColdStoreFileSystem.IsReparsePoint(directory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore directory cannot be deleted because it contains a reparse point.");
        }

        foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (JsonColdStoreFileSystem.IsReparsePoint(file))
            {
                throw new JsonColdStoreUnsafePathException(
                    "The JSONColdStore directory cannot be deleted because it contains a reparse point.");
            }
        }

        foreach (var childDirectory in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfContainsReparsePointCore(childDirectory, cancellationToken);
        }
    }
}
