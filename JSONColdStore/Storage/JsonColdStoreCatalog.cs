using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreCatalog
{
    internal const int CurrentFormatVersion = 1;

    // A store that holds a record under a name made of the key's exact form. Versions up to 0.2.1 build no
    // such name, so they would answer without the record; this number makes them refuse the store.
    internal const int ExactNamesFormatVersion = 2;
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
        JsonColdStoreDirectoryGuard.CreateDatabaseRoot(_options);

        var storeFile = GetStoreFilePath();
        if (StoreFileExists(storeFile))
        {
            var stored = await LoadAndValidateAsync(cancellationToken);
            if (stored.TakenAsFound)
            {
                await WriteMetadataAsync(stored, cancellationToken);
                await AppendTakenAsFoundAsync(
                    stored,
                    "_store.json was of the first format beside saved files; a repair took them as they are.",
                    cancellationToken);
            }

            return stored;
        }

        // A lost _store.json of a store that was encrypted: without the key nothing is written, not even a new plain
        // _store.json that would make the right key fail afterwards.
        var wasEncrypted = FilesAreEncrypted();
        if (wasEncrypted && _options.Encryption is null)
        {
            throw new InvalidOperationException(
                "This JSONColdStore database is encrypted and requires a configured encryption key.");
        }

        // Before a new store file is written, the key has to be shown to be the one of the files.
        ThrowIfNoEncryptedFileDecrypts();

        var metadata = JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);

        // Files without a _store.json: who wrote them is not known, so their indexes are rebuilt once.
        if (HoldsEntityFiles())
            metadata = metadata with { ProviderVersion = "unknown (no _store.json)" };

        // A store with a key has bound files from the start. Files already bound keep their store id, so a lost
        // _store.json doesn't make them unreadable.
        var protects = _options.Encryption is not null || _options.Integrity.Key is not null;
        var empty = !HoldsStoreContent();
        var found = empty ? null : FindBoundFile();
        var hasHeads = HasHeadsFile();
        // Asked before anything is written: the new store file must not stand for more than the files show.
        ThrowIfFoundFilesAreBelowMinimum(empty, found, hasHeads);
        // A save writes _store.json before the first file it binds, so without it these are not left by one.
        if ((found is not null || hasHeads) && !(_options.TakesFilesAsTheyAre && protects))
            ThrowForSavedFilesWithoutStoreFile();

        if (protects)
        {
            metadata = metadata with
            {
                FileFormat = JsonColdStoreFileBinding.CurrentFormat,
                // Where only old-layout files are there, they are converted and listed also when the store has
                // to be encrypted from the start; a plain one among them is refused by the conversion.
                FileFormatPending = found is null && !empty
                    && (MayConvertFoundFiles() || (_options.MinimumFileFormat <= 1 && !HoldsEntityFiles())),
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

        await WriteMetadataAsync(metadata, cancellationToken);
        if (protects && !empty && (!hasHeads || _options.TakesFilesAsTheyAre))
        {
            await AppendTakenAsFoundAsync(
                metadata,
                hasHeads
                    ? "_store.json was missing; a repair took the files as they are."
                    : "_store.json and _heads.json were missing; the files were taken as they are.",
                cancellationToken);
        }

        return metadata;
    }

    private async Task AppendTakenAsFoundAsync(
        JsonColdStoreStoreMetadata metadata,
        string detail,
        CancellationToken cancellationToken)
    {
        var files = new JsonColdStoreFileBinding();
        files.Take(metadata);
        await new JsonColdStoreEventLog(_options with { Files = files }, metadata.Policy.EncryptionEnabled)
            .AppendAsync(
                "store.taken-as-found",
                detail: detail,
                cancellationToken: cancellationToken,
                evenIfDisabled: true);
    }

    internal static InvalidOperationException SavedFilesWithoutTheirStoreFile() => new(
        "This JSONColdStore folder has files of a converted store, and its _store.json is missing or of the first "
        + "format. Nothing was changed. Restore the whole store from a full backup, or call "
        + "RepairJsonColdStoreAsync(takeFilesAsTheyAre: true) to keep the files as they are now.");

    // What is wrong with the key is said first.
    private void ThrowForSavedFilesWithoutStoreFile()
    {
        if (_options.Encryption is null && FilesAreEncrypted())
        {
            throw new InvalidOperationException(
                "This JSONColdStore database is encrypted and requires a configured encryption key.");
        }

        ThrowIfNoEncryptedFileDecrypts();
        throw SavedFilesWithoutTheirStoreFile();
    }

    /// <summary>
    /// Whether there are files only a converted store has: <c>_heads.json</c>, a bound <c>_model.json</c> or a bound
    /// record. Without <paramref name="every"/> only the first record of each entity is looked at, which is cheap
    /// enough for every open.
    /// </summary>
    internal bool HoldsSavedFiles(bool every)
    {
        if (HasHeadsFile())
            return true;

        var model = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json");
        if (JsonColdStoreFileSystem.FileExists(model) && IsBoundFile(model))
            return true;

        var entities = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities");
        if (!JsonColdStoreFileSystem.DirectoryExists(entities))
            return false;

        foreach (var entity in Directory.EnumerateDirectories(entities))
        {
            var records = Path.Combine(entity, "records");
            if (!JsonColdStoreFileSystem.DirectoryExists(records))
                continue;

            var files = Directory.EnumerateFiles(records).Where(JsonColdStoreRecordFiles.IsRecordFileName);
            if (every ? files.Any(IsBoundFile) : FirstReadableIsBound(files))
                return true;
        }

        return false;
    }

    // A record that can't be read says nothing: the next one is asked, and what needs that record fails on it.
    private bool FirstReadableIsBound(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                return IsBoundFile(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return false;
    }

    // The header says it; the rest of the file is not read.
    private bool IsBoundFile(string path)
    {
        using var stream = JsonColdStoreSafeFiles.OpenRead(_options.RootDirectory, path);
        Span<byte> header = stackalloc byte[64];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return JsonColdStorePayloadCodec.IsBoundEnvelope(header[..read]);
    }

    // For a repair that takes the files as they are: what the store file has to say about saved files.
    private JsonColdStoreStoreMetadata TakeSavedFiles(JsonColdStoreStoreMetadata metadata)
    {
        var found = FindBoundFile();
        return metadata with
        {
            FileFormat = JsonColdStoreFileBinding.CurrentFormat,
            FileFormatPending = false,
            EncryptionPending = false,
            StoreId = found?.StoreId ?? metadata.StoreId,
            KeyedChecksums = _options.Integrity.Key is not null && found is { Keyed: true },
            Policy = metadata.Policy with
            {
                EncryptionEnabled = metadata.Policy.EncryptionEnabled
                    || (_options.Encryption is not null && FilesAreEncrypted()),
            },
            TakenAsFound = true,
        };
    }

    private void ThrowIfNoEncryptedFileDecrypts()
    {
        if (_options.Encryption is null)
            return;

        var files = JsonColdStoreDirectoryWalker.EnumerateFiles(
                JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities"))
            .Prepend(JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_model.json"))
            .Where(JsonColdStoreFileSystem.FileExists);
        var decodeOptions = _options with
        {
            Files = null,
            Encryption = _options.Encryption with { RequireEncryptedStore = false },
            // Only the key of the encryption is asked about here.
            Integrity = _options.Integrity with { Key = null, VerifyOnRead = false },
        };
        var encrypted = false;
        foreach (var file in files)
        {
            var bytes = JsonColdStoreSafeFiles.ReadAllBytes(_options.RootDirectory, file);
            if (!JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
                continue;

            encrypted = true;
            try
            {
                _ = JsonColdStorePayloadCodec.Decode(
                    bytes,
                    decodeOptions,
                    JsonColdStoreFilePath.In(_options.DatabaseDirectory, file));
                return;
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
            {
            }
        }

        if (encrypted)
        {
            throw new InvalidOperationException(
                "This JSONColdStore folder has no _store.json, and none of its encrypted files can be decrypted with "
                + "the configured key. Nothing was changed. Configure the store's key, or restore _store.json from a backup.");
        }
    }

    private bool HasHeadsFile() => JsonColdStoreFileSystem.FileExists(
        JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, JsonColdStoreHeads.FileName));

    // Locks and the mark of a creation that has not seeded yet are no content of a store.
    private bool HoldsStoreContent() =>
        JsonColdStoreFileSystem.DirectoryExists(_options.DatabaseDirectory)
        && JsonColdStoreDirectoryWalker.EnumerateFiles(
                _options.DatabaseDirectory,
                shouldSkipDirectory: directory => string.Equals(
                    Path.GetFileName(directory),
                    "_locks",
                    StringComparison.Ordinal))
            .Any(file => !string.Equals(Path.GetFileName(file), "_seed-pending.json", StringComparison.Ordinal));

    // Without a store file there is only what the files show, and the minimum format holds for them too.
    private void ThrowIfFoundFilesAreBelowMinimum(bool empty, (Guid StoreId, bool Keyed)? found, bool hasHeads)
    {
        if (_options.MinimumFileFormat <= 1 || empty)
            return;

        var format = found is null || !hasHeads ? 1 : JsonColdStoreFileBinding.CurrentFormat;
        if (format < RequiredFormat || (_options.Integrity.Key is not null && found is not { Keyed: true }))
        {
            throw new InvalidOperationException(
                $"The configured minimum file format is {_options.MinimumFileFormat}, the folder has no _store.json, "
                + "and its files don't show that they are all in that format. Nothing was written. Restore _store.json "
                + "from a backup.");
        }
    }

    private bool MayConvertFoundFiles() =>
        _options.Encryption?.RequireEncryptedStore != true
        && _options.MinimumFileFormat <= 1;

    // Formats 3 and 4 give the same protection.
    private int RequiredFormat => Math.Min(_options.MinimumFileFormat, JsonColdStoreFileBinding.BoundFormat);

    /// <summary>The store id and checksum of <c>_model.json</c> or a record file, when one of them is bound.</summary>
    private (Guid StoreId, bool Keyed)? FindBoundFile()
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
            var bytes = JsonColdStoreSafeFiles.ReadAllBytes(_options.RootDirectory, file);
            if (JsonColdStorePayloadCodec.BoundStoreId(bytes) is { } id)
                return (id, JsonColdStorePayloadCodec.HasKeyedChecksum(bytes));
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

    private bool StartsWithEncryptedEnvelope(string path)
    {
        var header = new byte[64];
        using var stream = JsonColdStoreSafeFiles.OpenRead(_options.RootDirectory, path);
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
        if (StoreFileExists(storeFile))
            return await LoadAndValidateAsync(cancellationToken);

        var metadata = JsonColdStoreStoreMetadata.CreateNew(_options, JsonColdStoreProviderInfo.Version);

        // A reader of a folder without a store file holds it to the same minimum and refuses saved files.
        var empty = !HoldsStoreContent();
        var found = empty ? null : FindBoundFile();
        var hasHeads = !empty && HasHeadsFile();
        if (_options.MinimumFileFormat > 1)
            ThrowIfFoundFilesAreBelowMinimum(empty, found, hasHeads);
        if ((found is not null || hasHeads) && !_options.TakesFilesAsTheyAre)
        {
            // A writer may have created the store while this looked at it.
            if (StoreFileExists(storeFile))
                return await LoadAndValidateAsync(cancellationToken);

            ThrowForSavedFilesWithoutStoreFile();
        }

        return metadata;
    }

    internal async Task<JsonColdStoreStoreMetadata> LoadAndValidateAsync(
        CancellationToken cancellationToken = default)
    {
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

        // Only for a store opened with a key: the check protects nothing else, and every open would pay for it.
        var withoutItsStoreFile = (_options.Encryption is not null || _options.Integrity.Key is not null)
            && metadata.FileFormat < JsonColdStoreFileBinding.BoundFormat
            && HoldsSavedFiles(every: _options.TakesFilesAsTheyAre);
        if (withoutItsStoreFile && _options.TakesFilesAsTheyAre)
        {
            return TakeSavedFiles(metadata);
        }

        Validate(metadata, JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes));
        ValidateFileFormat(metadata, bytes);
        if (withoutItsStoreFile)
        {
            // A conversion may have written the store file anew while this looked at the files.
            var again = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, GetStoreFilePath(), cancellationToken);
            if (!again.AsSpan().SequenceEqual(bytes))
                return await LoadAndValidateAsync(cancellationToken);

            throw SavedFilesWithoutTheirStoreFile();
        }

        return metadata;
    }

    /// <summary>The bytes of <c>_store.json</c> as <see cref="WriteMetadataAsync"/> would write them, for a journal entry.</summary>
    internal byte[] CreateMetadataBytes(JsonColdStoreStoreMetadata metadata)
    {
        // Written with a save: a store of format 3 gets this release's number with it.
        if (metadata.FileFormat == JsonColdStoreFileBinding.BoundFormat)
            metadata = metadata with { FileFormat = JsonColdStoreFileBinding.CurrentFormat };

        return EncodeMetadata(JsonSerializer.SerializeToUtf8Bytes(metadata, StoreJsonOptions), metadata);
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

    // The store file says what the store id is, so it is bound to its place only.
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

    private byte[] DecodeMetadata(ReadOnlySpan<byte> bytes)
    {
        // A store file in an envelope that is not encrypted was written with an integrity key. One without that
        // key's checksum, or without the key to check it, is refused before it is unpacked.
        if (JsonColdStorePayloadCodec.IsPlainEnvelope(bytes))
        {
            if (!JsonColdStorePayloadCodec.HasKeyedChecksum(bytes))
                throw NoKeyedChecksum();

            if (_options.Integrity.Key is null)
            {
                // A store file that is not encrypted, opened with an encryption key: the key is being added.
                throw _options.Encryption is null
                    ? NoIntegrityKey()
                    : NoIntegrityKey(" Configure the store's integrity key, then add the encryption key.");
            }
        }

        return JsonColdStorePayloadCodec.IsEnvelope(bytes)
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
    }

    private static InvalidOperationException NoIntegrityKey(string hint = "") => new(
        "This store was written with an integrity key, and none is configured. Nothing was changed." + hint);

    private static InvalidOperationException NoKeyedChecksum() => new(
        "_store.json carries no keyed checksum, and the store has an integrity key. Nothing was changed. "
        + "Restore _store.json from a backup.");

    private JsonColdStoreOptions CreateMetadataCodecOptions() =>
        _options.Encryption is null
            ? _options
            : _options with
            {
                Encryption = _options.Encryption with { KeyId = null },
            };

    // What the store file says about the files has to fit what it is itself.
    private void ValidateFileFormat(JsonColdStoreStoreMetadata metadata, ReadOnlySpan<byte> bytes)
    {
        if (metadata.FileFormat > JsonColdStoreFileBinding.CurrentFormat)
            throw new NotSupportedException($"JSONColdStore file format {metadata.FileFormat} is not supported.");

        var bound = metadata.FileFormat >= JsonColdStoreFileBinding.BoundFormat;
        var keyConfigured = _options.Integrity.Key is not null;
        if (_options.MinimumFileFormat > 1
            && (metadata.FileFormat < RequiredFormat
                || metadata.FileFormatPending
                || metadata.EncryptionPending
                || (keyConfigured && !metadata.KeyedChecksums)))
        {
            throw new InvalidOperationException(
                $"The configured minimum file format is {_options.MinimumFileFormat}, and the store's files are not "
                + "all in it. To convert a store, open it once without MinimumFileFormat, then set it.");
        }

        if (!bound)
            return;

        if (JsonColdStorePayloadCodec.BoundStoreId(bytes) != metadata.StoreId)
        {
            throw new InvalidOperationException(
                "_store.json says the store's files are bound to their places, and it is not itself. "
                + "Nothing was changed. Restore _store.json from a backup.");
        }

        if (metadata.KeyedChecksums && !keyConfigured)
            throw NoIntegrityKey();

        // Only an encrypted store file may still be without one: the integrity key is being added to the store.
        if (keyConfigured
            && !JsonColdStorePayloadCodec.HasKeyedChecksum(bytes)
            && (metadata.KeyedChecksums || !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes)))
            throw NoKeyedChecksum();
    }

    private void Validate(JsonColdStoreStoreMetadata metadata, bool storeFileEncrypted)
    {
        if (metadata.StoreId == Guid.Empty)
            throw new InvalidDataException("The JSONColdStore metadata store id is invalid.");

        if (metadata.FormatVersion is not (CurrentFormatVersion or ExactNamesFormatVersion))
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

    /// <summary>
    /// 2 when the store's files are bound to the store and to their places, 3 when what was saved is also written
    /// down; 0 before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FileFormat { get; init; }

    /// <summary>Set on what a repair reads in place of a store file it has to write anew.</summary>
    [JsonIgnore]
    internal bool TakenAsFound { get; init; }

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
