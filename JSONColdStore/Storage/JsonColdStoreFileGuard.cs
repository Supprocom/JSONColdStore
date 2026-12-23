namespace JSONColdStore.Storage;

internal static class JsonColdStoreFileGuard
{
    internal static void ThrowIfReparsePoint(string path, string message)
    {
        FileAttributes attributes;
        try
        {
            var found = JsonColdStoreFileSystem.TryGetAttributes(path);
            if (found is null)
                return;

            attributes = found.Value;
        }
        catch (IOException exception)
        {
            throw new JsonColdStoreUnsafePathException($"{message} {exception.Message}", exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new JsonColdStoreUnsafePathException(message);
    }
}
