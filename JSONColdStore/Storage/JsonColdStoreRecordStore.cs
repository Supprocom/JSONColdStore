using System.Runtime.CompilerServices;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreRecordStore
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreOptions _writeOptions;
    private readonly bool _protectManifests;
    private readonly bool _allowStorageMutations;
    private readonly JsonColdStoreEventLog _eventLog;

    // The entity folders that were found to have no link above their record files.
    private readonly HashSet<string> _foldersWithoutLink = new(StringComparer.Ordinal);

    internal JsonColdStoreRecordStore(
        JsonColdStoreOptions options,
        bool protectManifests = false,
        bool allowStorageMutations = true,
        bool protectRecordPayloads = true)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writeOptions = protectRecordPayloads
            ? _options
            : _options with { Encryption = null };
        _protectManifests = protectManifests;
        _allowStorageMutations = allowStorageMutations;
        _eventLog = new JsonColdStoreEventLog(options, protectManifests);
        Journal = new JsonColdStoreJournal(options, protectManifests);
    }

    /// <summary>Applies the saves of a store that keeps hashes and heads as one unit each.</summary>
    internal JsonColdStoreJournal Journal { get; }

    /// <summary>The save being staged: reads of this session see what it holds.</summary>
    internal JsonColdStoreJournalBatch? Overlay { get; set; }

    private bool Checked => JsonColdStoreHeads.Applies(_options);

    private readonly Dictionary<string, Dictionary<string, string>> _savedHashes = new(StringComparer.Ordinal);

    /// <summary>Puts a record into a save and returns the hash of its file.</summary>
    internal string StageRecordWrite(
        JsonColdStoreJournalBatch batch,
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json)
    {
        RequireStorageMutations();
        ThrowIfRecordNameTooLong(entityName, recordId);
        var names = Names(entityName);
        var recordPath = RecordPath(names, names.Name(recordId));
        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, recordPath);
        var payload = JsonColdStorePayloadCodec.Encode(
            utf8Json.Span,
            _writeOptions,
            JsonColdStoreFilePath.Of(recordPath));
        batch.Stage(recordPath, payload);
        StageOtherNameDeletes(batch, names, recordId);
        return JsonColdStoreHashStore.ComputeHash(payload);
    }

    internal void StageRecordDelete(JsonColdStoreJournalBatch batch, string entityName, string recordId)
    {
        RequireStorageMutations();
        ThrowIfRecordNameTooLong(entityName, recordId);
        var names = Names(entityName);
        var recordPath = RecordPath(names, names.Name(recordId));
        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, recordPath);
        batch.Delete(recordPath);
        StageOtherNameDeletes(batch, names, recordId);
    }

    /// <summary>Puts into a save the removal of the files the record has under its other names.</summary>
    internal void StageOtherNameDeletes(JsonColdStoreJournalBatch batch, JsonColdStoreRecordNames names, string recordId)
    {
        foreach (var segments in OtherNames(names, recordId))
        {
            if (File.Exists(FullPath(segments)))
                batch.Delete(segments);
        }
    }

    private void DeleteOtherNames(JsonColdStoreRecordNames names, string recordId)
    {
        foreach (var segments in OtherNames(names, recordId))
            DeleteFileIfExists(FullPath(segments));
    }

    private static IEnumerable<string[]> OtherNames(JsonColdStoreRecordNames names, string recordId) =>
        names.AllNames(recordId).Skip(1).Select(name => RecordPath(names, name));

    private JsonColdStoreRecordNames Names(string entityName) =>
        JsonColdStoreRecordNames.ForEntity(_options, entityName);

    private static string[] RecordPath(JsonColdStoreRecordNames names, string fileName) =>
        ["entities", names.Folder, "records", fileName + ".jcs"];

    private string FullPath(string[] segments) =>
        JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. segments]);

    // Where the record is: under the first of the names a lookup tries that has it, else under the name a write gives.
    private string[] ResolveRecordPath(string entityName, string recordId)
    {
        var names = Names(entityName);
        string[]? first = null;
        foreach (var name in names.LookupNames(recordId))
        {
            var segments = RecordPath(names, name);
            first ??= segments;
            if (Overlay is not null && Overlay.TryGet(segments, out var staged))
            {
                if (staged is not null)
                    return segments;
            }
            else if (File.Exists(FullPath(segments)))
            {
                return segments;
            }
        }

        return first!;
    }

    private string[] WrittenRecordPath(string entityName, string recordId)
    {
        var names = Names(entityName);
        return RecordPath(names, names.Name(recordId));
    }

    private async Task CommitSingleAsync(
        JsonColdStoreJournalBatch batch,
        string eventType,
        string entityName,
        string recordId,
        CancellationToken cancellationToken)
    {
        await Journal.CommitAsync(batch, cancellationToken);
        Journal.ThrowIfUnfinished();
        await _eventLog.AppendAsync(eventType, entityName, recordId, cancellationToken: cancellationToken);
    }

    private Dictionary<string, string> SavedHashes(string entitySegment, bool reload)
    {
        if (!reload && _savedHashes.TryGetValue(entitySegment, out var hashes))
            return hashes;

        return _savedHashes[entitySegment] = JsonColdStoreHeads.RecordHashes(_options, entitySegment, reload);
    }

    private static bool IsAsSaved(Dictionary<string, string> saved, string recordId, byte[] bytes) =>
        saved.TryGetValue(recordId, out var expected)
        && string.Equals(JsonColdStoreHeads.Hash(bytes), expected, StringComparison.OrdinalIgnoreCase);

    // The bytes of a record file read from disk, when they are what the last save of the record wrote.
    private void ThrowIfNotAsSaved(string recordPath, string recordId, byte[] bytes)
    {
        if (!Checked)
            return;

        var segment = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(recordPath))!);
        // Read again before refusing: the record may have been saved since the hashes were read.
        if (!IsAsSaved(SavedHashes(segment, reload: false), recordId, bytes)
            && !IsAsSaved(SavedHashes(segment, reload: true), recordId, bytes))
        {
            throw JsonColdStoreHeads.Changed(_options, recordPath);
        }
    }

    private void ThrowIfListedRecordIsMissing(string entityName, string recordId)
    {
        var segment = JsonColdStoreNameEncoder.EncodePathSegment(entityName);
        if (SavedHashes(segment, reload: false).ContainsKey(recordId)
            && SavedHashes(segment, reload: true).ContainsKey(recordId))
        {
            throw JsonColdStoreHeads.Changed(_options, FullPath(WrittenRecordPath(entityName, recordId)));
        }
    }

    // What hashes.json lists has to be there.
    private void ThrowIfAListedRecordIsMissing(string entitySegment)
    {
        if (!Checked)
            return;

        var names = JsonColdStoreRecordNames.For(_options, entitySegment);
        bool Missing(string recordId) =>
            // A file left under an old name is there; reading it says what is wrong with it.
            names.AllNames(recordId).All(name => !File.Exists(FullPath(RecordPath(names, name))));

        var missing = SavedHashes(entitySegment, reload: false).Keys.FirstOrDefault(Missing);
        if (missing is not null)
            missing = SavedHashes(entitySegment, reload: true).Keys.FirstOrDefault(Missing);
        if (missing is not null)
        {
            throw JsonColdStoreHeads.Changed(_options, FullPath(RecordPath(names, names.Name(missing))));
        }
    }

    internal async Task WriteRecordAsync(
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? restOfSave = null)
    {
        RequireStorageMutations();
        ThrowIfRecordNameTooLong(entityName, recordId);

        if (Checked)
        {
            var batch = new JsonColdStoreJournalBatch();
            var hash = StageRecordWrite(batch, entityName, recordId, utf8Json);
            await new JsonColdStoreHashStore(_options, _protectManifests, batch)
                .SetAsync(entityName, recordId, hash, cancellationToken);
            await CommitSingleAsync(batch, "record.write", entityName, recordId, cancellationToken);
            if (restOfSave is not null)
                await restOfSave(cancellationToken);
            return;
        }

        // Before anything is written: a pending save that can't be applied would stop every later opening.
        var names = Names(entityName);
        var recordPath = RecordPath(names, names.Name(recordId));
        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, recordPath);
        var payload = JsonColdStorePayloadCodec.Encode(
            utf8Json.Span,
            _writeOptions,
            JsonColdStoreFilePath.Of(recordPath));
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(recordPath, payload.Length);
        var manifestPath = GetPendingManifestPathSegments(manifest.ManifestId);
        var manifestBytes = EncodeManifest(manifest);

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            manifest.StagedPathSegments!,
            payload,
            cancellationToken);

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            manifestPath,
            manifestBytes,
            cancellationToken);

        PublishStagedWrite(manifest);
        DeleteOtherNames(names, recordId);
        // The pending file goes last: a save that stops before is finished by the next writer.
        if (restOfSave is not null)
            await restOfSave(cancellationToken);
        DeleteIfExists(manifestPath);
        await _eventLog.AppendAsync(
            "record.write",
            entityName,
            recordId,
            manifest.ManifestId,
            cancellationToken: cancellationToken);
    }

    internal async Task DeleteRecordAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? restOfSave = null)
    {
        RequireStorageMutations();
        ThrowIfRecordNameTooLong(entityName, recordId);

        if (Checked)
        {
            var batch = new JsonColdStoreJournalBatch();
            StageRecordDelete(batch, entityName, recordId);
            await new JsonColdStoreHashStore(_options, _protectManifests, batch)
                .RemoveAsync(entityName, recordId, cancellationToken);
            await CommitSingleAsync(batch, "record.delete", entityName, recordId, cancellationToken);
            if (restOfSave is not null)
                await restOfSave(cancellationToken);
            return;
        }

        var names = Names(entityName);
        var recordPath = RecordPath(names, names.Name(recordId));
        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, recordPath);
        var manifest = JsonColdStoreWriteManifest.CreateDelete(recordPath);
        var manifestPath = GetPendingManifestPathSegments(manifest.ManifestId);
        var manifestBytes = EncodeManifest(manifest);

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            manifestPath,
            manifestBytes,
            cancellationToken);

        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);

        DeleteFileIfExists(targetPath);
        DeleteOtherNames(names, recordId);

        if (restOfSave is not null)
            await restOfSave(cancellationToken);
        DeleteIfExists(manifestPath);
        await _eventLog.AppendAsync(
            "record.delete",
            entityName,
            recordId,
            manifest.ManifestId,
            cancellationToken: cancellationToken);
    }

    internal async Task<byte[]> ReadRecordAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        var recordPath = ResolveRecordPath(entityName, recordId);
        var activeRecordPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        byte[]? payload = null;
        if (Overlay is not null && Overlay.TryGet(recordPath, out payload))
        {
            if (payload is null)
                throw new FileNotFoundException("The record is deleted by this save.", activeRecordPath);
        }
        else
        {
            ThrowIfLinkAbove(recordPath);
            payload = await JsonColdStoreAtomicFileWriter.ReadAsync(
                _options,
                recordPath,
                cancellationToken);
            ThrowIfNotAsSaved(activeRecordPath, recordId, payload);
        }

        return DecodeRecord(activeRecordPath, payload, _options);
    }

    // A damaged file goes to quarantine when a writer meets it. One that only a key doesn't fit stays where it is:
    // the setting may be wrong and the file right. With hashes a read never moves a file: it would no longer be
    // what was saved.
    private byte[] DecodeRecord(string recordPath, byte[] payload, JsonColdStoreOptions options)
    {
        var place = PlaceOf(recordPath);
        try
        {
            return JsonColdStorePayloadCodec.Decode(payload, options, place);
        }
        catch (InvalidDataException exception)
        {
            if (!Checked
                && !JsonColdStorePayloadCodec.IsNotConverted(exception)
                && !JsonColdStorePayloadCodec.IsKeyedMismatch(exception))
            {
                QuarantineRecordPath(recordPath);
            }

            throw new InvalidDataException($"Record file '{place.Value}': {exception.Message}", exception);
        }
        catch (AuthenticationTagMismatchException exception)
        {
            throw new AuthenticationTagMismatchException(
                $"Record file '{place.Value}' can't be decrypted with the store's key: it is damaged, or was written "
                + "with another key or for another place.",
                exception);
        }
        catch (CryptographicException exception)
        {
            throw new CryptographicException($"Record file '{place.Value}': {exception.Message}", exception);
        }
    }

    internal bool RecordExists(string entityName, string recordId)
    {
        var recordPath = ResolveRecordPath(entityName, recordId);
        if (Overlay is not null && Overlay.TryGet(recordPath, out var staged))
            return staged is not null;

        var path = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);

        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            path,
            "The JSONColdStore current record cannot be a reparse point.");

        if (!File.Exists(path))
        {
            if (Checked)
                ThrowIfListedRecordIsMissing(entityName, recordId);
            return false;
        }

        ThrowIfLinkAbove(recordPath);
        return true;
    }

    internal bool EntityHasRecords(string entityName)
    {
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

        return CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory)
            && Directory.EnumerateFiles(recordsDirectory, "*.jcs").Any();
    }

    internal async IAsyncEnumerable<byte[]> ReadAllRecordsAsync(
        string entityName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var record in ReadAllNamedRecordsAsync(entityName, cancellationToken))
            yield return record.Payload;
    }

    internal async IAsyncEnumerable<JsonColdStoreRecord> ReadAllNamedRecordsAsync(
        string entityName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

        ThrowIfAListedRecordIsMissing(JsonColdStoreNameEncoder.EncodePathSegment(entityName));
        if (!CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory))
            yield break;

        var names = Names(entityName);
        foreach (var recordPath in names.ListFiles(recordsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = DecodeCurrentRecordId(recordPath, names);
            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            ThrowIfNotAsSaved(recordPath, recordId, payload);
            yield return new JsonColdStoreRecord(recordId, DecodeRecord(recordPath, payload, _options));
        }
    }

    private JsonColdStoreFilePath PlaceOf(string fullPath) =>
        JsonColdStoreFilePath.In(_options.DatabaseDirectory, fullPath);

    private bool CurrentRecordsDirectoryExistsAndIsSafe(string recordsDirectory)
    {
        if (!Directory.Exists(recordsDirectory))
            return false;

        if (JsonColdStoreDirectoryWalker.IsReparsePoint(recordsDirectory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore current records directory cannot be a reparse point.");
        }

        ThrowIfLinkAbove(["entities", Path.GetFileName(Path.GetDirectoryName(recordsDirectory))!, "records"]);
        return true;
    }

    // Behind a link among the folders above it, a file outside the store looks like one of its own. Looked at once
    // per entity: one lookup can read many records.
    private void ThrowIfLinkAbove(string[] recordPath)
    {
        if (_foldersWithoutLink.Contains(recordPath[1]))
            return;

        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, recordPath);
        _foldersWithoutLink.Add(recordPath[1]);
    }

    internal async Task<JsonColdStoreStartupValidationResult> VerifyAllRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        var entitiesDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities");

        if (!Directory.Exists(entitiesDirectory))
            return new JsonColdStoreStartupValidationResult(0);

        var verificationOptions = _options.Integrity.VerifyOnStartup
            ? _options with
            {
                Integrity = _options.Integrity with
                {
                    VerifyOnRead = true,
                },
            }
            : _options;
        var verifiedRecords = 0;

        foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = DecodeCurrentRecordId(recordPath);
            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            ThrowIfNotAsSaved(recordPath, recordId, payload);
            _ = DecodeRecord(recordPath, payload, verificationOptions);
            verifiedRecords++;
        }

        if (Checked)
        {
            foreach (var entityDirectory in Directory.EnumerateDirectories(entitiesDirectory))
                ThrowIfAListedRecordIsMissing(Path.GetFileName(entityDirectory));
        }

        return new JsonColdStoreStartupValidationResult(verifiedRecords);
    }

    internal async Task<JsonColdStoreRecordRepairResult> RepairAllRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        RequireStorageMutations();

        var entitiesDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities");

        if (!Directory.Exists(entitiesDirectory))
            return new JsonColdStoreRecordRepairResult(0, 0);

        var repairOptions = _options with
        {
            Integrity = _options.Integrity with
            {
                VerifyOnRead = _options.Integrity.EnableChecksums,
            },
        };
        var verifiedRecords = 0;
        var recordPaths = EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory)
            .ToArray();

        var named = new Dictionary<string, JsonColdStoreRecordNames>(StringComparer.Ordinal);
        // The file may be sound and only hashes.json lost: it is not moved for that.
        foreach (var recordPath in recordPaths)
        {
            var stem = Path.GetFileNameWithoutExtension(recordPath);
            var names = NamesOfFile(recordPath, named);
            if (names.Sealed && JsonColdStoreSealedNames.IsLong(stem) && names.TryId(stem) is null)
            {
                throw new InvalidOperationException(
                    $"Record file '{recordPath}' can't be named, because hashes.json doesn't list its key. "
                    + "Nothing was changed. Call RepairJsonColdStoreAsync(takeFilesAsTheyAre: true), or restore "
                    + "the whole store from a backup.");
            }
        }

        // First decide, then move: with a wrong key every record looks damaged.
        var damaged = new List<string>();
        var undecryptable = new List<string>();
        var otherKeyIds = new List<string>();
        var keyedMismatches = new List<string>();
        var keyedMatches = 0;
        var anyDecrypted = false;

        foreach (var recordPath in recordPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(recordPath))
                continue;

            if (!HasRecordName(recordPath, NamesOfFile(recordPath, named)))
            {
                damaged.Add(recordPath);
                continue;
            }

            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            var place = PlaceOf(recordPath);
            var isEncrypted = JsonColdStorePayloadCodec.IsEncryptedEnvelope(payload);
            if (_options.Files is { Strict: true, Encrypted: true } && !isEncrypted)
            {
                // Not written by this store.
                damaged.Add(recordPath);
                continue;
            }

            if (JsonColdStorePayloadCodec.IsOfAnotherKeyId(payload, _options, place))
            {
                otherKeyIds.Add(place.Value);
                continue;
            }

            try
            {
                _ = JsonColdStorePayloadCodec.Decode(payload, repairOptions, place);
                verifiedRecords++;
                anyDecrypted |= isEncrypted;
                if (repairOptions.Integrity.VerifyOnRead && JsonColdStorePayloadCodec.HasKeyedChecksum(payload))
                    keyedMatches++;
            }
            catch (InvalidDataException exception)
            {
                (JsonColdStorePayloadCodec.IsNotConverted(exception) ? undecryptable
                    : JsonColdStorePayloadCodec.IsKeyedMismatch(exception) ? keyedMismatches
                    : damaged).Add(recordPath);
            }
            catch (CryptographicException)
            {
                undecryptable.Add(recordPath);
            }
            catch (InvalidOperationException exception)
            {
                // A key that isn't configured: the settings decide, not the file.
                throw new InvalidOperationException(
                    $"Record file '{place.Value}': {exception.Message} Nothing was changed.",
                    exception);
            }
        }

        if (otherKeyIds.Count > 0)
        {
            throw new InvalidOperationException(
                $"{otherKeyIds.Count} records were written with this encryption key under another key id. Nothing was changed. "
                + "Configure that key id, or none. First files: " + string.Join(", ", otherKeyIds.Take(5)) + ".");
        }

        // The store file is encrypted like the records: opened with this key, it shows that the key is right.
        if (undecryptable.Count > 0 && !anyDecrypted && _options.Files is not { Strict: true, Encrypted: true })
        {
            throw new InvalidOperationException(
                "No record and not the store's own file can be decrypted with this encryption key. Nothing was changed.");
        }

        if ((keyedMismatches.Count >= 2 && keyedMatches <= keyedMismatches.Count)
            || (keyedMismatches.Count == 1 && keyedMatches == 0 && _options.Files is not { Strict: true, Keyed: true }))
        {
            throw new InvalidOperationException(
                $"{keyedMismatches.Count} of {keyedMismatches.Count + keyedMatches} records don't match the integrity key. "
                + "The store was probably written with another key. Nothing was changed. "
                + "If the key is right, these records are damaged: restore them from a backup, or delete their files, then repair again. "
                + "First files: " + string.Join(", ", keyedMismatches.Take(5).Select(path => PlaceOf(path).Value)) + ".");
        }

        string[] toMove = [.. damaged, .. undecryptable, .. keyedMismatches];
        foreach (var recordPath in toMove)
        {
            if (Checked)
                await QuarantineAndUnlistAsync(recordPath, cancellationToken);
            else
                QuarantineRecordPath(recordPath);
        }

        return new JsonColdStoreRecordRepairResult(verifiedRecords, toMove.Length);
    }

    // A copy is kept first; the record and its entry in hashes.json then go in one save.
    private async Task QuarantineAndUnlistAsync(string recordPath, CancellationToken cancellationToken)
    {
        // Read before anything changes: a long name is known only while hashes.json lists it.
        var recordId = JsonColdStoreRecordNames.ForDirectory(_options, Path.GetDirectoryName(recordPath)!)
            .TryId(Path.GetFileNameWithoutExtension(recordPath));
        QuarantineRecordPath(recordPath, keepOriginal: true);
        var batch = new JsonColdStoreJournalBatch();
        var target = JsonColdStoreFilePath.In(_options.DatabaseDirectory, recordPath).Value.Split('/');
        batch.Delete(target);
        try
        {
            var segment = target[1];
            var saved = JsonColdStoreHeads.ReadRecordHashes(_options, segment);
            if (recordId is not null && saved.Remove(recordId))
            {
                string[] segments = ["entities", segment, "hashes.json"];
                batch.Stage(segments, JsonColdStorePayloadCodec.Encode(
                    JsonSerializer.SerializeToUtf8Bytes(saved),
                    _options,
                    JsonColdStoreFilePath.Of(segments)));
            }

            _savedHashes[segment] = saved;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            // A name that is no record name, or a hash document that isn't as saved: only the file goes.
        }

        await Journal.CommitAsync(batch, cancellationToken);
        Journal.ThrowIfUnfinished();
    }

    private static IEnumerable<string> EnumerateCurrentRecordPathsForMaintenance(string entitiesDirectory)
    {
        if (!Directory.Exists(entitiesDirectory))
            yield break;

        foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenanceDirectory(entitiesDirectory))
            yield return recordPath;
    }

    private static IEnumerable<string> EnumerateCurrentRecordPathsForMaintenanceDirectory(string directory)
    {
        if (JsonColdStoreDirectoryWalker.IsReparsePoint(directory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore current record directory cannot be a reparse point.");
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.jcs").Order(StringComparer.Ordinal))
        {
            if (JsonColdStoreDirectoryWalker.IsReparsePoint(file))
            {
                throw new JsonColdStoreUnsafePathException(
                    "The JSONColdStore current record file cannot be a reparse point.");
            }

            yield return file;
        }

        foreach (var childDirectory in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenanceDirectory(childDirectory))
                yield return recordPath;
        }
    }

    // One per records folder, so that hashes.json is read once for all its long names.
    private JsonColdStoreRecordNames NamesOfFile(string recordPath, Dictionary<string, JsonColdStoreRecordNames> named)
    {
        var directory = Path.GetDirectoryName(recordPath)!;
        if (!named.TryGetValue(directory, out var names))
            named[directory] = names = JsonColdStoreRecordNames.For(_options, Path.GetFileName(Path.GetDirectoryName(directory)) ?? "");

        return names;
    }

    private string DecodeCurrentRecordId(string recordPath, JsonColdStoreRecordNames? names = null)
    {
        try
        {
            ValidateCurrentRecordPathShape(recordPath);
            names ??= JsonColdStoreRecordNames.ForDirectory(_options, Path.GetDirectoryName(recordPath)!);
            return names.Id(Path.GetFileNameWithoutExtension(recordPath));
        }
        catch (InvalidDataException) when (!Checked)
        {
            QuarantineRecordPath(recordPath);
            throw;
        }
    }

    private static bool HasRecordName(string recordPath, JsonColdStoreRecordNames names)
    {
        try
        {
            ValidateCurrentRecordPathShape(recordPath);
            _ = names.Id(Path.GetFileNameWithoutExtension(recordPath));
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static void ValidateCurrentRecordPathShape(string recordPath)
    {
        var recordsDirectory = Path.GetDirectoryName(recordPath);
        if (!string.Equals(
                Path.GetFileName(recordsDirectory),
                "records",
                StringComparison.Ordinal))
        {
            throw new InvalidDataException("The current record path is not under a records directory.");
        }

        var entityDirectory = Path.GetDirectoryName(recordsDirectory);
        if (string.IsNullOrWhiteSpace(entityDirectory))
            throw new InvalidDataException("The current record path does not include an entity directory.");

        _ = JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(entityDirectory));
    }

    /// <summary>
    /// Finishes the saves that left a pending file. <paramref name="finishSave"/> gets the entity name and record id
    /// of a finished record and does the rest of its save from what is on disk; false sets the pending file aside.
    /// </summary>
    internal async Task<JsonColdStoreRecoveryResult> RecoverPendingManifestsAsync(
        CancellationToken cancellationToken = default,
        Func<string, string, CancellationToken, Task<bool>>? finishSave = null)
    {
        RequireStorageMutations();

        var pendingDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "_transactions",
            "pending");

        if (!RecoveryDirectoryExistsAndIsSafe("_transactions", "pending"))
        {
            var deletedOrphans = DeleteOrphanedStagedWrites(new HashSet<Guid>());
            return new JsonColdStoreRecoveryResult(0, 0, deletedOrphans);
        }

        var completed = 0;
        var failed = 0;
        foreach (var manifestPath in Directory.GetFiles(pendingDirectory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A file that can't be read just now says nothing about the save: the save stays pending.
            var manifestBytes = await ExecuteReplayAsync(
                token => JsonColdStoreFileReader.ReadAllBytesAsync(_options, manifestPath, token),
                cancellationToken);
            // Set for every save that isn't one of the journal.
            JsonColdStoreWriteManifest manifest = null!;
            JsonColdStoreJournalManifest? journal = null;
            try
            {
                var json = DecodeManifest(manifestBytes, PlaceOf(manifestPath));
                // Only a store with a key has saves of the journal.
                if (_options.Encryption is not null || _options.Integrity.Key is not null)
                    journal = JsonColdStoreJournal.TryReadManifest(json);
                if (journal is null)
                {
                    manifest = JsonSerializer.Deserialize<JsonColdStoreWriteManifest>(json, ManifestJsonOptions)!;
                    ThrowIfIncomplete(manifest);
                }
                else
                {
                    ThrowIfIncomplete(manifestPath, journal);
                }
            }
            catch (CryptographicException)
            {
                throw;
            }
            catch (InvalidOperationException) when (_protectManifests)
            {
                throw;
            }
            catch (JsonColdStoreUnsafePathException)
            {
                throw;
            }
            catch
            {
                await MoveManifestToFailedAsync(manifestPath, cancellationToken);
                // Written also with the event log off: nothing else tells that a save was set aside.
                await _eventLog.AppendAsync(
                    "manifest.failed",
                    manifestId: Guid.TryParseExact(Path.GetFileNameWithoutExtension(manifestPath), "N", out var id) ? id : null,
                    detail: "damaged",
                    cancellationToken: cancellationToken,
                    evenIfDisabled: true);
                failed++;
                continue;
            }

            if (journal is not null)
            {
                if (await RecoverJournalAsync(manifestPath, journal, cancellationToken))
                    completed++;
                else
                    failed++;
                continue;
            }

            // A save that names a file the file system can't hold can never be applied; kept pending, it would
            // stop every later opening.
            if (HasNameTooLong(manifest.TargetPathSegments)
                || (manifest.StagedPathSegments is not null && HasNameTooLong(manifest.StagedPathSegments)))
            {
                await SetAsideTooLongAsync(manifestPath, manifest, cancellationToken);
                failed++;
                continue;
            }

            // Nothing a manifest names is moved, written or deleted through a link.
            JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, manifest.TargetPathSegments);
            if (manifest.StagedPathSegments is not null)
            {
                // The recovery folders first: their own check says that it is one of them.
                _ = RecoveryDirectoryExistsAndIsSafe(manifest.StagedPathSegments[..^1]);
                JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, manifest.StagedPathSegments);
            }

            var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. manifest.TargetPathSegments]);

            switch (manifest.Operation)
            {
                case JsonColdStoreManifestOperation.Write when File.Exists(targetPath):
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            DeleteStagedIfExists(manifest);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    if (await CompleteRecoveryAsync(manifestPath, manifest, "write", finishSave, cancellationToken))
                        completed++;
                    else
                        failed++;
                    break;

                case JsonColdStoreManifestOperation.Write
                    when manifest.StagedPathSegments is not null
                    && StagedPayloadExists(manifest):
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            PublishStagedWrite(manifest);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    if (await CompleteRecoveryAsync(manifestPath, manifest, "write-staged", finishSave, cancellationToken))
                        completed++;
                    else
                        failed++;
                    break;

                case JsonColdStoreManifestOperation.Write:
                    await MoveManifestToFailedAsync(manifestPath, cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.failed",
                        manifestId: manifest.ManifestId,
                        detail: "write-target-missing",
                        cancellationToken: cancellationToken);
                    failed++;
                    break;

                case JsonColdStoreManifestOperation.Delete:
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            DeleteFileIfExists(targetPath);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    if (await CompleteRecoveryAsync(manifestPath, manifest, "delete", finishSave, cancellationToken))
                        completed++;
                    else
                        failed++;
                    break;

                default:
                    await MoveManifestToFailedAsync(manifestPath, cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.failed",
                        manifestId: manifest.ManifestId,
                        detail: "unsupported-operation",
                        cancellationToken: cancellationToken);
                    failed++;
                    break;
            }
        }

        var deletedOrphanedStagedWrites = DeleteOrphanedStagedWrites(ReadPendingManifestIds());
        return new JsonColdStoreRecoveryResult(completed, failed, deletedOrphanedStagedWrites);
    }

    // A manifest that parses but lacks what a replay needs, or names no place in the store, is as damaged as one
    // that doesn't parse: kept pending, it would stop every later opening.
    private static void ThrowIfIncomplete(JsonColdStoreWriteManifest? manifest)
    {
        if (manifest is null
            || !IsPath(manifest.TargetPathSegments)
            || (manifest.StagedPathSegments is not null && !IsPath(manifest.StagedPathSegments)))
        {
            throw new InvalidDataException("The manifest lacks what a replay needs, or names no place in the store.");
        }
    }

    private static bool IsPath(string[]? segments) =>
        segments is { Length: > 0 } && segments.All(JsonColdStorePathValidator.IsChildName);

    private static void ThrowIfIncomplete(string manifestPath, JsonColdStoreJournalManifest journal)
    {
        if (journal.Operations is null
            || !string.Equals(journal.JournalId.ToString("N"), Path.GetFileNameWithoutExtension(manifestPath), StringComparison.OrdinalIgnoreCase)
            || journal.Operations.Any(operation => operation is null
                || !IsPath(operation.Target)
                || (operation.Action == JsonColdStoreJournal.PublishAction && !IsPath(operation.Staged))))
        {
            throw new InvalidDataException("The manifest lacks what a replay needs, or names no place in the store.");
        }
    }

    // True when the save is in place; false when it was set aside.
    private async Task<bool> RecoverJournalAsync(
        string manifestPath,
        JsonColdStoreJournalManifest journal,
        CancellationToken cancellationToken)
    {
        if (journal.Operations.Any(operation => HasNameTooLong(operation.Target)
            || (operation.Staged is not null && HasNameTooLong(operation.Staged))))
        {
            await SetAsideJournalAsync(manifestPath, journal, "name-too-long", cancellationToken);
            return false;
        }

        try
        {
            // The whole manifest is looked at before the first step is applied.
            Journal.CheckBeforeReplay(journal);
            await Journal.ReplayAsync(journal, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonColdStoreJournalContentMissingException)
        {
            // The note comes before the setting aside: a save set aside without it would never be reported.
            if (exception is JsonColdStoreJournalContentMissingException missing)
            {
                await JsonColdStorePartialSaves.WriteNoteAsync(
                    _options, journal.JournalId.ToString("N"), missing, cancellationToken);
            }

            await SetAsideJournalAsync(
                manifestPath,
                journal,
                exception is JsonColdStoreJournalContentMissingException ? "content-missing" : "unsupported-operation",
                cancellationToken);
            return false;
        }

        await _eventLog.AppendAsync(
            "manifest.recovered",
            manifestId: journal.JournalId,
            detail: "journal",
            cancellationToken: cancellationToken);
        return true;
    }

    // The staged files are moved beside the manifest first: left in staged/, the cleanup would delete them.
    private async Task SetAsideJournalAsync(
        string manifestPath,
        JsonColdStoreJournalManifest journal,
        string detail,
        CancellationToken cancellationToken)
    {
        var id = journal.JournalId.ToString("N");
        if (RecoveryDirectoryExistsAndIsSafe("_transactions", "staged", id))
        {
            var failedDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
                _options,
                "_transactions",
                "failed");
            var kept = Path.Combine(failedDirectory, id);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(kept, "The failed manifest target cannot be a reparse point.");
            if (!Directory.Exists(kept))
            {
                JsonColdStoreSafeFiles.Move(
                    _options.RootDirectory,
                    JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "_transactions", "staged", id),
                    kept,
                    overwrite: false);
            }
        }

        await MoveManifestToFailedAsync(manifestPath, cancellationToken);
        // Written also with the event log off: nothing else tells that a save was set aside.
        await _eventLog.AppendAsync(
            "manifest.failed",
            manifestId: journal.JournalId,
            detail: detail,
            cancellationToken: cancellationToken,
            evenIfDisabled: true);
    }

    private async Task<bool> CompleteRecoveryAsync(
        string manifestPath,
        JsonColdStoreWriteManifest manifest,
        string detail,
        Func<string, string, CancellationToken, Task<bool>>? finishSave,
        CancellationToken cancellationToken)
    {
        string? entityName = null;
        string? recordId = null;
        if (finishSave is not null
            && manifest.TargetPathSegments is ["entities", var entity, "records", var file]
            && file.EndsWith(".jcs", StringComparison.Ordinal)
            && !(TryDecodeName(entity, out entityName)
                && TryDecodeName(file[..^".jcs".Length], out recordId)
                && await finishSave(entityName, recordId, cancellationToken)))
        {
            await MoveManifestToFailedAsync(manifestPath, cancellationToken);
            // Written also with the event log off: nothing else tells that the save was not finished.
            await _eventLog.AppendAsync(
                "manifest.failed",
                entityName: entityName,
                recordId: recordId,
                manifestId: manifest.ManifestId,
                detail: "save-not-finished: the indexes of this record may be behind; run the index rebuild",
                cancellationToken: cancellationToken,
                evenIfDisabled: true);
            return false;
        }

        await ExecuteReplayAsync(
            _ =>
            {
                JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, manifestPath);
                return Task.CompletedTask;
            },
            cancellationToken);
        await _eventLog.AppendAsync(
            "manifest.recovered",
            manifestId: manifest.ManifestId,
            detail: detail,
            cancellationToken: cancellationToken);
        return true;
    }

    // A name counts only if a save could have written it: it decodes and encodes back to exactly itself.
    private static bool TryDecodeName(string segment, out string name)
    {
        try
        {
            name = JsonColdStoreNameEncoder.DecodePathSegment(segment);
        }
        catch (InvalidDataException)
        {
            name = string.Empty;
        }

        return !string.IsNullOrWhiteSpace(name)
            && string.Equals(JsonColdStoreNameEncoder.EncodePathSegment(name), segment, StringComparison.Ordinal);
    }

    private static bool HasNameTooLong(IEnumerable<string> pathSegments) =>
        pathSegments.Any(segment => segment.Length > JsonColdStoreNameEncoder.MaxFileNameLength);

    private async Task SetAsideTooLongAsync(
        string manifestPath,
        JsonColdStoreWriteManifest manifest,
        CancellationToken cancellationToken)
    {
        // The staged payload is moved beside the manifest: left in staged/, the cleanup would delete it.
        if (manifest.StagedPathSegments is { } staged && !HasNameTooLong(staged))
        {
            var stagedPath = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. staged]);
            if (File.Exists(stagedPath))
            {
                var failedDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
                    _options,
                    "_transactions",
                    "failed");
                JsonColdStoreSafeFiles.Move(
                    _options.RootDirectory,
                    stagedPath,
                    Path.Combine(failedDirectory, Path.GetFileName(stagedPath)),
                    overwrite: true);
            }
        }

        await MoveManifestToFailedAsync(manifestPath, cancellationToken);
        // Written also with the event log off: nothing else tells that a save was set aside.
        await _eventLog.AppendAsync(
            "manifest.failed",
            manifestId: manifest.ManifestId,
            detail: "name-too-long",
            cancellationToken: cancellationToken,
            evenIfDisabled: true);
    }

    private static void ThrowIfRecordNameTooLong(string entityName, string recordId)
    {
        if (JsonColdStoreNameEncoder.GetRecordFileNameLength(recordId) > JsonColdStoreNameEncoder.MaxFileNameLength)
        {
            throw new InvalidOperationException(
                $"The key of the JSONColdStore entity '{entityName}' is too long for a record file name.");
        }
    }

    private HashSet<Guid> ReadPendingManifestIds()
    {
        if (!RecoveryDirectoryExistsAndIsSafe("_transactions", "pending"))
            return [];

        var pendingDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "_transactions",
            "pending");
        return Directory.EnumerateFiles(pendingDirectory, "*.json")
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(name => Guid.TryParseExact(name, "N", out _))
            .Select(name => Guid.ParseExact(name, "N"))
            .ToHashSet();
    }

    private int DeleteOrphanedStagedWrites(IReadOnlySet<Guid> activeManifestIds)
    {
        var stagedDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "_transactions",
            "staged");
        if (!RecoveryDirectoryExistsAndIsSafe("_transactions", "staged"))
            return 0;

        var deleted = 0;
        foreach (var stagedPath in Directory.EnumerateFiles(stagedDirectory, "*.jcs"))
        {
            var stagedName = Path.GetFileNameWithoutExtension(stagedPath);
            if (Guid.TryParseExact(stagedName, "N", out var manifestId)
                && activeManifestIds.Contains(manifestId))
            {
                continue;
            }

            if (JsonColdStoreDirectoryWalker.IsReparsePoint(stagedPath))
                continue;

            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, stagedPath);
            deleted++;
        }

        // A save of the journal stages its files in a folder named after its manifest.
        foreach (var directory in Directory.EnumerateDirectories(stagedDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var journalId)
                || activeManifestIds.Contains(journalId)
                || JsonColdStoreDirectoryWalker.IsReparsePoint(directory))
            {
                continue;
            }

            JsonColdStoreSafeFiles.DeleteFolder(_options.RootDirectory, directory, recursive: true);
            deleted++;
        }

        return deleted;
    }

    private bool StagedPayloadExists(JsonColdStoreWriteManifest manifest)
    {
        if (!RecoveryDirectoryExistsAndIsSafe(manifest.StagedPathSegments![..^1]))
            return false;

        var stagedPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. manifest.StagedPathSegments!]);
        return File.Exists(stagedPath);
    }

    private void PublishStagedWrite(JsonColdStoreWriteManifest manifest)
    {
        if (manifest.StagedPathSegments is null)
            throw new InvalidDataException("The write manifest does not contain a staged payload path.");

        var stagedPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. manifest.StagedPathSegments]);
        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. manifest.TargetPathSegments]);

        CreateSafeTargetDirectory(manifest.TargetPathSegments);
        JsonColdStoreSafeFiles.Move(_options.RootDirectory, stagedPath, targetPath, overwrite: true);
    }

    private void DeleteStagedIfExists(JsonColdStoreWriteManifest manifest)
    {
        if (manifest.StagedPathSegments is null)
            return;

        DeleteIfExists(manifest.StagedPathSegments);
    }

    private byte[] EncodeManifest(JsonColdStoreWriteManifest manifest)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions);
        // In a store whose files are bound, a manifest is an envelope with either key.
        return _protectManifests || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(
                json,
                _options,
                JsonColdStoreFilePath.Of(GetPendingManifestPathSegments(manifest.ManifestId)))
            : json;
    }

    private byte[] DecodeManifest(ReadOnlySpan<byte> bytes, JsonColdStoreFilePath place)
    {
        byte[] json;
        if (_protectManifests
            || JsonColdStorePayloadCodec.IsBoundEnvelope(bytes)
            || JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
        {
            json = JsonColdStorePayloadCodec.Decode(bytes, _options, place);
        }
        else
        {
            if (_options.Files is { Strict: true })
                throw new InvalidDataException("The JSONColdStore manifest is plain, and the store's files are not.");

            json = bytes.ToArray();
        }

        return json;
    }

    private Task ExecuteReplayAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken) =>
        JsonColdStoreRetryPolicy.ExecuteAsync(
            _options.TransactionReplay,
            operation,
            IsTransientReplayException,
            cancellationToken);

    private Task<TResult> ExecuteReplayAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken) =>
        JsonColdStoreRetryPolicy.ExecuteAsync(
            _options.TransactionReplay,
            operation,
            IsTransientReplayException,
            cancellationToken);

    internal static bool IsTransientReplayException(Exception exception) =>
        exception is IOException
        || (exception is UnauthorizedAccessException and not JsonColdStoreUnsafePathException);

    private bool RecoveryDirectoryExistsAndIsSafe(params string[] directorySegments)
    {
        var currentSegments = new List<string>(directorySegments.Length);
        foreach (var segment in directorySegments)
        {
            currentSegments.Add(segment);
            var directory = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. currentSegments]);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(directory);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                throw new JsonColdStoreUnsafePathException(
                    "The JSONColdStore transaction recovery directory cannot be safely inspected.");
            }
            catch (UnauthorizedAccessException)
            {
                throw new JsonColdStoreUnsafePathException(
                    "The JSONColdStore transaction recovery directory cannot be safely inspected.");
            }

            if ((attributes & FileAttributes.Directory) == 0)
                return false;

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new JsonColdStoreUnsafePathException(
                    "The JSONColdStore transaction recovery directory cannot be a reparse point.");
            }
        }

        return true;
    }

    private void CreateSafeTargetDirectory(IReadOnlyList<string> targetPathSegments)
    {
        if (targetPathSegments.Count <= 1)
        {
            JsonColdStoreDirectoryGuard.CreateDirectory(_options);
            return;
        }

        JsonColdStoreDirectoryGuard.CreateDirectory(
            _options,
            [.. targetPathSegments.Take(targetPathSegments.Count - 1)]);
    }

    private void RequireStorageMutations()
    {
        if (!_allowStorageMutations)
        {
            throw new InvalidOperationException(
                "This JSONColdStore session does not own the writer lock and cannot mutate storage.");
        }
    }

    internal static string[] GetRecordPathSegments(string entityName, string recordId) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "records",
        JsonColdStoreNameEncoder.EncodeRecordName(recordId) + ".jcs",
    ];

    internal static string[] GetPendingManifestPathSegments(Guid manifestId) =>
    [
        "_transactions",
        "pending",
        manifestId.ToString("N") + ".json",
    ];

    internal static string[] GetStagedWritePathSegments(Guid manifestId) =>
    [
        "_transactions",
        "staged",
        manifestId.ToString("N") + ".jcs",
    ];

    private void DeleteIfExists(IEnumerable<string> pathSegments)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. pathSegments]);

        DeleteFileIfExists(path);
    }

    private Task MoveManifestToFailedAsync(string manifestPath, CancellationToken cancellationToken)
    {
        return ExecuteReplayAsync(
            _ =>
            {
                MoveManifestToFailed(manifestPath);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    private void MoveManifestToFailed(string manifestPath)
    {
        var failedDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options,
            "_transactions",
            "failed");

        var failedPath = Path.Combine(failedDirectory, Path.GetFileName(manifestPath));
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            failedPath,
            "The failed manifest target cannot be a reparse point.");
        KeepStagedPayload(manifestPath, failedDirectory);
        JsonColdStoreSafeFiles.Move(_options.RootDirectory, manifestPath, failedPath, overwrite: true);
    }

    // The staged payload has the manifest's name. Left in staged/ without its manifest, the cleanup would delete it,
    // and with it the record that was being saved.
    private void KeepStagedPayload(string manifestPath, string failedDirectory)
    {
        if (!RecoveryDirectoryExistsAndIsSafe("_transactions", "staged"))
            return;

        var name = Path.GetFileNameWithoutExtension(manifestPath) + ".jcs";
        var stagedPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "_transactions",
            "staged",
            name);
        if (File.Exists(stagedPath) && !JsonColdStoreDirectoryWalker.IsReparsePoint(stagedPath))
            JsonColdStoreSafeFiles.Move(_options.RootDirectory, stagedPath, Path.Combine(failedDirectory, name), overwrite: true);
    }

    private void QuarantineRecordPath(string recordPath, bool keepOriginal = false)
    {
        if (!_allowStorageMutations)
            return;

        if (!File.Exists(recordPath))
            return;

        var quarantineDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options,
            "_quarantine",
            "records");

        var quarantinedAt = DateTimeOffset.UtcNow;
        var quarantinePath = GetQuarantinePath(quarantineDirectory, recordPath, quarantinedAt);
        // Only a file of the store is moved or copied, never one behind a link.
        var root = _options.RootDirectory;
        if (keepOriginal)
        {
            using var source = JsonColdStoreSafeFiles.OpenRead(root, recordPath);
            using var copy = JsonColdStoreSafeFiles.CreateNew(root, quarantinePath);
            // Before the content: a record that only its owner may read must not get a copy that others can read.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(copy.SafeFileHandle, File.GetUnixFileMode(source.SafeFileHandle));
            source.CopyTo(copy);
        }
        else
        {
            JsonColdStoreSafeFiles.Move(root, recordPath, quarantinePath, overwrite: false);
        }

        JsonColdStoreSafeFiles.SetLastWriteTimeUtc(root, quarantinePath, quarantinedAt.UtcDateTime);
        PruneExpiredQuarantineFiles(quarantineDirectory);
    }

    internal const string QuarantineNoteExtension = ".name";

    // The kept name is the time, a unique part and the record's file name. A long record file name leaves no room
    // for the first two: the kept file then gets a short name, and a note beside it says which file it was.
    private string GetQuarantinePath(string quarantineDirectory, string recordPath, DateTimeOffset quarantinedAt)
    {
        var shortName = quarantinedAt.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N");
        var fileName = Path.GetFileName(recordPath);
        var fullName = shortName + "-" + fileName;
        if (System.Text.Encoding.UTF8.GetByteCount(fullName) <= JsonColdStoreNameEncoder.MaxFileNameLength)
            return Path.Combine(quarantineDirectory, fullName);

        // Written before the file is moved, so that there is never a kept file without its name.
        var notePath = Path.Combine(quarantineDirectory, shortName + QuarantineNoteExtension);
        JsonColdStoreAtomicFileWriter.Replace(
            _options.RootDirectory,
            notePath,
            System.Text.Encoding.UTF8.GetBytes(
                Path.GetRelativePath(Path.GetFullPath(_options.DatabaseDirectory), recordPath)
                    .Replace(Path.DirectorySeparatorChar, '/')));
        return Path.Combine(quarantineDirectory, shortName + Path.GetExtension(fileName));
    }

    private void PruneExpiredQuarantineFiles(string quarantineDirectory)
    {
        if (_options.Quarantine.Retention < TimeSpan.Zero)
            return;

        var cutoff = DateTimeOffset.UtcNow.Subtract(_options.Quarantine.Retention).UtcDateTime;
        foreach (var file in Directory.EnumerateFiles(quarantineDirectory, "*.jcs"))
        {
            try
            {
                if (JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, file) < cutoff)
                {
                    JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, file);
                    JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, Path.ChangeExtension(file, QuarantineNoteExtension));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void DeleteFileIfExists(string path)
    {
        // A folder of that name is left. A link to one is refused by the deletion.
        if (!JsonColdStoreFileSystem.DirectoryExists(path) || JsonColdStoreFileSystem.IsReparsePoint(path))
            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, path);
    }
}

internal sealed record JsonColdStoreWriteManifest(
    Guid ManifestId,
    DateTimeOffset CreatedAt,
    string[] TargetPathSegments,
    int PayloadLength,
    string[]? StagedPathSegments = null,
    JsonColdStoreManifestOperation Operation = JsonColdStoreManifestOperation.Write)
{
    internal static JsonColdStoreWriteManifest CreateWrite(string[] targetPathSegments, int payloadLength)
    {
        if (payloadLength < 0)
            throw new ArgumentOutOfRangeException(nameof(payloadLength), "Payload length cannot be negative.");

        return new JsonColdStoreWriteManifest(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            targetPathSegments,
            payloadLength,
            null,
            JsonColdStoreManifestOperation.Write);
    }

    internal static JsonColdStoreWriteManifest CreateStagedWrite(string[] targetPathSegments, int payloadLength)
    {
        if (payloadLength < 0)
            throw new ArgumentOutOfRangeException(nameof(payloadLength), "Payload length cannot be negative.");

        var manifestId = Guid.NewGuid();
        return new JsonColdStoreWriteManifest(
            manifestId,
            DateTimeOffset.UtcNow,
            targetPathSegments,
            payloadLength,
            JsonColdStoreRecordStore.GetStagedWritePathSegments(manifestId),
            JsonColdStoreManifestOperation.Write);
    }

    internal static JsonColdStoreWriteManifest CreateDelete(string[] targetPathSegments) =>
        new(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            targetPathSegments,
            0,
            Operation: JsonColdStoreManifestOperation.Delete);
}

internal sealed record JsonColdStoreRecoveryResult(
    int CompletedManifests,
    int FailedManifests,
    int DeletedOrphanedStagedWrites = 0,
    int DeletedTemporaryFiles = 0);

internal sealed record JsonColdStoreRecord(string RecordId, byte[] Payload);

internal sealed record JsonColdStoreStartupValidationResult(int VerifiedRecords);

internal sealed record JsonColdStoreRecordRepairResult(
    int VerifiedRecords,
    int QuarantinedRecords);

internal enum JsonColdStoreManifestOperation
{
    Write,
    Delete,
}
