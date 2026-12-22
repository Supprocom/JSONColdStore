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

        // A lost _store.json of a store that was encrypted: without the key nothing is written, not even a new plain
        // _store.json that would make the right key fail afterwards.
        var wasEncrypted = FilesAreEncrypted();
        if (wasEncrypted && _options.Encryption is null)
        {
            throw new InvalidOperationException(
                "This JSONColdStore database is encrypted and requires a configured encryption key.");
        }

        var metadata = JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);

        // Files without a _store.json: who wrote them is not known, so their indexes are rebuilt once.
        if (HoldsEntityFiles())
            metadata = metadata with { ProviderVersion = "unknown (no _store.json)" };

        // A store with a key has bound files from the start. Files already bound keep their store id, so a lost
        // _store.json doesn't make them unreadable.
        var protects = _options.Encryption is not null || _options.Integrity.Key is not null;
        var boundStoreId = protects ? FindBoundStoreId() : null;
        if (protects)
        {
            metadata = metadata with
            {
                FileFormat = JsonColdStoreFileBinding.BoundFormat,
                StoreId = boundStoreId ?? metadata.StoreId,
                FileFormatPending = boundStoreId is null && MayConvertFoundFiles() && FolderHoldsFilesBesidesLocks(),
            };
        }

        // A key with files already in the folder (a lost _store.json, or the old layout): they were not
        // written with this key, so the store starts out with the conversion still to do. With
        // RequireEncryptedStore the store starts out encrypted, and a plain record is refused on reading.
        if (metadata.Policy.EncryptionEnabled && MayConvertFoundFiles()
            && !wasEncrypted && FolderHoldsFilesBesidesLocks())
            metadata = metadata with { EncryptionPending = true };

        await WriteMetadataAsync(metadata, cancellationToken);
        return metadata;
    }

    private bool MayConvertFoundFiles() =>
        _options.Encryption?.RequireEncryptedStore != true
        && _options.MinimumFileFormat < JsonColdStoreFileBinding.BoundFormat;

    /// <summary>The store id of <c>_model.json</c> or of a record file, when one of them is bound.</summary>
    private Guid? FindBoundStoreId()
    {
        var files = new List<string>();
        var modelFile = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (JsonColdStoreFileSystem.FileExists(modelFile))
            files.Add(modelFile);

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (JsonColdStoreFileSystem.DirectoryExists(entities))
        {
            files.AddRange(JsonColdStoreDirectoryWalker.EnumerateFiles(entities)
                .Where(JsonColdStoreRecordFiles.IsRecordFileName));
        }

        foreach (var file in files)
        {
            var id = JsonColdStorePayloadCodec.BoundStoreId(JsonColdStoreFileReader.ReadAllBytesShared(file));
            if (id is not null)
                return id;
        }

        return null;
    }

    /// <summary>Whether <c>_model.json</c>, or without it the first record file, is an encrypted envelope.</summary>
    private bool FilesAreEncrypted()
    {
        var modelFile = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (JsonColdStoreFileSystem.FileExists(modelFile))
            return StartsWithEncryptedEnvelope(modelFile);

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (!JsonColdStoreFileSystem.DirectoryExists(entities))
            return false;

        foreach (var entity in Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal))
        {
            var records = Path.Combine(entity, "records");
            if (!JsonColdStoreFileSystem.DirectoryExists(records))
                continue;

            var first = Directory.EnumerateFiles(records)
                .Where(JsonColdStoreRecordFiles.IsRecordFileName)
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();
            if (first is not null)
                return StartsWithEncryptedEnvelope(first);
        }

        return false;
    }

    private static bool StartsWithEncryptedEnvelope(string path)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(path, "The JSONColdStore file cannot be a reparse point.");
        var header = new byte[64];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var read = stream.Read(header, 0, header.Length);
        return JsonColdStorePayloadCodec.IsEncryptedEnvelope(header.AsSpan(0, read));
    }

    private bool HoldsEntityFiles() =>
        JsonColdStoreDirectoryWalker.EnumerateFiles(
            JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities")).Any();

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

        Validate(metadata, JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes));
        ValidateFileFormat(metadata);
        return metadata;
    }

    /// <summary>The bytes of <c>_store.json</c> as <see cref="WriteMetadataAsync"/> would write them, for a journal entry.</summary>
    internal byte[] CreateMetadataBytes(JsonColdStoreStoreMetadata metadata) =>
        EncodeMetadata(JsonSerializer.SerializeToUtf8Bytes(metadata, StoreJsonOptions), metadata.FileFormat);

    internal async Task WriteMetadataAsync(
        JsonColdStoreStoreMetadata metadata,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, StoreJsonOptions);
        var bytes = EncodeMetadata(json, metadata.FileFormat);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            [StoreFileName],
            bytes,
            cancellationToken);
    }

    private static readonly JsonColdStoreFilePath StoreFilePath = JsonColdStoreFilePath.Of(StoreFileName);

    // The store file says what the store id is, so it is bound to its place only.
    private byte[] EncodeMetadata(ReadOnlySpan<byte> json, int fileFormat) =>
        _options.Encryption is null && fileFormat < JsonColdStoreFileBinding.BoundFormat
            ? json.ToArray()
            : JsonColdStorePayloadCodec.Encode(
                json,
                CreateMetadataCodecOptions() with { Files = new JsonColdStoreFileBinding { Format = fileFormat } },
                StoreFilePath);

    private byte[] DecodeMetadata(ReadOnlySpan<byte> bytes) =>
        JsonColdStorePayloadCodec.IsEnvelope(bytes)
            ? JsonColdStorePayloadCodec.Decode(bytes, CreateMetadataCodecOptions() with { Files = null }, StoreFilePath)
            : bytes.ToArray();

    private JsonColdStoreOptions CreateMetadataCodecOptions() =>
        _options.Encryption is null
            ? _options
            : _options with
            {
                Encryption = _options.Encryption with { KeyId = null },
            };

    private void ValidateFileFormat(JsonColdStoreStoreMetadata metadata)
    {
        if (metadata.FileFormat > JsonColdStoreFileBinding.BoundFormat)
            throw new NotSupportedException($"JSONColdStore file format {metadata.FileFormat} is not supported.");

        var bound = metadata.FileFormat == JsonColdStoreFileBinding.BoundFormat;
        if (_options.MinimumFileFormat >= JsonColdStoreFileBinding.BoundFormat
            && (!bound || metadata.FileFormatPending || metadata.EncryptionPending))
        {
            throw new InvalidOperationException(
                "The configured minimum file format is 2, and the store's files are not all in it. To convert a "
                + "store, open it once without MinimumFileFormat, then set it.");
        }
    }

    private void Validate(JsonColdStoreStoreMetadata metadata, bool storeFileEncrypted)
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

        if (_options.Encryption?.RequireEncryptedStore != true)
            return;

        if (!metadata.Policy.EncryptionEnabled)
        {
            throw new InvalidOperationException(
                "The configured encryption policy requires an encrypted JSONColdStore database. "
                + "To convert a plain store, open it once with the key and without RequireEncryptedStore, then set it.");
        }

        // With RequireEncryptedStore the store file has to be encrypted too.
        if (!storeFileEncrypted)
        {
            throw new InvalidOperationException(
                "The configured encryption policy requires an encrypted JSONColdStore database, and _store.json says "
                + "it is encrypted but is not encrypted itself, so it was not written with the key. Nothing was changed. "
                + "Restore _store.json from a backup.");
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
        return JsonColdStoreFileSystem.FileExists(storeFile);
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

    /// <summary>2 when the store's files are bound to the store and to their places; 0 before.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FileFormat { get; init; }

    /// <summary>Set while the conversion to <see cref="FileFormat"/> is not finished.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FileFormatPending { get; init; }

    /// <summary>When the conversion of an existing plain store finished.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EncryptedExistingStoreAt { get; init; }

    /// <summary>How many files the conversion of an existing plain store encrypted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EncryptedExistingFiles { get; init; }

    /// <summary>
    /// Set once all indexes of a store written before 0.2.0 were rebuilt from its records. Only those
    /// stores ever get it; a version that doesn't know it ignores it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? IndexesRebuiltAt { get; init; }

    /// <summary>
    /// A store created before 0.2.0 has no journal: a kill during a save could leave a record without its index
    /// entry. Until its indexes were rebuilt once, they are not trusted. A version that can't be read counts as old.
    /// </summary>
    internal bool IndexesNeedRebuild => IndexesRebuiltAt is null && CreatedBeforeJournal(ProviderVersion);

    internal static bool CreatedBeforeJournal(string providerVersion)
    {
        var end = providerVersion.IndexOfAny(['-', '+']);
        var number = end < 0 ? providerVersion : providerVersion[..end];
        return !Version.TryParse(number, out var version) || version < new Version(0, 2, 0);
    }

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
