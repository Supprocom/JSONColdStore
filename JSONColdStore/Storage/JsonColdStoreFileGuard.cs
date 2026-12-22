namespace JSONColdStore.Storage;

internal static class JsonColdStoreFileGuard
{
    internal static void ThrowIfReparsePoint(string path, string message)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new JsonColdStoreUnsafePathException(
                $"{message} JSONColdStore cannot look at '{path}': {exception.Message} Nothing was changed.",
                exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new JsonColdStoreUnsafePathException(message);
    }
}
