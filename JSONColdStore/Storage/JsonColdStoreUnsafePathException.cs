namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreUnsafePathException : UnauthorizedAccessException
{
    public JsonColdStoreUnsafePathException(string message)
        : base(message)
    {
    }

    public JsonColdStoreUnsafePathException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
