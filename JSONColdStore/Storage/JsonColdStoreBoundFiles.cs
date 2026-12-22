namespace JSONColdStore.Storage;

/// <summary>Where a file lives in its store: the path segments below the store's folder, joined by '/'.</summary>
internal readonly record struct JsonColdStoreFilePath(string Value)
{
    internal static JsonColdStoreFilePath Of(params string[] segments) => new(string.Join('/', segments));

    internal static JsonColdStoreFilePath In(string databaseDirectory, string fullPath) =>
        Of(Path.GetRelativePath(JsonColdStorePathValidator.GetSafeChildPath(databaseDirectory), fullPath)
            .Split(Path.DirectorySeparatorChar));
}

/// <summary>
/// What the store file says about the store's other files, shared by everything that reads and writes them.
/// Format 2 binds a file to its store and its place. While a conversion to it is pending, older files are read too.
/// Format 3 is a later version's, and is refused.
/// </summary>
internal sealed class JsonColdStoreFileBinding
{
    internal const int BoundFormat = 2;

    internal Guid StoreId { get; set; }

    internal int Format { get; set; } = 1;

    internal bool Pending { get; set; }

    /// <summary>Whether every file carries a keyed checksum.</summary>
    internal bool Keyed { get; set; }

    /// <summary>Whether only bound files are accepted.</summary>
    internal bool Strict => Format >= BoundFormat && !Pending;

    internal void Take(JsonColdStoreStoreMetadata metadata)
    {
        StoreId = metadata.StoreId;
        Format = Math.Max(1, metadata.FileFormat);
        Pending = metadata.FileFormatPending || metadata.EncryptionPending;
        Keyed = metadata.KeyedChecksums;
    }
}
