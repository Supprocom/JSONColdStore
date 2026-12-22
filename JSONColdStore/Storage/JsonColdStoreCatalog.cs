using System.Text.Json;
using System.Text.Json.Serialization;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreCatalog
{
    internal const int CurrentFormatVersion = 1;
    internal const string StoreFileName = "_store.json";

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly JsonColdStoreOptions _options;

    internal JsonColdStoreCatalog(JsonColdStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    internal async Task<JsonColdStoreStoreMetadata> EnsureInitializedAsync(
        CancellationToken cancellationToken = default)
    {
        JsonColdStoreDirectoryGuard.CreateDatabaseRoot(_options.DatabaseDirectory);

        var storeFile = GetStoreFilePath();
        if (StoreFileExists(storeFile))
            return await LoadAndValidateAsync(cancellationToken);

        var metadata = JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);

        // A key with files already in the folder (a lost _store.json, or the old layout): they were not
        // written with this key, so the store starts out with the conversion still to do.
        if (metadata.Policy.EncryptionEnabled && FolderHoldsFilesBesidesLocks())
            metadata = metadata with { EncryptionPending = true };

        await WriteMetadataAsync(metadata, cancellationToken);
        return metadata;
    }

    private bool FolderHoldsFilesBesidesLocks() =>
        JsonColdStoreDirectoryWalker.EnumerateFiles(
            _options.DatabaseDirectory,
            shouldSkipDirectory: directory => string.Equals(
                Path.GetFileName(directory),
                "_locks",
                StringComparison.Ordinal)).Any();

    internal async Task<JsonColdStoreStoreMetadata> LoadIfExistsOrCreateTransientAsync(
        CancellationToken cancellationToken = default)
    {
        JsonColdStoreDirectoryGuard.ThrowIfExistingDatabaseRootIsReparsePoint(_options.DatabaseDirectory);

        var storeFile = GetStoreFilePath();
        return StoreFileExists(storeFile)
            ? await LoadAndValidateAsync(cancellationToken)
            : JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);
    }

    internal async Task<JsonColdStoreStoreMetadata> LoadAndValidateAsync(
        CancellationToken cancellationToken = default)
    {
        JsonColdStoreDirectoryGuard.ThrowIfExistingDatabaseRootIsReparsePoint(_options.DatabaseDirectory);

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(
            _options,
            GetStoreFilePath(),
            cancellationToken);
        var json = DecodeMetadata(bytes);
        var metadata = JsonSerializer.Deserialize<JsonColdStoreStoreMetadata>(
            json,
            StoreJsonOptions);

        if (metadata is null)
            throw new InvalidDataException("The JSONColdStore metadata file is empty.");

        Validate(metadata);
        return metadata;
    }

    internal async Task WriteMetadataAsync(
        JsonColdStoreStoreMetadata metadata,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, StoreJsonOptions);
        var bytes = EncodeMetadata(json);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            [StoreFileName],
            bytes,
            cancellationToken);
    }

    private byte[] EncodeMetadata(ReadOnlySpan<byte> json) =>
        _options.Encryption is null
            ? json.ToArray()
            : JsonColdStorePayloadCodec.Encode(json, CreateMetadataCodecOptions());

    private byte[] DecodeMetadata(ReadOnlySpan<byte> bytes) =>
        JsonColdStorePayloadCodec.IsEnvelope(bytes)
            ? JsonColdStorePayloadCodec.Decode(bytes, CreateMetadataCodecOptions())
            : bytes.ToArray();

    private JsonColdStoreOptions CreateMetadataCodecOptions() =>
        _options.Encryption is null
            ? _options
            : _options with
            {
                Encryption = _options.Encryption with { KeyId = null },
            };

    private void Validate(JsonColdStoreStoreMetadata metadata)
    {
        if (metadata.StoreId == Guid.Empty)
            throw new InvalidDataException("The JSONColdStore metadata store id is invalid.");

        if (metadata.FormatVersion != CurrentFormatVersion)
        {
            throw new NotSupportedException(
                $"JSONColdStore format version {metadata.FormatVersion} is not supported.");
        }

        if (metadata.CreatedAt == default)
            throw new InvalidDataException("The JSONColdStore metadata creation timestamp is invalid.");

        if (string.IsNullOrWhiteSpace(metadata.ProviderVersion))
            throw new InvalidDataException("The JSONColdStore metadata provider version is required.");

        if (metadata.Policy is null)
            throw new InvalidDataException("The JSONColdStore metadata policy is required.");

        ValidatePolicy(metadata.Policy);

        if (metadata.Policy.EncryptionEnabled && _options.Encryption is null)
        {
            throw new InvalidOperationException(
                "This JSONColdStore database is encrypted and requires a configured encryption key.");
        }

        if (_options.Encryption?.RequireEncryptedStore == true && !metadata.Policy.EncryptionEnabled)
        {
            throw new InvalidOperationException(
                "The configured encryption policy requires an encrypted JSONColdStore database.");
        }
    }

    private static void ValidatePolicy(JsonColdStoreStorePolicySnapshot policy)
    {
        if (!Enum.IsDefined(policy.Compression))
            throw new InvalidDataException("The JSONColdStore metadata compression policy is invalid.");
        if (!Enum.IsDefined(policy.StartupMode))
            throw new InvalidDataException("The JSONColdStore metadata startup policy is invalid.");
        if (!Enum.IsDefined(policy.FullScanPolicy))
            throw new InvalidDataException("The JSONColdStore metadata full-scan policy is invalid.");
    }

    private string GetStoreFilePath() =>
        JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, StoreFileName);

    internal static bool StoreFileExists(string storeFile)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            storeFile,
            "The JSONColdStore metadata file cannot be a reparse point.");
        return File.Exists(storeFile);
    }
}

internal sealed record JsonColdStoreStoreMetadata
{
    public required Guid StoreId { get; init; }

    public int FormatVersion { get; init; } = JsonColdStoreCatalog.CurrentFormatVersion;

    public required DateTimeOffset CreatedAt { get; init; }

    public required string ProviderVersion { get; init; }

    public required JsonColdStoreStorePolicySnapshot Policy { get; init; }

    /// <summary>
    /// Set when a key was added to a store that was written without one and the conversion is not
    /// finished. A store that always had its key never writes these three fields, and a version
    /// that doesn't know them ignores them.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EncryptionPending { get; init; }

    /// <summary>When the conversion of an existing plain store finished.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EncryptedExistingStoreAt { get; init; }

    /// <summary>How many files the conversion of an existing plain store encrypted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EncryptedExistingFiles { get; init; }

    internal static JsonColdStoreStoreMetadata CreateNew(
        JsonColdStoreOptions options,
        string providerVersion)
    {
        ArgumentNullException.ThrowIfNull(options);

        return new JsonColdStoreStoreMetadata
        {
            StoreId = Guid.NewGuid(),
            FormatVersion = JsonColdStoreCatalog.CurrentFormatVersion,
            CreatedAt = DateTimeOffset.UtcNow,
            ProviderVersion = providerVersion,
            Policy = JsonColdStoreStorePolicySnapshot.FromOptions(options),
        };
    }
}

internal sealed record JsonColdStoreStorePolicySnapshot
{
    public JsonColdStoreCompression Compression { get; init; }

    public bool EncryptionEnabled { get; init; }

    public JsonColdStoreStartupMode StartupMode { get; init; }

    public JsonColdStoreScanPolicy FullScanPolicy { get; init; }

    internal static JsonColdStoreStorePolicySnapshot FromOptions(JsonColdStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return new JsonColdStoreStorePolicySnapshot
        {
            Compression = options.Compression,
            EncryptionEnabled = options.Encryption is not null,
            StartupMode = options.StartupMode,
            FullScanPolicy = options.FullScanPolicy,
        };
    }
}
