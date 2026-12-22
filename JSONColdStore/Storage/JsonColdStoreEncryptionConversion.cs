using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>A hook that tests use to stop the conversion at a chosen point.</summary>
internal sealed record JsonColdStoreEncryptionConversionSettings
{
    /// <summary>Called after the switch, after every file and after every step; an exception stops the conversion there.</summary>
    internal Action<string>? AfterStep { get; init; }
}

internal sealed record JsonColdStoreEncryptionOutcome(
    JsonColdStoreStoreMetadata Metadata,
    JsonColdStoreRecordStore Records);

/// <summary>
/// Encrypts a store that was written without a key, once a key is configured. The store is switched
/// first (<c>_store.json</c> says encrypted and pending), so every later write is already encrypted
/// and a process without the key is refused; then every plain file is rewritten, and pending is cleared.
/// Every step can be repeated: a file that is already encrypted is skipped, so a crash leaves
/// pending set and the next writer continues where the walk finds plain files. Each file is replaced
/// by one rename and its content stays the same, so a store that is half done is still a valid store.
/// </summary>
internal sealed class JsonColdStoreEncryptionConversion
{
    private const string RecordsDirectoryName = "records";
    private const string ConvertingPrefix = "_converting-";
    private const string LegacyIndexPrefix = "_index_";

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreEncryptionConversionSettings _settings;
    private readonly JsonColdStoreEventLog _eventLog;
    private readonly JsonColdStoreLegacyRecordStore _legacy;
    private readonly string _root;
    private readonly HashSet<string> _legacyFolders;
    private readonly List<string> _undecryptable = [];

    private JsonColdStoreEncryptionConversion(
        JsonColdStoreOptions options,
        JsonColdStoreEncryptionConversionSettings settings,
        IReadOnlyCollection<string>? legacyFolders)
    {
        _legacyFolders = new HashSet<string>(legacyFolders ?? [], StringComparer.Ordinal);
        _options = options;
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

        var metadata = await new JsonColdStoreCatalog(options)
            .LoadIfExistsOrCreateTransientAsync(cancellationToken)
            .ConfigureAwait(false);
        // A bound store file has compared the key already, unless the integrity key is being added. Without a store
        // file the other files are compared, so a wrong key doesn't write a new one.
        var storeFile = Path.Combine(options.DatabaseDirectory, JsonColdStoreCatalog.StoreFileName);
        if (JsonColdStoreCatalog.StoreFileExists(storeFile)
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
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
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

            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(options, path, cancellationToken).ConfigureAwait(false);
            var place = JsonColdStoreFilePath.In(options.DatabaseDirectory, path);
            if (JsonColdStorePayloadCodec.MatchesKeyedIntegrity(bytes, options.Integrity.Key, place) is not { } matches)
                continue;

            if (matches)
                return;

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
            if (File.Exists(path))
                yield return path;
        }

        var entities = Path.Combine(root, "entities");
        if (!Directory.Exists(entities))
            yield break;

        foreach (var entity in Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal))
        {
            var records = Path.Combine(entity, RecordsDirectoryName);
            if (!Directory.Exists(records))
                continue;

            foreach (var file in Directory.EnumerateFiles(records).Where(IsRecordFileName).Order(StringComparer.Ordinal))
                yield return file;
        }
    }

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
        CancellationToken cancellationToken)
    {
        settings ??= new JsonColdStoreEncryptionConversionSettings();
        // A key, for encryption or integrity, also means files bound to the store and their places.
        if (options.Encryption is null && options.Integrity.Key is null)
            return new JsonColdStoreEncryptionOutcome(metadata, records);

        var encrypt = options.Encryption is not null && !metadata.Policy.EncryptionEnabled;
        var addKey = options.Integrity.Key is not null && !metadata.KeyedChecksums;
        var rewrite = encrypt || addKey || metadata.FileFormat < JsonColdStoreFileBinding.CheckedFormat;

        // In a store that was already encrypted, a plain file is one reads refuse when encryption is required.
        var plain = !encrypt && !metadata.EncryptionPending && options.Encryption is not null
            && (rewrite || metadata.FileFormatPending)
                ? ListPlainFiles(options.DatabaseDirectory, legacyFolders)
                : [];
        if (plain.Count > 0 && options.Encryption?.RequireEncryptedStore == true)
        {
            throw new InvalidOperationException(
                "The store requires encrypted payloads, and these files are not encrypted: "
                + string.Join(", ", plain)
                + ". Nothing was changed. Move them out of the store, or convert it once without RequireEncryptedStore.");
        }

        if (rewrite)
        {
            metadata = metadata with
            {
                Policy = metadata.Policy with { EncryptionEnabled = metadata.Policy.EncryptionEnabled || encrypt },
                EncryptionPending = metadata.EncryptionPending || encrypt,
                FileFormat = JsonColdStoreFileBinding.CheckedFormat,
                FileFormatPending = true,
                KeyedChecksums = metadata.KeyedChecksums || addKey,
            };
            options.Files?.Take(metadata);
            await catalog.WriteMetadataAsync(metadata, cancellationToken).ConfigureAwait(false);
            records = new JsonColdStoreRecordStore(
                options,
                protectManifests: metadata.Policy.EncryptionEnabled,
                allowStorageMutations: true,
                protectRecordPayloads: metadata.Policy.EncryptionEnabled);
            settings.AfterStep?.Invoke("switched");
        }

        if (plain.Count > 0)
        {
            await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
                "store.converted-plain-files",
                detail: string.Join(", ", plain),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var encrypting = metadata.EncryptionPending;
        if (!encrypting && !metadata.FileFormatPending)
            return new JsonColdStoreEncryptionOutcome(metadata, records);

        var conversion = new JsonColdStoreEncryptionConversion(options, settings, legacyFolders);
        var files = await conversion.ConvertAsync(cancellationToken).ConfigureAwait(false);
        // What the files hold is written down before others are refused.
        await JsonColdStoreHeads.RebuildAsync(options, metadata.Policy.EncryptionEnabled, cancellationToken)
            .ConfigureAwait(false);
        settings.AfterStep?.Invoke("heads");
        if (conversion._undecryptable.Count > 0)
        {
            // Written also with the event log off: nothing else tells that files were left as they were.
            await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
                "store.kept-undecryptable-files",
                detail: string.Join(", ", conversion._undecryptable.Order(StringComparer.Ordinal)),
                cancellationToken: cancellationToken,
                evenIfDisabled: true).ConfigureAwait(false);
        }

        metadata = metadata with
        {
            EncryptionPending = false,
            FileFormatPending = false,
            EncryptedExistingStoreAt = encrypting ? DateTimeOffset.UtcNow : metadata.EncryptedExistingStoreAt,
            EncryptedExistingFiles = metadata.EncryptedExistingFiles + (encrypting ? files : 0),
        };
        await catalog.WriteMetadataAsync(metadata, cancellationToken).ConfigureAwait(false);
        options.Files?.Take(metadata);
        settings.AfterStep?.Invoke("pending-cleared");
        if (encrypting)
        {
            await new JsonColdStoreEventLog(options, protectEvents: true).AppendAsync(
                "store.encrypted-existing",
                detail: files.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new JsonColdStoreEncryptionOutcome(metadata, records);
    }

    private async Task<int> ConvertAsync(CancellationToken cancellationToken)
    {
        var files = 0;
        var entitiesDirectory = Path.Combine(_root, "entities");
        if (Exists(entitiesDirectory))
        {
            foreach (var entityDirectory in EnumerateSafeDirectories(entitiesDirectory))
                files += await ConvertEntityAsync(entityDirectory, cancellationToken).ConfigureAwait(false);
        }

        Step("entities");
        files += await ConvertFileAsync(Path.Combine(_root, "_model.json"), cancellationToken).ConfigureAwait(false);
        Step("model");

        // What no read takes as a record is only wrapped for encryption; adding the binding leaves it as it is.
        if (_options.Encryption is null)
        {
            await ConvertSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            return files;
        }

        files += await ReplaceFilesAsync(
            Path.Combine(_root, "_transactions", "failed"),
            "*",
            recursive: true,
            WrapWhole,
            cancellationToken).ConfigureAwait(false);
        Step("failed");

        // Recovery ran before this, so what is left here belongs to no pending save.
        files += await ReplaceFilesAsync(
            Path.Combine(_root, "_transactions", "staged"),
            "*",
            recursive: false,
            WrapWhole,
            cancellationToken).ConfigureAwait(false);
        Step("staged");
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
        await ConvertSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        Step("snapshots");
        return files;
    }

    // ----- entities/<E>/: records, indexes ------------------------------------------------------

    private async Task<int> ConvertEntityAsync(string entityDirectory, CancellationToken cancellationToken)
    {
        var files = 0;
        var recordsDirectory = Path.Combine(entityDirectory, RecordsDirectoryName);
        if (Exists(recordsDirectory))
        {
            JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(recordsDirectory);
            foreach (var path in Directory.EnumerateFiles(recordsDirectory).Where(IsRecordFileName).Order(StringComparer.Ordinal).ToArray())
                files += await ConvertFileAsync(path, cancellationToken).ConfigureAwait(false);
        }

        var indexesDirectory = Path.Combine(entityDirectory, "indexes");
        if (Exists(indexesDirectory))
        {
            JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(indexesDirectory);
            foreach (var path in Directory.EnumerateFiles(indexesDirectory, "*.json").Order(StringComparer.Ordinal).ToArray())
                files += await ConvertFileAsync(path, cancellationToken).ConfigureAwait(false);
        }

        Step("entity");
        return files;
    }

    private static bool IsRecordFileName(string path) => path.EndsWith(".jcs", StringComparison.Ordinal);

    /// <summary>Encrypts a record, an index or the model under its own name when it is not encrypted yet.</summary>
    private async Task<int> ConvertFileAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Exists(path))
            return 0;

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
            .ConfigureAwait(false);
        var encoded = Protect(bytes, JsonColdStoreFilePath.In(_options.DatabaseDirectory, path));
        if (encoded is null)
            return 0;

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar),
            encoded,
            cancellationToken).ConfigureAwait(false);
        Step("file");
        return 1;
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
        if (!Exists(directory))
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
                File.GetLastWriteTimeUtc(path)).ConfigureAwait(false);
            files++;
            Step("file");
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
        var files = 0;
        foreach (var directory in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal).ToArray())
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('_') || name.StartsWith('.') || string.Equals(name, "entities", StringComparison.Ordinal))
                continue;

            if (IsLink(directory))
                continue;

            // Only the folders the old-layout reader reads for this model are ours; any other folder
            // (a project's Properties or obj folder, a type that left the model) is not touched.
            if (!_legacyFolders.Contains(name))
                continue;

            foreach (var child in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var childName = Path.GetFileName(child);
                if (IsLink(child))
                    continue;

                // The reader treats a key-scoped index folder as the whole index, so it goes in one step:
                // renamed out of the reader's sight, then deleted. A crash between leaves a folder the next walk deletes.
                if (childName.StartsWith(ConvertingPrefix, StringComparison.Ordinal))
                {
                    Directory.Delete(child, recursive: true);
                }
                else if (childName.StartsWith(LegacyIndexPrefix, StringComparison.Ordinal))
                {
                    var hidden = Path.Combine(directory, ConvertingPrefix + Guid.NewGuid().ToString("N"));
                    Directory.Move(child, hidden);
                    Directory.Delete(hidden, recursive: true);
                }
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(file);
                if (fileName.StartsWith(LegacyIndexPrefix, StringComparison.Ordinal))
                {
                    // Its keys are values from the records. Without it the reader falls back to the records.
                    JsonColdStoreFileGuard.ThrowIfReparsePoint(file, "The legacy index shard cannot be a reparse point.");
                    File.Delete(file);
                    continue;
                }

                if (fileName.StartsWith('_') && !string.Equals(fileName, "_rows.json", StringComparison.Ordinal))
                    continue;

                var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, file, cancellationToken)
                    .ConfigureAwait(false);
                if (JsonColdStoreLegacyRecordStore.IsEncrypted(bytes))
                    continue;

                await JsonColdStoreAtomicFileWriter.WriteAsync(
                    _options,
                    Path.GetRelativePath(_root, file).Split(Path.DirectorySeparatorChar),
                    _legacy.Encrypt(bytes),
                    cancellationToken).ConfigureAwait(false);
                files++;
                Step("file");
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
    private async Task ConvertSnapshotsAsync(CancellationToken cancellationToken)
    {
        var snapshotsDirectory = Path.Combine(_root, "_snapshots");
        if (!Exists(snapshotsDirectory))
            return;

        var failures = new List<string>();

        // A snapshot is a store of its own and may not be encrypted yet, so it is opened without
        // RequireEncryptedStore, which would refuse it.
        var snapshotOptions = _options with
        {
            Encryption = _options.Encryption is null
                ? null
                : _options.Encryption with { RequireEncryptedStore = false },
            MinimumFileFormat = 1,
        };
        foreach (var snapshot in Directory.EnumerateDirectories(snapshotsDirectory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsLink(snapshot))
                continue;

            try
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                    snapshotOptions with { DatabaseDirectory = snapshot },
                    acquireWriterLock: true,
                    cancellationToken,
                    _legacyFolders,
                    _settings).ConfigureAwait(false);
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
                (_options.Encryption is null
                    ? "The store is converted, but these snapshot folders could not be: "
                    : "The store is encrypted, but these snapshot folders could not be: ")
                + string.Join("; ", failures)
                + ". Repair or delete that folder; the conversion finishes on the next write.");
        }
    }

    // ----- helpers ------------------------------------------------------------------------------

    /// <summary>
    /// The bytes as a bound envelope for their place, encrypted with a key configured, or null when they already are
    /// one. Plain bytes are taken as they are, without parsing, so a hand-broken record is kept and reports its error
    /// on read. Another envelope is decoded and encoded again; one that cannot be decoded is kept whole inside the
    /// new envelope.
    /// </summary>
    private byte[]? Protect(byte[] bytes, JsonColdStoreFilePath place)
    {
        if (JsonColdStorePayloadCodec.IsBoundEnvelope(bytes)
            && (_options.Encryption is null || JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
            && (_options.Integrity.Key is null || JsonColdStorePayloadCodec.HasKeyedChecksum(bytes)))
        {
            return null;
        }

        if (!JsonColdStorePayloadCodec.IsEnvelope(bytes))
            return JsonColdStorePayloadCodec.Encode(bytes, _options, place);

        var decodeOptions = _options with
        {
            Encryption = _options.Encryption is null
                ? null
                : _options.Encryption with { RequireEncryptedStore = false },
            Integrity = _options.Integrity with { VerifyOnRead = JsonColdStorePayloadCodec.HasChecksum(bytes) },
        };
        try
        {
            return JsonColdStorePayloadCodec.Encode(
                JsonColdStorePayloadCodec.Decode(bytes, decodeOptions, place),
                _options,
                place);
        }
        catch (InvalidDataException)
        {
            return JsonColdStorePayloadCodec.Encode(bytes, _options, place);
        }
        catch (CryptographicException)
        {
            // Damaged without a checksum, or another key id: it stays as it is, and every other file is converted.
            _undecryptable.Add(place.Value);
            return null;
        }
    }

    // The files a conversion would take in that are not encrypted, in the store and in its snapshots.
    private static List<string> ListPlainFiles(string directory, IReadOnlyCollection<string>? legacyFolders)
    {
        var plain = new List<string>();
        var root = JsonColdStorePathValidator.GetSafeChildPath(directory);
        List<string> stores = [root];
        var snapshots = Path.Combine(root, "_snapshots");
        if (Exists(snapshots))
            stores.AddRange(Directory.EnumerateDirectories(snapshots).Where(snapshot => !IsLink(snapshot)));

        foreach (var store in stores)
        {
            var files = new List<string> { Path.Combine(store, "_model.json") };
            var entities = Path.Combine(store, "entities");
            if (Exists(entities))
            {
                files.AddRange(JsonColdStoreDirectoryWalker.EnumerateFiles(entities)
                    .Where(file => IsRecordFileName(file) || file.EndsWith(".json", StringComparison.Ordinal)));
            }

            plain.AddRange(files.Where(file => Exists(file)
                && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(file))));
            foreach (var folder in legacyFolders ?? [])
            {
                var legacy = Path.Combine(store, folder);
                if (!Exists(legacy) || IsLink(legacy))
                    continue;

                plain.AddRange(Directory.EnumerateFiles(legacy, "*.json")
                    .Where(file => !Path.GetFileName(file).StartsWith('_')
                        && !JsonColdStoreLegacyRecordStore.IsEncrypted(File.ReadAllBytes(file))));
            }
        }

        return [.. plain
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Whether a file or folder exists. Unlike File.Exists and Directory.Exists, a path that cannot be looked
    /// at (no permission) is an error naming it, never "not there": a conversion that skipped it would end
    /// with pending cleared and plain text left behind.
    /// </summary>
    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Whether the path is a link, which the conversion never follows. An error looking at it is an error.</summary>
    private static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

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
