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

        ThrowIfFormat3LostItsStoreFile();

        var metadata = NewStoreMetadata();
        await WriteMetadataAsync(metadata, cancellationToken);
        return metadata;
    }

    /// <summary>
    /// Refuses what opening for writing would refuse, before anything in the folder changes.
    /// </summary>
    internal async Task ThrowIfRefusedAsync(CancellationToken cancellationToken)
    {
        if (StoreFileExists(GetStoreFilePath()))
        {
            _ = await LoadAndValidateAsync(cancellationToken);
            return;
        }

        if (Directory.Exists(_options.DatabaseDirectory))
            _ = NewStoreMetadata();
    }

    // The metadata of a folder without _store.json. It refuses a folder that must not get one.
    private JsonColdStoreStoreMetadata NewStoreMetadata()
    {
        // A lost _store.json of a store that was encrypted: without the key nothing is written, not even a new plain
        // _store.json that would make the right key fail afterwards.
        var wasEncrypted = FilesAreEncrypted();
        if (wasEncrypted && _options.Encryption is null)
        {
            throw new InvalidOperationException(
                "This JSONColdStore database is encrypted and requires a configured encryption key.");
        }

        ThrowIfNoEncryptedFileDecrypts();
        var metadata = JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);

        // A store with a key has bound files from the start. Files already bound keep their store id, so a lost
        // _store.json doesn't make them unreadable.
        var protects = _options.Encryption is not null || _options.Integrity.Key is not null;
        var found = protects ? FindBoundFile() : null;
        var hasHeads = HasHeadsFile();
        ThrowIfFoundFilesAreBelowMinimum(found, hasHeads);
        if (protects)
        {
            var empty = found is null && !FolderHoldsFilesBesidesLocks();
            metadata = metadata with
            {
                FileFormat = found is not null && !hasHeads
                    ? JsonColdStoreFileBinding.BoundFormat
                    : JsonColdStoreFileBinding.CheckedFormat,
                FileFormatPending = found is null && !empty && MayConvertFoundFiles(),
                KeyedChecksums = _options.Integrity.Key is not null && (empty || found is { Keyed: true }),
                StoreId = found?.StoreId ?? metadata.StoreId,
            };
        }

        // A key with files already in the folder (a lost _store.json, or the old layout): they were not
        // written with this key, so the store starts out with the conversion still to do. With
        // RequireEncryptedStore the store starts out encrypted, and a plain record is refused on reading.
        if (metadata.Policy.EncryptionEnabled && MayConvertFoundFiles()
            && !wasEncrypted && FolderHoldsFilesBesidesLocks())
            metadata = metadata with { EncryptionPending = true };

        return metadata;
    }

    private void ThrowIfBelowMinimum(JsonColdStoreStoreMetadata metadata)
    {
        if (_options.MinimumFileFormat > 1
            && (metadata.FileFormat < _options.MinimumFileFormat
                || metadata.FileFormatPending
                || metadata.EncryptionPending
                || (_options.Integrity.Key is not null && !metadata.KeyedChecksums)))
        {
            throw new InvalidOperationException(
                $"The configured minimum file format is {_options.MinimumFileFormat}, and the store's files are not "
                + "all in it. To convert a store, open it once without MinimumFileFormat, then set it.");
        }
    }

    // Locks and an unfinished temporary file, which the next opening for writing deletes, are no content of a store.
    private bool HoldsStoreContent() =>
        Directory.Exists(_options.DatabaseDirectory)
        && JsonColdStoreDirectoryWalker.EnumerateFiles(
                _options.DatabaseDirectory,
                shouldSkipDirectory: directory => Path.GetFileName(directory) == "_locks")
            .Any(file => !Path.GetFileName(file).Contains(".tmp-", StringComparison.Ordinal));

    // Without a store file there is only what the files show, and the minimum format holds for them too.
    private void ThrowIfFoundFilesAreBelowMinimum((Guid StoreId, bool Keyed)? found, bool hasHeads)
    {
        var format = found is null ? 1 : hasHeads ? JsonColdStoreFileBinding.CheckedFormat : JsonColdStoreFileBinding.BoundFormat;
        if (_options.MinimumFileFormat > 1
            && HoldsStoreContent()
            && (format < _options.MinimumFileFormat || (_options.Integrity.Key is not null && found is not { Keyed: true })))
        {
            throw new InvalidOperationException(
                $"The configured minimum file format is {_options.MinimumFileFormat}, the folder has no _store.json, "
                + "and its files don't show that they are in that format. Nothing was changed. Restore _store.json "
                + "from a backup.");
        }
    }

    // Without _store.json nothing else says that the configured key is the store's: one file has to.
    private void ThrowIfNoEncryptedFileDecrypts()
    {
        if (_options.Encryption is null)
            return;

        var files = new List<string>();
        var modelFile = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (File.Exists(modelFile))
            files.Add(modelFile);

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (Directory.Exists(entities))
        {
            files.AddRange(JsonColdStoreDirectoryWalker.EnumerateFiles(entities)
                .Where(file => file.EndsWith(".jcs", StringComparison.Ordinal)
                    || file.EndsWith(".json", StringComparison.Ordinal)));
        }

        var encrypted = false;
        foreach (var file in files)
        {
            JsonColdStoreFileGuard.ThrowIfReparsePoint(file, "The JSONColdStore file cannot be a reparse point.");
            var bytes = File.ReadAllBytes(file);
            if (!JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
                continue;

            var place = JsonColdStoreFilePath.In(_options.DatabaseDirectory, file);
            if (JsonColdStorePayloadCodec.CanDecrypt(bytes, _options.Encryption, place))
                return;

            encrypted = true;
        }

        if (encrypted)
        {
            throw new InvalidOperationException(
                "This JSONColdStore folder has no _store.json, and none of its encrypted files can be decrypted "
                + "with the configured key. Nothing was changed. Configure the store's key, or restore _store.json "
                + "from a backup.");
        }
    }

    private bool MayConvertFoundFiles() =>
        _options.Encryption?.RequireEncryptedStore != true
        && _options.MinimumFileFormat < JsonColdStoreFileBinding.BoundFormat;

    private bool HasHeadsFile() =>
        File.Exists(JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, JsonColdStoreHeads.FileName));

    /// <summary>The store id and checksum of <c>_model.json</c> or a record file, when one of them is bound.</summary>
    private (Guid StoreId, bool Keyed)? FindBoundFile()
    {
        var files = new List<string>();
        var modelFile = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (File.Exists(modelFile))
            files.Add(modelFile);

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (Directory.Exists(entities))
        {
            files.AddRange(JsonColdStoreDirectoryWalker.EnumerateFiles(entities)
                .Where(file => file.EndsWith(".jcs", StringComparison.Ordinal)));
        }

        foreach (var file in files)
        {
            JsonColdStoreFileGuard.ThrowIfReparsePoint(file, "The JSONColdStore file cannot be a reparse point.");
            var bytes = File.ReadAllBytes(file);
            if (JsonColdStorePayloadCodec.BoundStoreId(bytes) is { } id)
                return (id, JsonColdStorePayloadCodec.HasKeyedChecksum(bytes));
        }

        return null;
    }

    /// <summary>Whether <c>_model.json</c>, or without it the first record file, is an encrypted envelope.</summary>
    private bool FilesAreEncrypted()
    {
        var modelFile = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (File.Exists(modelFile))
            return StartsWithEncryptedEnvelope(modelFile);

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (!Directory.Exists(entities))
            return false;

        foreach (var entity in Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal))
        {
            var records = Path.Combine(entity, "records");
            if (!Directory.Exists(records))
                continue;

            var first = Directory.EnumerateFiles(records, "*.jcs")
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
        if (StoreFileExists(storeFile))
            return await LoadAndValidateAsync(cancellationToken);

        // A reader of a folder with files and no store file holds it to the same minimum as a writer, and reads it
        // as the writer's new store file would say.
        return _options.MinimumFileFormat > 1 && HoldsStoreContent()
            ? NewStoreMetadata()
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

        // A later format is named first: what else it holds is not this version's to judge.
        if (metadata.FileFormat > JsonColdStoreFileBinding.CheckedFormat)
        {
            throw new NotSupportedException(
                $"A later version of JSONColdStore wrote this store (file format {metadata.FileFormat}), so this "
                + "version can't open it. Nothing was changed. A copy of the store from before the update opens here.");
        }

        Validate(metadata, JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes));
        ValidateFileFormat(metadata, bytes);
        return metadata;
    }

    internal async Task WriteMetadataAsync(
        JsonColdStoreStoreMetadata metadata,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, StoreJsonOptions);
        var bytes = EncodeMetadata(json, metadata);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            [StoreFileName],
            bytes,
            cancellationToken);
    }

    private static readonly JsonColdStoreFilePath StoreFilePath = JsonColdStoreFilePath.Of(StoreFileName);

    private byte[] EncodeMetadata(ReadOnlySpan<byte> json, JsonColdStoreStoreMetadata metadata) =>
        _options.Encryption is null && metadata.FileFormat < JsonColdStoreFileBinding.BoundFormat
            ? json.ToArray()
            : JsonColdStorePayloadCodec.Encode(
                json,
                CreateMetadataCodecOptions() with
                {
                    Files = new JsonColdStoreFileBinding { Format = metadata.FileFormat, StoreId = metadata.StoreId },
                },
                StoreFilePath);

    private byte[] DecodeMetadata(ReadOnlySpan<byte> bytes) =>
        JsonColdStorePayloadCodec.IsEnvelope(bytes)
            // A checksum the file has is verified here; which one it has to have is checked against what it says.
            ? JsonColdStorePayloadCodec.Decode(
                bytes,
                CreateMetadataCodecOptions() with
                {
                    Files = new JsonColdStoreFileBinding(),
                    Integrity = _options.Integrity with
                    {
                        VerifyOnRead = _options.Integrity.VerifyOnRead
                            || (_options.Integrity.Key is not null && JsonColdStorePayloadCodec.HasChecksum(bytes)),
                    },
                },
                StoreFilePath)
            : bytes.ToArray();

    // What the store file says about the files has to fit what it is itself.
    private void ValidateFileFormat(JsonColdStoreStoreMetadata metadata, ReadOnlySpan<byte> bytes)
    {
        var bound = metadata.FileFormat >= JsonColdStoreFileBinding.BoundFormat;
        var keyConfigured = _options.Integrity.Key is not null;
        ThrowIfBelowMinimum(metadata);

        if (!bound)
            return;

        if (JsonColdStorePayloadCodec.BoundStoreId(bytes) != metadata.StoreId)
        {
            throw new InvalidOperationException(
                "_store.json says the store's files are bound to their places, and it is not itself. "
                + "Nothing was changed. Restore _store.json from a backup.");
        }

        if (metadata.KeyedChecksums && !keyConfigured)
        {
            throw new InvalidOperationException(
                "This store was written with an integrity key, and none is configured. Nothing was changed.");
        }

        // Only an encrypted store file may still be without one: the integrity key is being added to the store.
        if (keyConfigured
            && !JsonColdStorePayloadCodec.HasKeyedChecksum(bytes)
            && (metadata.KeyedChecksums || !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes)))
        {
            throw new InvalidOperationException(
                "_store.json carries no keyed checksum, and the store has an integrity key. Nothing was changed. "
                + "Restore _store.json from a backup.");
        }
    }

    private JsonColdStoreOptions CreateMetadataCodecOptions() =>
        _options.Encryption is null
            ? _options
            : _options with
            {
                Encryption = _options.Encryption with { KeyId = null },
            };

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

    /// <summary>2 when the store's files are bound to the store and to their places; 0 before.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FileFormat { get; init; }

    /// <summary>Set while the conversion to <see cref="FileFormat"/> is not finished.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FileFormatPending { get; init; }

    /// <summary>Every file of the store carries a keyed checksum, or will when the pending conversion is done.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyedChecksums { get; init; }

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
