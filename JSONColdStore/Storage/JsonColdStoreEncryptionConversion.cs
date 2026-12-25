using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>Limits of one conversion, and a hook that tests use to stop it at a chosen point.</summary>
internal sealed record JsonColdStoreEncryptionConversionSettings
{
    /// <summary>Files per journal batch.</summary>
    internal int BatchFiles { get; init; } = 256;

    /// <summary>Bytes per journal batch; a batch ends when either limit is reached.</summary>
    internal long BatchBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Called after the switch, after every batch and after every step; an exception stops the conversion there.</summary>
    internal Action<string>? AfterStep { get; init; }
}

/// <summary>What one open of a store did to turn a plain store into an encrypted one.</summary>
internal sealed record JsonColdStoreEncryptionConversionResult(
    int Files,
    string Directory,
    IReadOnlyList<string> NotEncrypted);

internal sealed record JsonColdStoreEncryptionOutcome(
    JsonColdStoreStoreMetadata Metadata,
    JsonColdStoreRecordStore Records,
    JsonColdStoreEncryptionConversionResult? Conversion);

/// <summary>
/// Encrypts a store that was written without a key, once a key is configured. The store is switched
/// first (<c>_store.json</c> says encrypted and pending), so every later write is already encrypted
/// and a process without the key is refused; then every plain file is rewritten, and pending is cleared.
/// Every step can be repeated: a file that is already encrypted is skipped, so a crash leaves
/// pending set and the next writer continues where the walk finds plain files.
/// </summary>
internal sealed class JsonColdStoreEncryptionConversion
{
    private const string RecordsDirectoryName = "records";
    private const string ConvertingPrefix = "_converting-";
    private const string LegacyIndexPrefix = "_index_";

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreRecordStore _records;
    private readonly JsonColdStoreEncryptionConversionSettings _settings;
    private readonly JsonColdStoreEventLog _eventLog;
    private readonly JsonColdStoreLegacyRecordStore _legacy;
    private readonly JsonColdStoreJournalBatch _batch = new();
    private readonly string _root;
    private readonly HashSet<string> _legacyFolders;
    private readonly List<string> _notEncrypted = [];
    // Encrypted files that the configured key can't decrypt; they stay as they are.
    private readonly SortedSet<string> _keptUndecryptable = new(StringComparer.Ordinal);
    private long _batchBytes;
    private Dictionary<string, string>? _hashes;
    private string? _hashesEntity;
    private bool _hashesChanged;

    private JsonColdStoreEncryptionConversion(
        JsonColdStoreOptions options,
        JsonColdStoreRecordStore records,
        JsonColdStoreEncryptionConversionSettings settings,
        IReadOnlyCollection<string>? legacyFolders)
    {
        _legacyFolders = new HashSet<string>(legacyFolders ?? [], StringComparer.Ordinal);
        _options = options;
        _records = records;
        _settings = settings;
        _eventLog = new JsonColdStoreEventLog(options, protectEvents: true);
        _legacy = new JsonColdStoreLegacyRecordStore(options);
        _root = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory);
    }

    /// <summary>
    /// Before anything is written to a plain store that a key is added to: a store with keyed checksums and no
    /// integrity key configured is refused, because encrypting it has to check them. When an integrity key is configured and
    /// the store's keyed checksums (in _store.json, _model.json and the records, up to the first one that matches) all
    /// fail to match it, refuse. Otherwise the whole store would end up under two keys that neither opens with a check on read.
    /// </summary>
    internal static async Task RefuseWrongIntegrityKeyAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Encryption is null && options.Integrity.Key is null)
            return;

        var storeFile = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, JsonColdStoreCatalog.StoreFileName);
        JsonColdStoreStoreMetadata? metadata = null;
        // A plain store file whose checksum the configured key doesn't match: the other files say whether the key is
        // wrong or the store file is damaged.
        ExceptionDispatchInfo? unreadStoreFile = null;
        try
        {
            metadata = await new JsonColdStoreCatalog(options)
                .LoadIfExistsOrCreateTransientAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException exception) when (options.Encryption is not null
            && options.Integrity.Key is not null
            && JsonColdStorePayloadCodec.IsChecksumMismatch(exception, out var keyed)
            && keyed)
        {
            var stored = await JsonColdStoreFileReader.ReadAllBytesAsync(options, storeFile, cancellationToken).ConfigureAwait(false);
            if (!JsonColdStorePayloadCodec.IsPlainEnvelope(stored))
                throw;

            unreadStoreFile = ExceptionDispatchInfo.Capture(exception);
        }

        // A store already bound has its key compared through the store file, unless the integrity key is being added.
        // Without a store file the key is compared with the files, also when they are bound.
        if (metadata is not null
            && JsonColdStoreCatalog.StoreFileExists(storeFile)
            && metadata.FileFormat >= JsonColdStoreFileBinding.BoundFormat
            && (options.Integrity.Key is null || metadata.KeyedChecksums)
            && (options.Encryption is null || metadata.Policy.EncryptionEnabled))
        {
            return;
        }

        // One file that matches is proof that the key is the store's own (a save with a wrong key goes through on 0.2.0,
        // so a file by name can be the odd one); the refusal needs a keyed checksum that did not match and no file that did.
        var mismatch = false;
        var root = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory);
        foreach (var path in EnumerateCheckedFiles(root))
        {
            // Only the start of a file that may be a plain record: the header says whether it is worth reading.
            try
            {
                await using var stream = JsonColdStoreSafeFiles.OpenRead(options.RootDirectory, path);
                var header = new byte[64];
                var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken)
                    .ConfigureAwait(false);
                if (!JsonColdStorePayloadCodec.IsEnvelope(header.AsSpan(0, read)))
                    continue;

                if (options.Integrity.Key is null)
                {
                    if (JsonColdStorePayloadCodec.HasKeyedChecksum(header.AsSpan(0, read)))
                    {
                        throw new InvalidOperationException(
                            "This store was written with an integrity key, and none is configured. Nothing was changed. "
                            + "Configure the store's integrity key, then add the encryption key.");
                    }

                    continue;
                }
            }
            catch (UnauthorizedAccessException) when (options.Integrity.Key is null)
            {
                // Without a key to compare there is only the header to see. The conversion reads every file
                // and reports the one it can't read.
                continue;
            }

            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(options, path, cancellationToken).ConfigureAwait(false);
            var place = JsonColdStoreFilePath.In(options.DatabaseDirectory, path);
            if (JsonColdStorePayloadCodec.MatchesKeyedIntegrity(bytes, options.Integrity.Key, place) is not { } matches)
                continue;

            if (matches)
            {
                unreadStoreFile?.Throw();
                return;
            }

            mismatch = true;
        }

        if (mismatch)
        {
            throw new InvalidOperationException(
                "The integrity key doesn't match the one this store was written with. Nothing was changed. "
                + "Use the store's own integrity key, then add the encryption key.");
        }
    }

    private static IEnumerable<string> EnumerateCheckedFiles(string root)
    {
        foreach (var name in new[] { JsonColdStoreCatalog.StoreFileName, "_model.json" })
        {
            var path = Path.Combine(root, name);
            if (JsonColdStoreFileSystem.FileExists(path))
                yield return path;
        }

        var entities = Path.Combine(root, "entities");
        if (!JsonColdStoreFileSystem.DirectoryExists(entities))
            yield break;

        foreach (var entity in Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal))
        {
            var records = Path.Combine(entity, RecordsDirectoryName);
            if (!JsonColdStoreFileSystem.DirectoryExists(records))
                continue;

            foreach (var file in Directory.EnumerateFiles(records).Where(JsonColdStoreRecordFiles.IsRecordFileName).Order(StringComparer.Ordinal))
                yield return file;
        }
    }

    // Files under another key id can be read with that id or with none, but not once the store says that every file
    // is in the new format. All are looked at before the first change: one conversion reads them all anyway.
    private static async Task RefuseAnotherKeyIdAsync(JsonColdStoreOptions options, CancellationToken cancellationToken)
    {
        if (options.Encryption is not { KeyId.Length: > 0 })
            return;

        foreach (var path in EnumerateCheckedFiles(JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory)))
        {
            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(options, path, cancellationToken).ConfigureAwait(false);
            var place = JsonColdStoreFilePath.In(options.DatabaseDirectory, path);
            if (JsonColdStorePayloadCodec.IsOfAnotherKeyId(bytes, options, place))
                throw AnotherKeyId(place, "Nothing was changed.");
        }
    }

    private static InvalidOperationException AnotherKeyId(JsonColdStoreFilePath file, string state) =>
        new(
            $"The file {file.Value} was encrypted with the store's key under another key id than the configured one. "
            + state + " Configure the key id that the store was written with, or none.");

    /// <summary>
    /// The one entry point, for writers: switches a plain store to encrypted when a key is configured,
    /// and converts it while the metadata says so. Returns the store's new metadata and record store.
    /// </summary>
    internal static async Task<JsonColdStoreEncryptionOutcome> EnsureEncryptedAsync(
        JsonColdStoreOptions options,
        JsonColdStoreCatalog catalog,
        JsonColdStoreStoreMetadata metadata,
        JsonColdStoreRecordStore records,
        JsonColdStoreEncryptionConversionSettings? settings,
        IReadOnlyCollection<string>? legacyFolders,
        Action<string>? onEncrypting,
        CancellationToken cancellationToken)
    {
        settings ??= new JsonColdStoreEncryptionConversionSettings();
        // A key, for encryption or integrity, also means files bound to the store and their places.
        if (options.Encryption is null && options.Integrity.Key is null)
            return new JsonColdStoreEncryptionOutcome(metadata, records, null);

        var encrypt = options.Encryption is not null && !metadata.Policy.EncryptionEnabled;
        var addKey = options.Integrity.Key is not null && !metadata.KeyedChecksums;
        var rewrite = encrypt || addKey || metadata.FileFormat < JsonColdStoreFileBinding.BoundFormat;

        // The conversion says so in the store file before it binds the first file: a store file of the first
        // format beside bound files is not from a save.
        if (metadata.FileFormat < JsonColdStoreFileBinding.BoundFormat
            && !metadata.FileFormatPending
            && !options.TakesFilesAsTheyAre
            && catalog.HoldsSavedFiles(every: true))
        {
            throw JsonColdStoreCatalog.SavedFilesWithoutTheirStoreFile();
        }

        // In a store that was already encrypted, a plain file is one reads refuse when encryption is required.
        var plain = !encrypt && !metadata.EncryptionPending && (rewrite || metadata.FileFormatPending)
            ? ListPlainFiles(options, legacyFolders)
            : [];
        if (plain.Count > 0 && options.Encryption?.RequireEncryptedStore == true)
        {
            throw new InvalidOperationException(
                "The store requires encrypted payloads, and these files are not encrypted: "
                + string.Join(", ", plain)
                + ". Nothing was changed. Move them out of the store, or convert it once without RequireEncryptedStore.");
        }

        if (rewrite || metadata.FileFormatPending)
            await RefuseAnotherKeyIdAsync(options, cancellationToken).ConfigureAwait(false);

        if (rewrite)
        {
            metadata = metadata with
            {
                Policy = metadata.Policy with { EncryptionEnabled = metadata.Policy.EncryptionEnabled || encrypt },
                EncryptionPending = metadata.EncryptionPending || encrypt,
                FileFormat = JsonColdStoreFileBinding.CurrentFormat,
                FileFormatPending = true,
                KeyedChecksums = metadata.KeyedChecksums || addKey,
            };
            options.Files?.Take(metadata);
            await catalog.WriteMetadataAsync(metadata, cancellationToken).ConfigureAwait(false);
            records = new JsonColdStoreRecordStore(
                options,
                protectManifests: metadata.Policy.EncryptionEnabled,
                allowStorageMutations: true,
                protectRecordPayloads: true);
            settings.AfterStep?.Invoke("switched");
        }

        if (plain.Count > 0 && options.Encryption is not null)
        {
            await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
                "store.converted-plain-files",
                detail: string.Join(", ", plain),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var encrypting = metadata.EncryptionPending;
        var rewriting = encrypting || metadata.FileFormatPending;
        if (!rewriting)
            return new JsonColdStoreEncryptionOutcome(metadata, records, null);

        // The files aren't counted before the walk, and the folder isn't walked twice for a number.
        if (encrypting)
            onEncrypting?.Invoke(options.DatabaseDirectory);
        var conversion = new JsonColdStoreEncryptionConversion(options, records, settings, legacyFolders);
        var files = await conversion.ConvertAsync(cancellationToken).ConfigureAwait(false);
        // What the files hold is written down before others are refused.
        await JsonColdStoreHeads.RebuildAsync(
                options,
                metadata.Policy.EncryptionEnabled,
                cancellationToken,
                conversion._legacyFolders)
            .ConfigureAwait(false);
        settings.AfterStep?.Invoke("heads");
        // Before the pending marks are cleared: a conversion stopped here runs again and names them again.
        if (conversion._keptUndecryptable.Count > 0)
        {
            await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
                "store.kept-undecryptable-files",
                detail: string.Join(", ", conversion._keptUndecryptable),
                cancellationToken: cancellationToken,
                evenIfDisabled: true).ConfigureAwait(false);
        }

        metadata = metadata with
        {
            EncryptionPending = false,
            FileFormat = JsonColdStoreFileBinding.CurrentFormat,
            FileFormatPending = false,
            EncryptedExistingStoreAt = encrypting ? DateTimeOffset.UtcNow : metadata.EncryptedExistingStoreAt,
            EncryptedExistingFiles = metadata.EncryptedExistingFiles + (encrypting ? files : 0),
        };
        await catalog.WriteMetadataAsync(metadata, cancellationToken).ConfigureAwait(false);
        options.Files?.Take(metadata);
        settings.AfterStep?.Invoke("pending-cleared");
        if (!encrypting)
            return new JsonColdStoreEncryptionOutcome(metadata, records, null);

        await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
            "store.encrypted-existing",
            detail: files.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new JsonColdStoreEncryptionOutcome(
            metadata,
            records,
            new JsonColdStoreEncryptionConversionResult(files, options.DatabaseDirectory, conversion._notEncrypted));
    }

    private async Task<int> ConvertAsync(CancellationToken cancellationToken)
    {
        var files = 0;
        var entitiesDirectory = Path.Combine(_root, "entities");
        if (JsonColdStoreFileSystem.PathExists(entitiesDirectory))
        {
            foreach (var entityDirectory in EnumerateSafeDirectories(entitiesDirectory))
                files += await ConvertEntityAsync(entityDirectory, cancellationToken).ConfigureAwait(false);
        }

        Step("entities");
        files += await ConvertDocumentAsync(["_model.json"], cancellationToken).ConfigureAwait(false);
        await FlushAsync(cancellationToken).ConfigureAwait(false);
        Step("model");

        // What no read takes as a record is only wrapped for encryption; a format conversion leaves it as it is.
        if (_options.Encryption is null)
            return files + await ConvertSnapshotsAsync(cancellationToken).ConfigureAwait(false);

        // Before they are wrapped, so that each is bound to the name it keeps. Files under _transactions/failed are
        // named by their save, not by a key.
        RenameQuarantinedFiles();
        Step("quarantine-names");

        files += await ReplaceFilesAsync(
            Path.Combine(_root, "_transactions", "failed"),
            "*",
            recursive: false,
            WrapWhole,
            cancellationToken).ConfigureAwait(false);
        Step("failed");
        files += await ReplaceFilesAsync(
            Path.Combine(_root, "_quarantine"),
            "*",
            recursive: true,
            WrapWhole,
            cancellationToken).ConfigureAwait(false);
        Step("quarantine");
        files += await ReplaceFilesAsync(
            Path.Combine(_root, "_events"),
            "*.jsonl",
            recursive: false,
            ProtectEventLines,
            cancellationToken).ConfigureAwait(false);
        Step("events");

        files += await ConvertOldLayoutAsync(cancellationToken).ConfigureAwait(false);
        Step("old-layout");
        files += await ConvertSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        Step("snapshots");
        return files;
    }

    // ----- entities/<E>/: records, indexes, hashes ---------------------------------------------

    private async Task<int> ConvertEntityAsync(string entityDirectory, CancellationToken cancellationToken)
    {
        var segment = Path.GetFileName(entityDirectory);
        string entityName;
        try
        {
            entityName = JsonColdStoreNameEncoder.DecodePathSegment(segment);
        }
        catch (InvalidDataException)
        {
            // A folder a person made: no entity of the store has such a name, and 0.2.0 never touched it.
            _notEncrypted.Add("entities/" + segment);
            return 0;
        }

        // The stamps of a plain store name its records by their keys, and an encrypted store has no use for them.
        var stampsPath = Path.Combine(entityDirectory, "stamps.json");
        if (JsonColdStoreFileSystem.FileOrLinkExists(stampsPath))
            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, stampsPath);

        // An interrupted conversion may be finished with RequireEncryptedStore on: the hash files still to be
        // converted are plain.
        var hashStore = new JsonColdStoreHashStore(
            _options with
            {
                Encryption = _options.Encryption is null
                    ? null
                    : _options.Encryption with { RequireEncryptedStore = false },
            },
            _options.Encryption is not null,
            _batch);
        var hashesPath = Path.Combine(entityDirectory, "hashes.json");
        var hashesWerePlain = JsonColdStoreFileSystem.PathExists(hashesPath) && !IsEncrypted(
            await JsonColdStoreFileReader.ReadAllBytesAsync(_options, hashesPath, cancellationToken)
                .ConfigureAwait(false));

        _hashes = null;
        _hashesEntity = entityName;
        _hashesChanged = false;
        if (JsonColdStoreFileSystem.PathExists(hashesPath))
        {
            try
            {
                _hashes = await hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or CryptographicException)
            {
                // A broken hash document is still encrypted, as it is, below.
            }
        }

        var files = 0;
        var recordsDirectory = Path.Combine(entityDirectory, RecordsDirectoryName);
        if (JsonColdStoreFileSystem.PathExists(recordsDirectory))
            files += await ConvertRecordsAsync(segment, recordsDirectory, cancellationToken).ConfigureAwait(false);

        var indexesDirectory = Path.Combine(entityDirectory, "indexes");
        if (JsonColdStoreFileSystem.PathExists(indexesDirectory))
        {
            JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(indexesDirectory);
            foreach (var indexPath in Directory.EnumerateFiles(indexesDirectory, "*.json").Order(StringComparer.Ordinal))
            {
                files += await ConvertDocumentAsync(
                    ["entities", segment, "indexes", Path.GetFileName(indexPath)],
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // The hash document is staged with the records it changes; this covers one nothing changed.
        await FlushAsync(cancellationToken, hashStore).ConfigureAwait(false);
        _ = await ConvertDocumentAsync(["entities", segment, "hashes.json"], cancellationToken).ConfigureAwait(false);
        await FlushAsync(cancellationToken).ConfigureAwait(false);
        if (hashesWerePlain)
            files++;

        _hashes = null;
        Step("entity");
        return files;
    }

    private async Task<int> ConvertRecordsAsync(
        string entitySegment,
        string recordsDirectory,
        CancellationToken cancellationToken)
    {
        JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(recordsDirectory);
        var hashStore = new JsonColdStoreHashStore(_options, _options.Encryption is not null, _batch);
        var files = 0;
        var names = JsonColdStoreRecordNames.For(_options, entitySegment);

        // One name per record id, the one a read returns; the rest are shadowed copies and go in the same batch.
        foreach (var path in JsonColdStoreRecordFiles.Enumerate(recordsDirectory, names).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
                .ConfigureAwait(false);
            var stem = Path.GetFileNameWithoutExtension(path);
            var recordId = names.TryId(stem);

            // In an encrypted store the file moves to the sealed name; otherwise it keeps its name when it already
            // is an envelope. A name that is no record name stays (a read reports that as before). A plain file
            // moves to .jcs and its .json is deleted below.
            var newStem = recordId is not null && names.Sealed ? names.Name(recordId) : stem;
            var renamed = !string.Equals(newStem, stem, StringComparison.Ordinal);
            var movedName = recordId is not null && (renamed || JsonColdStoreRecordFiles.IsPlainPath(path))
                ? newStem + JsonColdStoreRecordFiles.EnvelopeExtension
                : Path.GetFileName(path);
            var encoded = Protect(
                bytes,
                JsonColdStoreFilePath.In(_options.DatabaseDirectory, path),
                JsonColdStoreFilePath.Of("entities", entitySegment, RecordsDirectoryName, movedName));
            var fileName = encoded is not null ? movedName : Path.GetFileName(path);
            var targetSegments = new[] { "entities", entitySegment, RecordsDirectoryName, fileName };
            if (encoded is not null)
            {
                _batch.Stage(targetSegments, encoded);
                _batchBytes += encoded.Length;
                if (!string.Equals(fileName, Path.GetFileName(path), StringComparison.Ordinal))
                    _records.StageDeleteIfExists(_batch, path);

                // A long name doesn't give its id back: hashes.json has to list it from the step that renames it.
                if (recordId is not null && names.Sealed && JsonColdStoreSealedNames.IsLong(newStem))
                {
                    _hashes ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    _hashes[recordId] = string.Empty;
                }

                if (recordId is not null && _hashes is not null && _hashes.ContainsKey(recordId))
                {
                    _hashes[recordId] = JsonColdStoreHashStore.ComputeHash(encoded);
                    _hashesChanged = true;
                }

                files++;
            }

            // A file that stays because it can't be decrypted keeps its other copies too.
            if (recordId is not null && !_keptUndecryptable.Contains(RelativePath(path)))
                _records.StageSiblingDeletes(_batch, targetSegments, names, recordId);

            if (_batch.Files.Count >= _settings.BatchFiles || _batchBytes >= _settings.BatchBytes)
                await FlushAsync(cancellationToken, hashStore).ConfigureAwait(false);
        }

        await FlushAsync(cancellationToken, hashStore).ConfigureAwait(false);
        return files;
    }

    /// <summary>Stages a document (an index, the hashes, the model) under its own name when it is not encrypted yet.</summary>
    private async Task<int> ConvertDocumentAsync(string[] segments, CancellationToken cancellationToken)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, segments);
        if (!JsonColdStoreFileSystem.PathExists(path))
            return 0;

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
            .ConfigureAwait(false);
        var place = JsonColdStoreFilePath.Of(segments);
        var encoded = Protect(bytes, place, place);
        if (encoded is null)
            return 0;

        _batch.Stage(segments, encoded);
        _batchBytes += encoded.Length;
        if (_batch.Files.Count >= _settings.BatchFiles || _batchBytes >= _settings.BatchBytes)
            await FlushAsync(cancellationToken).ConfigureAwait(false);

        return 1;
    }

    /// <summary>Applies the batch, with the entity's hash document when records changed in it.</summary>
    private async Task FlushAsync(CancellationToken cancellationToken, JsonColdStoreHashStore? hashStore = null)
    {
        if (_hashesChanged && _hashes is not null && _hashesEntity is not null)
        {
            var store = hashStore ?? new JsonColdStoreHashStore(_options, _options.Encryption is not null, _batch);
            await store.WriteAllAsync(_hashesEntity, _hashes, cancellationToken).ConfigureAwait(false);
            _hashesChanged = false;
        }

        if (_batch.IsEmpty)
            return;

        await _records.Journal.CommitAsync(_batch, cancellationToken).ConfigureAwait(false);

        // A commit that is not in place is not converted: going on would clear EncryptionPending for files still plain.
        _records.Journal.ThrowIfUnfinished();
        _batchBytes = 0;
        Step("batch");
    }

    // ----- quarantined files: the key leaves their names -----------------------------------------

    // The time and unique part that a repair puts before the record's file name: 21 digits, '-', 32 hex digits.
    private const int QuarantinePrefixLength = 54;

    private void RenameQuarantinedFiles()
    {
        var quarantine = Path.Combine(_root, "_quarantine");
        if (!JsonColdStoreFileSystem.PathExists(quarantine))
            return;

        foreach (var path in JsonColdStoreDirectoryWalker.EnumerateFiles(quarantine, "*", null, IsLink).ToArray())
        {
            if (!JsonColdStoreRecordFiles.IsRecordFileName(path))
                continue;

            var stem = Path.GetFileNameWithoutExtension(path);
            var extension = Path.GetExtension(path);
            var directory = Path.GetDirectoryName(path)!;
            // _quarantine/<kind>/<entity folder>/<file>; 0.2.0 wrote the files without the entity folder.
            var parts = Path.GetRelativePath(quarantine, path).Split(Path.DirectorySeparatorChar);
            var folder = parts.Length == 3 && parts[1] != "_none" ? parts[1] : null;

            if (stem.Length > QuarantinePrefixLength + 1
                && stem[QuarantinePrefixLength] == '-'
                && IsQuarantinePrefix(stem.AsSpan(0, QuarantinePrefixLength)))
            {
                var prefix = stem[..QuarantinePrefixLength];
                var name = stem[(QuarantinePrefixLength + 1)..];
                if (folder is null)
                {
                    // Without its folder no sealed name can be made: the key is left out.
                    JsonColdStoreSafeFiles.Move(
                        _options.RootDirectory,
                        path,
                        Path.Combine(directory, prefix + extension),
                        overwrite: false);
                    continue;
                }

                if (SealedName(folder, name) is not { } sealedName)
                    continue;

                var fileName = prefix + "-" + sealedName + extension;
                if (Encoding.UTF8.GetByteCount(fileName) > JsonColdStoreNameEncoder.MaxFileNameLength)
                {
                    fileName = prefix + extension;
                    JsonColdStoreAtomicFileWriter.Write(
                        _options.RootDirectory,
                        Path.Combine(directory, prefix + JsonColdStoreRecordStore.QuarantineNoteExtension),
                        Encoding.UTF8.GetBytes($"entities/{folder}/records/{sealedName}{extension}"));
                }

                JsonColdStoreSafeFiles.Move(
                    _options.RootDirectory,
                    path,
                    Path.Combine(directory, fileName),
                    overwrite: false);
                continue;
            }

            // A file with a short name has a note beside it that says which record file it was.
            var note = Path.ChangeExtension(path, JsonColdStoreRecordStore.QuarantineNoteExtension);
            if (folder is null || !JsonColdStoreFileSystem.FileExists(note))
                continue;

            string noted;
            using (var reader = new StreamReader(JsonColdStoreSafeFiles.OpenRead(_options.RootDirectory, note)))
                noted = Path.GetFileNameWithoutExtension(reader.ReadToEnd());
            if (SealedName(folder, noted) is { } renamed)
            {
                JsonColdStoreAtomicFileWriter.Write(
                    _options.RootDirectory,
                    note,
                    Encoding.UTF8.GetBytes($"entities/{folder}/records/{renamed}{extension}"));
            }
        }
    }

    private static bool IsQuarantinePrefix(ReadOnlySpan<char> prefix) =>
        prefix[21] == '-'
        && prefix[..21].IndexOfAnyExceptInRange('0', '9') < 0
        && Guid.TryParseExact(prefix[22..], "N", out _);

    // The sealed name for a record file name made of a key, or null when it is sealed already or no record name.
    private string? SealedName(string folder, string name)
    {
        var names = JsonColdStoreRecordNames.For(_options, folder);
        if (!names.Sealed || JsonColdStoreSealedNames.IsSealed(name) || JsonColdStoreSealedNames.IsLong(name))
            return null;

        return names.TryId(name) is { } recordId ? names.Name(recordId) : null;
    }

    // ----- files replaced in place --------------------------------------------------------------

    /// <summary>
    /// Replaces files atomically under their own names, keeping the last-write time: the 30-day deletion
    /// of quarantined files and the event log retention both go by it.
    /// </summary>
    private async Task<int> ReplaceFilesAsync(
        string directory,
        string pattern,
        bool recursive,
        Func<byte[], JsonColdStoreFilePath, byte[]?> transform,
        CancellationToken cancellationToken)
    {
        if (!JsonColdStoreFileSystem.PathExists(directory))
            return 0;

        var files = 0;
        foreach (var path in JsonColdStoreDirectoryWalker.EnumerateFiles(
            directory,
            pattern,
            recursive ? null : _ => true,
            IsLink).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A quarantine note only holds a record's path, which the folder and file names show anyway; wrapped,
            // nobody could read it.
            if (Path.GetExtension(path) == JsonColdStoreRecordStore.QuarantineNoteExtension)
                continue;

            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
                .ConfigureAwait(false);
            var replacement = transform(bytes, JsonColdStoreFilePath.In(_options.DatabaseDirectory, path));
            if (replacement is null)
                continue;

            await JsonColdStoreAtomicFileWriter.WriteAsync(
                _options,
                Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar),
                replacement,
                cancellationToken,
                JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, path)).ConfigureAwait(false);
            files++;
        }

        return files;
    }

    /// <summary>A file nobody reads as a record (a failed manifest, a quarantined file): kept whole inside an envelope.</summary>
    private byte[]? WrapWhole(byte[] bytes, JsonColdStoreFilePath place) =>
        JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes)
            ? null
            : JsonColdStorePayloadCodec.Encode(bytes, _options, place);

    private byte[]? ProtectEventLines(byte[] bytes, JsonColdStoreFilePath place)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var hasByteOrderMark = text.StartsWith('\uFEFF');
        if (hasByteOrderMark)
            text = text[1..];

        var changed = false;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
                continue;

            var protectedLine = _eventLog.ProtectExistingLine(line, place.Value[(place.Value.LastIndexOf('/') + 1)..]);
            if (string.Equals(protectedLine, line, StringComparison.Ordinal))
                continue;

            lines[i] = protectedLine + lines[i][line.Length..];
            changed = true;
        }

        if (!changed)
            return null;

        var result = string.Join('\n', lines);
        return hasByteOrderMark
            ? [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(result)]
            : Encoding.UTF8.GetBytes(result);
    }

    // ----- the old layout: <Type>/<id>.json -----------------------------------------------------

    private async Task<int> ConvertOldLayoutAsync(CancellationToken cancellationToken)
    {
        // Files that are only renamed for a key added to a bound store count too.
        var files = 0;
        foreach (var directory in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal).ToArray())
        {
            var name = Path.GetFileName(directory);
            if (JsonColdStoreOldLayout.IsStoreFolder(name))
                continue;

            // A folder of such a name is a tool's (.git, .vs), unless it is the folder of a type of the model.
            if (!_legacyFolders.Contains(name) && (name.StartsWith('_') || name.StartsWith('.')))
                continue;

            // Only the folders the old-layout reader reads for this model are ours; any other folder
            // (a project's Properties or obj folder, a type that left the model) is not touched, only named.
            if (!_legacyFolders.Contains(name))
            {
                if (!IsLink(directory)
                    && Directory.EnumerateFiles(directory, "*.json").Any(JsonColdStoreOldLayout.IsNotTheList))
                {
                    _notEncrypted.Add(name);
                }

                continue;
            }

            // Passed over, its records would stay plain.
            if (JsonColdStoreFileSystem.IsReparsePoint(directory))
                throw JsonColdStoreLegacyRecordStore.LinkedFolder(_options.DatabaseDirectory, directory);

            foreach (var child in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var childName = Path.GetFileName(child);
                if (IsLink(child))
                    continue;

                // A key-scoped index folder holds values from the records, and goes in one step: renamed, then
                // deleted. A crash between leaves a folder the next walk deletes.
                if (childName.StartsWith(ConvertingPrefix, StringComparison.Ordinal))
                {
                    JsonColdStoreSafeFiles.DeleteFolder(_options.RootDirectory, child, recursive: true);
                }
                else if (childName.StartsWith(LegacyIndexPrefix, StringComparison.Ordinal))
                {
                    var hidden = Path.Combine(directory, ConvertingPrefix + Guid.NewGuid().ToString("N"));
                    JsonColdStoreSafeFiles.Move(_options.RootDirectory, child, hidden, overwrite: false);
                    JsonColdStoreSafeFiles.DeleteFolder(_options.RootDirectory, hidden, recursive: true);
                }
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(file);
                if (fileName.StartsWith(LegacyIndexPrefix, StringComparison.Ordinal))
                {
                    // Its keys are values from the records, and nothing reads it: the records answer.
                    JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, file);
                    continue;
                }

                if (fileName.StartsWith('_') && !string.Equals(fileName, "_rows.json", StringComparison.Ordinal))
                    continue;

                var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, file, cancellationToken)
                    .ConfigureAwait(false);
                var encrypted = JsonColdStoreLegacyRecordStore.IsEncrypted(bytes);
                var names = JsonColdStoreRecordNames.ForOldLayout(_options, name);
                var stem = Path.GetFileNameWithoutExtension(file);
                // The one document of a shared type has no key in its name.
                var target = names.Sealed && !fileName.StartsWith('_')
                    ? names.OldLayoutName(names.OldLayoutId(stem))
                    : stem;
                if (encrypted && string.Equals(target, stem, StringComparison.Ordinal))
                    continue;

                // The new name and the removal of the old one in one step: a kill leaves one of them as the record.
                var written = encrypted ? bytes : _legacy.Encrypt(bytes);
                _batch.Stage([name, target + ".json"], written);
                // A long name doesn't give its id back: the folder lists it in the same step, so a conversion
                // that is run again can still name it.
                if (JsonColdStoreSealedNames.IsLong(target) && !string.Equals(target, stem, StringComparison.Ordinal))
                {
                    var listPath = JsonColdStoreOldLayout.Segments(name);
                    var list = new SortedDictionary<string, string>(
                        JsonColdStoreOldLayout.ReadUnchecked(_options, name),
                        StringComparer.Ordinal)
                    {
                        [names.OldLayoutId(stem)] = JsonColdStoreHashStore.ComputeHash(written),
                    };
                    _batch.Stage(listPath, JsonColdStoreHeads.EncodeList(_options, listPath, list));
                }

                if (!string.Equals(target, stem, StringComparison.Ordinal))
                    _batch.Delete([name, fileName]);

                await FlushAsync(cancellationToken).ConfigureAwait(false);
                files++;
            }
        }

        return files;
    }

    // ----- snapshots ----------------------------------------------------------------------------

    /// <summary>
    /// Each snapshot is a store: opening a writer session on it with the same options converts it. A snapshot that
    /// cannot be opened (a copy killed halfway can leave a cut-off _store.json) does not stop the others; the
    /// error comes last, after the store itself and every other snapshot are encrypted, and names the folders.
    /// </summary>
    private async Task<int> ConvertSnapshotsAsync(CancellationToken cancellationToken)
    {
        var snapshotsDirectory = Path.Combine(_root, "_snapshots");
        if (!JsonColdStoreFileSystem.PathExists(snapshotsDirectory) || IsLink(snapshotsDirectory))
            return 0;

        var files = 0;
        var failures = new List<string>();

        // A snapshot is a store of its own and may not be encrypted yet, so it is opened without
        // RequireEncryptedStore, which would refuse it.
        var snapshotOptions = _options with
        {
            Encryption = _options.Encryption is null
                ? null
                : _options.Encryption with { RequireEncryptedStore = false },
            MinimumFileFormat = 1,
            TakesFilesAsTheyAre = false,
            OuterDirectory = _options.RootDirectory,
        };
        foreach (var snapshot in Directory.EnumerateDirectories(snapshotsDirectory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(snapshot).StartsWith(JsonColdStoreSnapshotStore.IncompletePrefix, StringComparison.Ordinal))
            {
                // Under the writer lock a leftover belongs to nobody, and it may hold the plain text.
                JsonColdStoreSnapshotStore.DeleteSnapshotDirectoryIfSafe(_options.RootDirectory, snapshot);
                if (JsonColdStoreFileSystem.DirectoryExists(snapshot))
                    failures.Add($"'{snapshot}' (an incomplete snapshot that could not be deleted)");

                continue;
            }

            if (IsLink(snapshot))
                continue;

            try
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                    snapshotOptions with { DatabaseDirectory = snapshot },
                    acquireWriterLock: true,
                    cancellationToken,
                    _settings,
                    _legacyFolders).ConfigureAwait(false);
                files += session.EncryptionConversion?.Files ?? 0;
                foreach (var name in session.EncryptionConversion?.NotEncrypted ?? [])
                    _notEncrypted.Add($"_snapshots/{Path.GetFileName(snapshot)}/{name}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException or InvalidOperationException or CryptographicException)
            {
                failures.Add($"'{snapshot}' ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "The store is encrypted, but these snapshot folders could not be: "
                + string.Join("; ", failures)
                + ". Repair or delete that folder; the conversion finishes on the next write.");
        }

        return files;
    }

    // ----- helpers ------------------------------------------------------------------------------

    /// <summary>
    /// The bytes as a bound envelope, encrypted with a key configured, or null when they already are one. Plain bytes are taken as they
    /// are, without parsing, so a hand-broken record is kept and reports its error on read. An envelope without
    /// encryption (compression or a checksum only) is decoded and encoded again; one that cannot be decoded is
    /// kept whole inside the new envelope. Null also for an encrypted one that the key can't decrypt, which stays
    /// as it is.
    /// </summary>
    private byte[]? Protect(byte[] bytes, JsonColdStoreFilePath from, JsonColdStoreFilePath to)
    {
        // A file is bound to its path, so one that gets another name is written anew.
        if (from == to
            && JsonColdStorePayloadCodec.IsBoundEnvelope(bytes)
            && (_options.Encryption is null || JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
            && (_options.Integrity.Key is null || JsonColdStorePayloadCodec.HasKeyedChecksum(bytes)))
        {
            return null;
        }

        if (!JsonColdStorePayloadCodec.IsEnvelope(bytes))
            return JsonColdStorePayloadCodec.Encode(bytes, _options, to);

        var decodeOptions = _options with
        {
            Encryption = _options.Encryption is null
                ? null
                : _options.Encryption with { RequireEncryptedStore = false },
            Integrity = _options.Integrity with { VerifyOnRead = JsonColdStorePayloadCodec.HasChecksum(bytes) },
        };
        byte[] plaintext;
        try
        {
            plaintext = JsonColdStorePayloadCodec.Decode(bytes, decodeOptions, from);
        }
        catch (InvalidDataException)
        {
            return JsonColdStorePayloadCodec.Encode(bytes, _options, to);
        }
        catch (CryptographicException)
        {
            if (JsonColdStorePayloadCodec.IsOfAnotherKeyId(bytes, _options, from))
                throw AnotherKeyId(from, "The conversion stopped there and goes on with the next save.");

            _keptUndecryptable.Add(RelativePath(JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                from.Value.Split('/'))));
            return null;
        }

        return JsonColdStorePayloadCodec.Encode(plaintext, _options, to);
    }

    private string RelativePath(string path) =>
        Path.GetRelativePath(_options.DatabaseDirectory, path).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>
    /// Whether the path is a link, which the conversion never follows. An error looking at it is an error,
    /// not a "yes". A link that leads to files is named with the folders that were not encrypted.
    /// </summary>
    private bool IsLink(string path)
    {
        var found = JsonColdStoreFileSystem.TryGetAttributes(path);
        if (found is null)
            return false;

        var attributes = found.Value;

        if ((attributes & FileAttributes.ReparsePoint) == 0)
            return false;

        bool holdsFiles;
        try
        {
            holdsFiles = !JsonColdStoreFileSystem.DirectoryExists(path)
                || Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            holdsFiles = true;
        }

        if (holdsFiles)
            _notEncrypted.Add(Path.GetRelativePath(_root, path).Replace('\\', '/'));

        return true;
    }

    // The files a conversion would take in that are not encrypted, in the store and in its snapshots.
    private static List<string> ListPlainFiles(JsonColdStoreOptions options, IReadOnlyCollection<string>? legacyFolders)
    {
        var plain = new List<string>();
        var root = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory);
        List<string> stores = [root];
        var snapshots = Path.Combine(root, "_snapshots");
        // The conversion doesn't go through a link either.
        if (JsonColdStoreFileSystem.DirectoryExists(snapshots) && !JsonColdStoreFileSystem.IsReparsePoint(snapshots))
        {
            stores.AddRange(Directory.EnumerateDirectories(snapshots).Where(snapshot =>
                !Path.GetFileName(snapshot).StartsWith(JsonColdStoreSnapshotStore.IncompletePrefix, StringComparison.Ordinal)
                && !JsonColdStoreFileSystem.IsReparsePoint(snapshot)));
        }

        foreach (var store in stores)
        {
            var files = new List<string> { Path.Combine(store, "_model.json") };
            var entities = Path.Combine(store, "entities");
            if (JsonColdStoreFileSystem.DirectoryExists(entities))
            {
                files.AddRange(JsonColdStoreDirectoryWalker.EnumerateFiles(entities)
                    .Where(file => JsonColdStoreRecordFiles.IsRecordFileName(file)
                        || file.EndsWith(".json", StringComparison.Ordinal)));
            }

            plain.AddRange(files
                .Where(file => JsonColdStoreFileSystem.FileExists(file)
                    && !IsEncrypted(JsonColdStoreSafeFiles.ReadAllBytes(options.RootDirectory, file))));
            foreach (var folder in legacyFolders ?? [])
            {
                var legacy = Path.Combine(store, folder);
                if (!JsonColdStoreFileSystem.DirectoryExists(legacy) || JsonColdStoreFileSystem.IsReparsePoint(legacy))
                    continue;

                plain.AddRange(Directory.EnumerateFiles(legacy, "*.json")
                    .Where(file => !Path.GetFileName(file).StartsWith('_')
                        && !JsonColdStoreLegacyRecordStore.IsEncrypted(JsonColdStoreSafeFiles.ReadAllBytes(options.RootDirectory, file))));
            }
        }

        return [.. plain
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)];
    }

    private static bool IsEncrypted(byte[] bytes) => JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes);

    private static IEnumerable<string> EnumerateSafeDirectories(string directory)
    {
        JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(directory);
        foreach (var child in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(child);
            yield return child;
        }
    }

    private void Step(string name) => _settings.AfterStep?.Invoke(name);
}
