using System.Runtime.CompilerServices;
using System.Diagnostics;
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

    private static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWaitForQuiet = TimeSpan.FromSeconds(10);

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreOptions _writeOptions;
    private readonly bool _protectManifests;
    private readonly bool _allowStorageMutations;
    private readonly JsonColdStoreEventLog _eventLog;

    // The entity folders that were found to have no link above their record files.
    private readonly HashSet<string> _foldersWithoutLink = new(StringComparer.Ordinal);

    // hashes.json per entity folder, loaded once for this session and again when a file doesn't agree with it.
    private readonly Dictionary<string, Dictionary<string, string>> _savedHashes = new(StringComparer.Ordinal);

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

    /// <summary>Applies batches of file changes, records and index documents together, as one unit.</summary>
    internal JsonColdStoreJournal Journal { get; }

    /// <summary>
    /// The changes a transaction has staged and not yet committed. Reads through this store see them:
    /// a staged file instead of the stored one, a staged delete as gone, a staged new record as there.
    /// Only the session of the transaction has one.
    /// </summary>
    internal JsonColdStoreJournalBatch? Overlay { get; set; }

    /// <summary>
    /// Adds a record write to a journal batch: the new record file, plus the removal of the same
    /// record under any other name or extension. Returns the SHA-256 of the file's bytes.
    /// </summary>
    internal string StageRecordWrite(
        JsonColdStoreJournalBatch batch,
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json) =>
        StageRecordWrite(batch, entityName, recordId, utf8Json, out _);

    /// <summary>The same, and the size and time the record file will have.</summary>
    internal string StageRecordWrite(
        JsonColdStoreJournalBatch batch,
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json,
        out JsonColdStoreFileStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(batch);
        RequireStorageMutations();

        var envelope = JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions);
        var names = Names(entityName, batch);
        var recordPath = RecordPath(names, recordId, envelope);
        var payload = envelope
            ? JsonColdStorePayloadCodec.Encode(utf8Json.Span, _writeOptions, JsonColdStoreFilePath.Of(recordPath))
            : JsonColdStorePlainRecord.Format(utf8Json.Span);
        // The time is set, not left to the file system, so that the stamp can be staged with the record. Whole
        // microseconds: what common file systems keep. Where less is kept, the content hash shows it is unchanged.
        var now = DateTime.UtcNow;
        var written = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        stamp = new JsonColdStoreFileStamp(payload.Length, written.Ticks);
        batch.Stage(recordPath, payload, written);
        StageSiblingDeletes(batch, recordPath, names, recordId);
        return JsonColdStoreHashStore.ComputeHash(payload);
    }

    /// <summary>Adds the removal of a record, under every name and extension it can have, to a batch.</summary>
    internal void StageRecordDelete(
        JsonColdStoreJournalBatch batch,
        string entityName,
        string recordId)
    {
        ArgumentNullException.ThrowIfNull(batch);
        RequireStorageMutations();

        var names = Names(entityName, batch);
        var recordPath = RecordPath(names, recordId, JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions));
        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        if (JsonColdStoreFileSystem.FileExists(targetPath) || batch.TryGet(recordPath, out _))
            batch.Delete(recordPath);

        StageSiblingDeletes(batch, recordPath, names, recordId);
    }

    /// <summary>Adds the removal of a file given by its full path to a batch when the file exists.</summary>
    internal void StageDeleteIfExists(JsonColdStoreJournalBatch batch, string? absolutePath)
    {
        if (absolutePath is null || !JsonColdStoreFileSystem.FileExists(absolutePath))
            return;

        var root = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
        batch.Delete(Path.GetRelativePath(root, absolutePath).Split(Path.DirectorySeparatorChar));
    }

    /// <summary>Adds the removal of every other file that can hold the same record, where it exists.</summary>
    internal void StageSiblingDeletes(
        JsonColdStoreJournalBatch batch,
        string[] recordPath,
        JsonColdStoreRecordNames names,
        string? recordId = null)
    {
        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        foreach (var sibling in JsonColdStoreRecordFiles.GetSiblingPaths(targetPath, names, recordId))
            StageDeleteIfExists(batch, sibling);
    }

    internal async Task WriteRecordAsync(
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json,
        CancellationToken cancellationToken = default)
    {
        RequireStorageMutations();

        if (JsonColdStoreHeads.Applies(_options))
        {
            var batch = new JsonColdStoreJournalBatch();
            var hashes = new JsonColdStoreHashStore(_options, _protectManifests, batch);
            var hash = StageRecordWrite(batch, entityName, recordId, utf8Json);
            await hashes.SetAsync(entityName, recordId, hash, cancellationToken);
            await CommitSingleAsync(batch, "record.write", entityName, recordId, cancellationToken);
            return;
        }

        var envelope = JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions);
        var recordPath = RecordPath(Names(entityName), recordId, envelope);
        var payload = envelope
            ? JsonColdStorePayloadCodec.Encode(utf8Json.Span, _writeOptions, JsonColdStoreFilePath.Of(recordPath))
            : JsonColdStorePlainRecord.Format(utf8Json.Span);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(recordPath, payload.Length, envelope);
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

        try
        {
            PublishStagedWrite(manifest);
            DeleteAlternateRecordFile(manifest.TargetPathSegments);
            DeleteIfExists(manifestPath);
            await _eventLog.AppendAsync(
                "record.write",
                entityName,
                recordId,
                manifest.ManifestId,
                cancellationToken: cancellationToken);
        }
        catch
        {
            throw;
        }
    }

    internal async Task DeleteRecordAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        RequireStorageMutations();

        if (JsonColdStoreHeads.Applies(_options))
        {
            var batch = new JsonColdStoreJournalBatch();
            var hashes = new JsonColdStoreHashStore(_options, _protectManifests, batch);
            StageRecordDelete(batch, entityName, recordId);
            await hashes.RemoveAsync(entityName, recordId, cancellationToken);
            await CommitSingleAsync(batch, "record.delete", entityName, recordId, cancellationToken);
            return;
        }

        var recordPath = RecordPath(
            Names(entityName),
            recordId,
            JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions));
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
        DeleteAlternateRecordFile(manifest.TargetPathSegments);

        DeleteIfExists(manifestPath);
        await _eventLog.AppendAsync(
            "record.delete",
            entityName,
            recordId,
            manifest.ManifestId,
            cancellationToken: cancellationToken);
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

    internal async Task<byte[]> ReadRecordAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default) =>
        (await ReadNamedRecordAsync(entityName, recordId, cancellationToken)).Payload;

    internal async Task<JsonColdStoreRecord> ReadNamedRecordAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        var recordPath = ResolveRecordPathSegments(entityName, recordId);
        var activeRecordPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        byte[]? staged = null;
        var isStaged = Overlay is not null && Overlay.TryGet(recordPath, out staged);
        if (isStaged && staged is null)
        {
            // Deleted by the transaction: as absent as after the commit, although the file is still there.
            throw new FileNotFoundException("The record is deleted in this transaction.", activeRecordPath);
        }

        if (staged is null)
            ThrowIfLinkAbove(recordPath);

        var payload = staged
            ?? CheckSaved(
                activeRecordPath,
                recordId,
                await JsonColdStoreAtomicFileWriter.ReadAsync(
                    _options,
                    recordPath,
                    cancellationToken));

        return await DecodeSettledAsync(recordId, activeRecordPath, payload, _options, staged is null, cancellationToken);
    }

    /// <summary>Reads the record file at a path as it is on disk.</summary>
    internal async Task<JsonColdStoreRecord> ReadFileAsync(
        string recordId,
        string path,
        CancellationToken cancellationToken)
    {
        var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken);
        return await DecodeSettledAsync(recordId, path, payload, _options, fromDisk: true, cancellationToken);
    }

    // An editor may save in several steps. A plain file that can't be read and changed a moment ago is read again
    // until it has been quiet for that long; only then is it an error.
    private async Task<JsonColdStoreRecord> DecodeSettledAsync(
        string recordId,
        string path,
        byte[] payload,
        JsonColdStoreOptions options,
        bool fromDisk,
        CancellationToken cancellationToken)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return DecodeRecordFile(recordId, path, payload, options);
            }
            catch (InvalidDataException) when (fromDisk
                && options.Encryption is null
                && options.Integrity.Key is null
                && JsonColdStoreRecordFiles.IsPlainPath(path)
                && waiting.Elapsed < LongestWaitForQuiet
                && ChangedJustNow(path, out var untilQuiet))
            {
                await Task.Delay(untilQuiet, cancellationToken);
            }

            payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken);
        }
    }

    private bool ChangedJustNow(string path, out TimeSpan untilQuiet)
    {
        // A time slightly ahead (another machine's clock) counts as just now; one far ahead does not.
        var age = DateTime.UtcNow - JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, path);
        untilQuiet = QuietTime - age;
        return age < QuietTime && age > -QuietTime;
    }

    internal string GetRecordsDirectory(string entityName) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

    /// <summary>The record files on disk, whatever a transaction has staged.</summary>
    internal string[] ListStoredRecordFiles(string entityName)
    {
        var directory = GetRecordsDirectory(entityName);
        return CurrentRecordsDirectoryExistsAndIsSafe(directory)
            ? [.. Directory.EnumerateFiles(directory).Where(JsonColdStoreRecordFiles.IsRecordFileName)]
            : [];
    }

    /// <summary>The file on disk that holds the record under one of the names the library gives it, or null.</summary>
    internal string? FindRecordFile(string entityName, string recordId)
    {
        foreach (var segments in GetRecordPathCandidates(Names(entityName), recordId))
        {
            var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. segments]);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(
                path,
                "The JSONColdStore current record cannot be a reparse point.");
            if (JsonColdStoreFileSystem.FileExists(path))
            {
                ThrowIfLinkAbove(segments);
                return path;
            }
        }

        return null;
    }

    /// <summary>Whether the batch writes or deletes the record.</summary>
    internal bool IsStaged(string entityName, string recordId, JsonColdStoreJournalBatch batch) =>
        !batch.IsEmpty
        && GetRecordPathCandidates(Names(entityName, batch), recordId).Any(segments => batch.TryGet(segments, out _));

    /// <summary>Whether the file has one of the names the library gives the record.</summary>
    internal static bool IsNameOf(string path, string recordId)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        return stem == JsonColdStoreNameEncoder.EncodeRecordName(recordId)
            || (!JsonColdStoreNameEncoder.IsExactId(recordId) && stem == JsonColdStoreNameEncoder.EncodePathSegment(recordId));
    }

    internal bool RecordExists(
        string entityName,
        string recordId,
        JsonColdStoreJournalBatch? batch = null)
    {
        batch ??= Overlay;
        foreach (var segments in GetRecordPathCandidates(Names(entityName, batch), recordId))
        {
            if (batch is not null && batch.TryGet(segments, out var pending))
            {
                if (pending is not null)
                    return true;

                continue;
            }

            var path = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. segments]);

            JsonColdStoreFileGuard.ThrowIfReparsePoint(
                path,
                "The JSONColdStore current record cannot be a reparse point.");

            if (JsonColdStoreFileSystem.FileExists(path))
            {
                ThrowIfLinkAbove(segments);
                return true;
            }
        }

        ThrowIfListedRecordIsMissing(batch, entityName, recordId);
        return false;
    }

    internal bool EntityHasRecords(string entityName)
    {
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

        if (Overlay is not null)
            return ListRecordFiles(Names(entityName, Overlay), recordsDirectory).Any();

        return CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory)
            && JsonColdStoreRecordFiles.Any(recordsDirectory);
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
        var names = Names(entityName, Overlay);
        foreach (var recordPath in CurrentRecordFiles(names, entityName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = DecodeCurrentRecordId(recordPath, names);
            var payload = Overlay is not null && TryGetStaged(recordPath, out var staged) && staged is not null
                ? staged
                : CheckSaved(
                    recordPath,
                    recordId,
                    await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken));
            yield return await DecodeSettledAsync(recordId, recordPath, payload, _options, fromDisk: true, cancellationToken);
        }
    }

    /// <summary>
    /// The record ids of the current layout, from the file names alone: no file is opened. One id per record, also
    /// when it is stored under two names. Inside a transaction, records it wrote are listed and records it deleted
    /// are not.
    /// </summary>
    internal IEnumerable<string> ListRecordIds(string entityName)
    {
        var names = Names(entityName, Overlay);
        foreach (var recordPath in CurrentRecordFiles(names, entityName))
            yield return DecodeCurrentRecordId(recordPath, names);
    }

    // The record files of an entity; a listed record without a file is an error, or is passed to onMissing.
    private IEnumerable<string> CurrentRecordFiles(
        JsonColdStoreRecordNames names,
        string entityName,
        Action<string, Exception>? onMissing = null)
    {
        if (!JsonColdStoreHeads.Applies(_options))
            return FoundRecordFiles(names, entityName);

        var files = FoundRecordFiles(names, entityName).ToArray();
        ReportMissingRecords(entityName, files, onMissing);
        return files;
    }

    // What the entity has now, as file paths or names, compared with what hashes.json lists.
    private void ReportMissingRecords(
        string entityName,
        IReadOnlyCollection<string> present,
        Action<string, Exception>? onMissing)
    {
        var segment = JsonColdStoreNameEncoder.EncodePathSegment(entityName);
        var missing = MissingRecordIds(segment, present, SavedHashes(segment, reload: false));
        if (missing.Length > 0)
            missing = MissingRecordIds(segment, present, SavedHashes(segment, reload: true));

        // A read that stops names the first few and counts the rest.
        if (onMissing is null && missing.Length > 1 && !JsonColdStoreCommitSequence.HasPendingManifest(_options))
        {
            throw ListedRecordsHaveNoFile(
                JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, "entities", segment, "records"),
                segment,
                missing);
        }

        foreach (var recordId in missing)
        {
            var path = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                RecordPath(Names(entityName), recordId, envelope: true));
            var exception = JsonColdStoreHeads.Changed(_options, path);
            if (onMissing is null)
                throw exception;

            onMissing(path, exception);
        }
    }

    // The names of an entity's committed records, kept until the store's commit counter or the folder changes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Commits, DateTime Changed, string[] Ids)>
        ListedRecordIds = new(StringComparer.Ordinal);

    /// <summary>The record ids of the committed records, without the changes of a transaction.</summary>
    internal IReadOnlyList<string> ListStoredRecordIds(string entityName)
    {
        var directory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");
        if (!CurrentRecordsDirectoryExistsAndIsSafe(directory))
        {
            ThrowIfListedIsNotAmong(entityName, []);
            return [];
        }

        // Nothing is kept of a listing made while a save was being applied. A file moved by hand changes the
        // folder's time but not the counter.
        var pending = JsonColdStoreCommitSequence.HasPendingManifest(_options);
        var commits = JsonColdStoreCommitSequence.ReadCount(_options);
        var changed = JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, directory);
        if (!pending
            && ListedRecordIds.TryGetValue(directory, out var kept)
            && kept.Commits == commits
            && kept.Changed == changed)
        {
            return kept.Ids;
        }

        var names = Names(entityName);
        var ids = JsonColdStoreRecordFiles.Enumerate(directory, names)
            .Select(path => DecodeCurrentRecordId(path, names))
            .ToArray();
        // Only a listing that has been compared is kept.
        ThrowIfListedIsNotAmong(entityName, ids);
        if (!pending
            && !JsonColdStoreCommitSequence.HasPendingManifest(_options)
            && JsonColdStoreCommitSequence.ReadCount(_options) == commits)
        {
            ListedRecordIds[directory] = (commits, changed, ids);
        }

        return ids;
    }

    private void ThrowIfListedIsNotAmong(string entityName, IReadOnlyCollection<string> ids)
    {
        if (JsonColdStoreHeads.Applies(_options))
        {
            ReportMissingRecords(
                entityName,
                [.. ids.Select(Names(entityName).Name)],
                onMissing: null);
        }
    }

    /// <summary>Whether a save of the running transaction has written a record under this file name in any case.</summary>
    internal bool IsNameStagedIgnoringCase(string entityName, string recordId)
    {
        if (Overlay is null)
            return false;

        var names = Names(entityName, Overlay);
        return Overlay.HoldsRecordNameIgnoringCase(names.Folder, names.Name(recordId));
    }

    /// <summary>The record ids that the saves of the running transaction have written.</summary>
    internal IEnumerable<string> ListStagedRecordIds(string entityName)
    {
        if (Overlay is null)
            return [];

        var names = Names(entityName, Overlay);
        return Overlay.RecordNames(names.Folder).Select(names.Id);
    }

    private IEnumerable<string> FoundRecordFiles(JsonColdStoreRecordNames names, string entityName)
    {
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

        if (Overlay is not null)
            return ListRecordFiles(names, recordsDirectory);

        return CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory)
            ? JsonColdStoreRecordFiles.Enumerate(recordsDirectory, names)
            : [];
    }

    /// <summary>
    /// Like <see cref="ReadAllNamedRecordsAsync"/>, but a record file that can't be read or decoded is passed to
    /// <paramref name="onUnreadable"/> with its path and skipped.
    /// </summary>
    internal async IAsyncEnumerable<JsonColdStoreRecord> ReadAllNamedRecordsSkippingUnreadableAsync(
        string entityName,
        Action<string, Exception> onUnreadable,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var names = Names(entityName, Overlay);
        foreach (var recordPath in CurrentRecordFiles(names, entityName, onUnreadable))
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonColdStoreRecord record;
            try
            {
                var recordId = DecodeCurrentRecordId(recordPath, names);
                var payload = Overlay is not null && TryGetStaged(recordPath, out var staged) && staged is not null
                    ? staged
                    : CheckSaved(
                        recordPath,
                        recordId,
                        await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken));
                record = await DecodeSettledAsync(recordId, recordPath, payload, _options, fromDisk: true, cancellationToken);
            }
            catch (Exception exception) when (IsProblemOfTheRecord(exception))
            {
                onUnreadable(recordPath, exception);
                continue;
            }

            yield return record;
        }
    }

    /// <summary>
    /// Whether an exception from reading or turning a record into an entity comes from that record's content. Not a
    /// cancellation and not the disk or the permissions, which say nothing about the record.
    /// </summary>
    internal static bool IsProblemOfTheRecord(Exception exception) =>
        exception is not (OperationCanceledException or IOException or UnauthorizedAccessException or OutOfMemoryException);

    // The record files of an entity as they will be after the commit of the transaction: the stored files without
    // the ones the transaction deleted, plus the ones it wrote, in the order of the stored store.
    private IEnumerable<string> ListRecordFiles(JsonColdStoreRecordNames names, string recordsDirectory)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(recordsDirectory))
            {
                if (!(TryGetStaged(file, out var content) && content is null))
                    files.Add(file);
            }
        }

        var entityDirectory = names.Folder;
        foreach (var file in Overlay!.Files)
        {
            if (file.Content is not null
                && file.Target.Length == 4
                && file.Target[0] == "entities"
                && file.Target[1] == entityDirectory
                && file.Target[2] == "records")
            {
                files.Add(JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, file.Target));
            }
        }

        return JsonColdStoreRecordFiles.Enumerate(files, names);
    }

    private bool TryGetStaged(string fullPath, out byte[]? content)
    {
        var relative = Path.GetRelativePath(_options.DatabaseDirectory, fullPath)
            .Split(Path.DirectorySeparatorChar);
        return Overlay!.TryGet(relative, out content);
    }

    private bool CurrentRecordsDirectoryExistsAndIsSafe(string recordsDirectory)
    {
        if (!JsonColdStoreFileSystem.DirectoryExists(recordsDirectory))
            return false;

        if (JsonColdStoreFileSystem.IsReparsePoint(recordsDirectory))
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

        if (!JsonColdStoreFileSystem.DirectoryExists(entitiesDirectory))
            return new JsonColdStoreStartupValidationResult(0);

        var verificationOptions = _options.Integrity.VerifyOnStartup && _options.Integrity.EnableChecksums
            ? _options with
            {
                Integrity = _options.Integrity with
                {
                    VerifyOnRead = true,
                },
            }
            : _options;
        var verifiedRecords = 0;
        var named = new Dictionary<string, JsonColdStoreRecordNames>(StringComparer.Ordinal);

        foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = DecodeCurrentRecordId(recordPath, NamesOfFile(recordPath, named));
            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            if (JsonColdStoreHeads.Applies(_options))
                payload = CheckSaved(recordPath, recordId, payload);

            _ = DecodeRecordFile(string.Empty, recordPath, payload, verificationOptions);

            verifiedRecords++;
        }

        if (JsonColdStoreHeads.Applies(_options))
            VerifyNoRecordIsMissing(entitiesDirectory);

        return new JsonColdStoreStartupValidationResult(verifiedRecords);
    }

    internal async Task<JsonColdStoreRecordRepairResult> RepairAllRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        RequireStorageMutations();

        var entitiesDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities");

        if (!JsonColdStoreFileSystem.DirectoryExists(entitiesDirectory))
            return new JsonColdStoreRecordRepairResult(0, 0);

        var repairOptions = _options with
        {
            Integrity = _options.Integrity with
            {
                VerifyOnRead = _options.Integrity.EnableChecksums,
            },
        };
        var withoutChecksumOptions = repairOptions with
        {
            Integrity = repairOptions.Integrity with { VerifyOnRead = false },
        };
        var recordPaths = EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory)
            .ToArray();

        // First decide, then move: nothing is moved until every record has been looked at.
        var verifiedRecords = 0;
        var named = new Dictionary<string, JsonColdStoreRecordNames>(StringComparer.Ordinal);
        // Damaged envelopes go to _quarantine/records, which UseQuarantine may delete after a time; what may be a
        // person's work or a setting's doing (plain JSON, names, keyed checksums) goes to _quarantine/kept, which nothing deletes.
        var toRecords = new List<string>();
        var toKept = new List<string>();
        var keyedChecksumFailures = new List<string>();
        var keyedChecksumPasses = 0;
        var tagFailures = new List<string>();
        var otherKeyIds = new List<string>();
        var anyRecordDecrypted = false;
        var withoutChecksum = new List<string>();

        foreach (var recordPath in recordPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!JsonColdStoreFileSystem.FileExists(recordPath))
                continue;

            if (!TryDecodeCurrentRecordIdForRepair(recordPath, NamesOfFile(recordPath, named)))
            {
                // The file may be sound and only hashes.json lost: it is not moved for that.
                if (_options.Files is { Encrypted: true }
                    && JsonColdStoreSealedNames.IsLong(Path.GetFileNameWithoutExtension(recordPath)))
                {
                    throw new InvalidOperationException(
                        $"Record file '{recordPath}' can't be named, because hashes.json doesn't list its key. "
                        + "Nothing was changed. Call RepairJsonColdStoreAsync(takeFilesAsTheyAre: true), or restore "
                        + "the whole store from a backup.");
                }

                toKept.Add(recordPath);
                continue;
            }

            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            var place = JsonColdStoreFilePath.In(_options.DatabaseDirectory, recordPath);
            if (_options.Files is { Strict: true, Encrypted: true } && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(payload))
            {
                // Not written by this store, but readable: nothing deletes it.
                toKept.Add(recordPath);
                continue;
            }

            if (JsonColdStorePayloadCodec.IsOfAnotherKeyId(payload, _options, place))
            {
                otherKeyIds.Add(recordPath);
                continue;
            }

            var isEnvelope = JsonColdStorePayloadCodec.IsEnvelope(payload);
            var noChecksum = isEnvelope
                && repairOptions.Integrity.VerifyOnRead
                && !JsonColdStorePayloadCodec.HasChecksum(payload);
            try
            {
                _ = isEnvelope
                    ? JsonColdStorePayloadCodec.Decode(
                        payload,
                        noChecksum ? withoutChecksumOptions : repairOptions,
                        place)
                    : DecodeRecordFile(string.Empty, recordPath, payload, repairOptions).Payload;
                verifiedRecords++;
                if (noChecksum)
                    withoutChecksum.Add(recordPath);
                else if (isEnvelope && repairOptions.Integrity.VerifyOnRead
                    && JsonColdStorePayloadCodec.HasKeyedChecksum(payload))
                    keyedChecksumPasses++;

                if (isEnvelope && JsonColdStorePayloadCodec.IsEncryptedEnvelope(payload))
                    anyRecordDecrypted = true;
            }
            catch (InvalidDataException ex)
                when (JsonColdStorePayloadCodec.IsChecksumMismatch(ex, out var keyed) && keyed)
            {
                // With a keyed checksum, damage and "another key" look the same until all records are seen.
                keyedChecksumFailures.Add(recordPath);
            }
            catch (CryptographicException)
            {
                tagFailures.Add(recordPath);
            }
            catch (InvalidOperationException ex) when (isEnvelope)
            {
                // A key that isn't configured: the settings decide, not the file.
                throw new InvalidOperationException($"Record file '{recordPath}': {ex.Message} Nothing was changed.", ex);
            }
            catch (InvalidDataException)
            {
                (isEnvelope || !JsonColdStoreRecordFiles.IsPlainPath(recordPath) ? toRecords : toKept).Add(recordPath);
            }
        }

        if (otherKeyIds.Count > 0)
        {
            throw new InvalidOperationException(
                $"{otherKeyIds.Count} records were written with this encryption key under another key id. Nothing was changed. "
                + "Configure that key id, or none. First files: "
                + string.Join(", ", otherKeyIds.Take(5).Select(path => $"'{path}'")) + ".");
        }

        // A save with the wrong key succeeds and leaves records that pass, so "none passes" is not enough:
        // when no more records pass than fail, the key is the likelier cause than the damage.
        // No record passes: one failing record is as likely a wrong key as damage, unless a file of the store itself
        // (_store.json, _model.json) carries a keyed checksum that matches this key.
        var refuse = keyedChecksumFailures.Count >= 2 && keyedChecksumPasses <= keyedChecksumFailures.Count;
        if (!refuse && keyedChecksumFailures.Count >= 1 && keyedChecksumPasses == 0)
            refuse = !await StoreFileProvesIntegrityKeyAsync(cancellationToken);

        if (refuse)
        {
            throw new InvalidOperationException(
                $"{keyedChecksumFailures.Count} of {keyedChecksumFailures.Count + keyedChecksumPasses} records don't match the integrity key. "
                + "The store was probably written with another key. Nothing was changed. "
                + "If the key is right, these records are damaged: restore them from a backup, or delete their files, then repair again. "
                + "First files: " + string.Join(", ", keyedChecksumFailures.Take(5).Select(path => $"'{path}'")) + ".");
        }

        toKept.AddRange(keyedChecksumFailures);
        if (tagFailures.Count > 0)
        {
            if (!anyRecordDecrypted && !await StoreFileProvesEncryptionKeyAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "No record and not the store's own file can be decrypted with this encryption key. Nothing was changed.");
            }

            toRecords.AddRange(tagFailures);
        }

        var movedFiles = new List<JsonColdStoreQuarantinedFile>();
        foreach (var (recordPath, folder) in toRecords.Select(path => (path, "records"))
            .Concat(toKept.Select(path => (path, "kept")))
            .OrderBy(item => item.path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var movedTo = JsonColdStoreHeads.Applies(_options)
                ? await MoveAndUnlistAsync(entitiesDirectory, recordPath, folder, cancellationToken)
                : MoveRecordToQuarantine(entitiesDirectory, recordPath, folder);
            if (movedTo is not null)
                movedFiles.Add(new JsonColdStoreQuarantinedFile(recordPath, movedTo));
        }

        PruneExpiredQuarantineFiles(Path.Combine(_options.DatabaseDirectory, "_quarantine", "records"));
        return new JsonColdStoreRecordRepairResult(verifiedRecords, movedFiles.Count)
        {
            MovedFiles = movedFiles,
            WithoutChecksum = withoutChecksum,
        };
    }

    private async Task<bool> StoreFileProvesIntegrityKeyAsync(CancellationToken cancellationToken)
    {
        if (_options.Integrity.Key is not { } key)
            return false;

        foreach (var name in new[] { JsonColdStoreCatalog.StoreFileName, "_model.json" })
        {
            var file = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, name);
            if (!JsonColdStoreFileSystem.FileExists(file))
                continue;

            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, file, cancellationToken);
            if (JsonColdStorePayloadCodec.MatchesKeyedIntegrity(bytes, key, JsonColdStoreFilePath.Of(name)) == true)
                return true;
        }

        return false;
    }

    private async Task<bool> StoreFileProvesEncryptionKeyAsync(CancellationToken cancellationToken)
    {
        if (_options.Encryption is null)
            return false;

        var storeFile = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreCatalog.StoreFileName);
        if (!JsonColdStoreCatalog.StoreFileExists(storeFile))
            return false;

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, storeFile, cancellationToken);
        if (!JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
            return false;

        try
        {
            _ = JsonColdStorePayloadCodec.Decode(
                bytes,
                _options with
                {
                    Encryption = _options.Encryption with { KeyId = null },
                    Files = new JsonColdStoreFileBinding(),
                },
                JsonColdStoreFilePath.Of(JsonColdStoreCatalog.StoreFileName));
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private Dictionary<string, string> SavedHashes(string entitySegment, bool reload)
    {
        if (!reload && _savedHashes.TryGetValue(entitySegment, out var hashes))
            return hashes;

        return _savedHashes[entitySegment] = JsonColdStoreHeads.RecordHashes(_options, entitySegment, reload);
    }

    private static bool IsAsSaved(Dictionary<string, string> saved, string recordId, byte[]? bytes) =>
        saved.TryGetValue(recordId, out var expected)
            ? string.Equals(JsonColdStoreHeads.Hash(bytes), expected, StringComparison.OrdinalIgnoreCase)
            : bytes is null;

    /// <summary>The bytes of a record file read from disk, when they are what the last save of the record wrote.</summary>
    private byte[] CheckSaved(string recordPath, string recordId, byte[] bytes)
    {
        if (!JsonColdStoreHeads.Applies(_options))
            return bytes;

        var segment = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(recordPath))!);
        if (IsAsSaved(SavedHashes(segment, reload: false), recordId, bytes))
            return bytes;

        return IsAsSaved(SavedHashes(segment, reload: true), recordId, bytes)
            ? bytes
            : throw JsonColdStoreHeads.Changed(_options, recordPath);
    }

    private void ThrowIfListedRecordIsMissing(JsonColdStoreJournalBatch? batch, string entityName, string recordId)
    {
        if (!JsonColdStoreHeads.Applies(_options)
            || GetRecordPathCandidates(Names(entityName, batch), recordId)
                .Any(path => batch?.TryGet(path, out _) == true))
        {
            return;
        }

        var segment = JsonColdStoreNameEncoder.EncodePathSegment(entityName);
        if (!SavedHashes(segment, reload: false).ContainsKey(recordId))
            return;

        // Read again: the record may have been deleted since the hashes were read.
        if (SavedHashes(segment, reload: true).ContainsKey(recordId))
        {
            throw JsonColdStoreHeads.Changed(_options, JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                RecordPath(Names(entityName), recordId, envelope: true)));
        }
    }

    // The ids hashes.json lists that no file holds, leaving out what the transaction has deleted.
    private string[] MissingRecordIds(string entitySegment, IEnumerable<string> files, Dictionary<string, string> saved)
    {
        var missing = new HashSet<string>(saved.Keys, StringComparer.Ordinal);
        var names = JsonColdStoreRecordNames.For(_options, entitySegment, Overlay);
        var staged = Overlay?.Files
            .Where(file => file.Target.Length == 4
                && file.Target[0] == "entities"
                && file.Target[1] == entitySegment
                && file.Target[2] == "records")
            .Select(file => file.Target[3]) ?? [];
        foreach (var file in files.Concat(staged))
        {
            try
            {
                missing.Remove(names.Id(Path.GetFileNameWithoutExtension(file)));
            }
            catch (InvalidDataException)
            {
                // A file whose name is no record name is reported where it is read.
            }
        }

        return [.. missing.Order(StringComparer.Ordinal)];
    }

    // The ids are keys, which a sealed name doesn't show: the files are named.
    private InvalidDataException ListedRecordsHaveNoFile(string records, string segment, string[] missing)
    {
        var names = JsonColdStoreRecordNames.For(_options, segment);
        var files = missing.Take(5)
            .Select(recordId => names.Name(recordId) + JsonColdStoreRecordFiles.EnvelopeExtension);
        return new InvalidDataException(
            $"Records listed as saved have no file in '{records}': {string.Join(", ", files)}"
            + (missing.Length > 5 ? $" and {missing.Length - 5} more. " : ". ")
            + "Restore the whole store from a backup, or call RepairJsonColdStoreAsync(takeFilesAsTheyAre: "
            + "true) to keep the files as they are now. Nothing was changed.");
    }

    private void VerifyNoRecordIsMissing(string entitiesDirectory)
    {
        foreach (var entity in Directory.EnumerateDirectories(entitiesDirectory))
        {
            var segment = Path.GetFileName(entity);
            var records = Path.Combine(entity, "records");
            string[] Missing(bool reload) => MissingRecordIds(
                segment,
                CurrentRecordsDirectoryExistsAndIsSafe(records)
                    ? JsonColdStoreRecordFiles.Enumerate(records, JsonColdStoreRecordNames.For(_options, segment))
                    : [],
                SavedHashes(segment, reload));
            var missing = Missing(reload: false);
            if (missing.Length > 0)
                missing = Missing(reload: true);

            if (missing.Length > 0)
            {
                throw ListedRecordsHaveNoFile(records, segment, missing);
            }
        }
    }

    // A repair moves a record away, so it is no longer listed: in one save. A hashes.json that can't be read
    // stays as it is.
    private async Task<string?> MoveAndUnlistAsync(
        string entitiesDirectory,
        string recordPath,
        string folder,
        CancellationToken cancellationToken)
    {
        var batch = new JsonColdStoreJournalBatch();
        // Read before the file goes: a long name is known only while hashes.json lists it.
        var recordId = JsonColdStoreRecordNames.ForDirectory(_options, Path.GetDirectoryName(recordPath)!)
            .TryId(Path.GetFileNameWithoutExtension(recordPath));
        var movedTo = MoveRecordToQuarantine(entitiesDirectory, recordPath, folder, batch);
        if (movedTo is null)
            return null;

        var segment = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(recordPath))!);
        try
        {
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
        }

        await Journal.CommitAsync(batch, cancellationToken);
        Journal.ThrowIfUnfinished();
        return movedTo;
    }

    private static IEnumerable<string> EnumerateCurrentRecordPathsForMaintenance(string entitiesDirectory)
    {
        if (!JsonColdStoreFileSystem.DirectoryExists(entitiesDirectory))
            yield break;

        foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenanceDirectory(entitiesDirectory))
            yield return recordPath;
    }

    private static IEnumerable<string> EnumerateCurrentRecordPathsForMaintenanceDirectory(string directory)
    {
        if (JsonColdStoreFileSystem.IsReparsePoint(directory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore current record directory cannot be a reparse point.");
        }

        var inRecordsDirectory = string.Equals(
            Path.GetFileName(directory),
            "records",
            StringComparison.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory)
            .Where(file => JsonColdStoreRecordFiles.IsPlainPath(file)
                ? inRecordsDirectory
                : JsonColdStoreRecordFiles.IsRecordFileName(file))
            .Order(StringComparer.Ordinal))
        {
            if (JsonColdStoreFileSystem.IsReparsePoint(file))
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

    private string DecodeCurrentRecordId(string recordPath, JsonColdStoreRecordNames? names = null)
    {
        try
        {
            ValidateCurrentRecordPathShape(recordPath);
            names ??= JsonColdStoreRecordNames.ForDirectory(_options, Path.GetDirectoryName(recordPath)!);
            return names.Id(Path.GetFileNameWithoutExtension(recordPath));
        }
        catch (InvalidDataException ex)
        {
            if (JsonColdStoreRecordFiles.IsPlainPath(recordPath))
            {
                throw new InvalidDataException(
                    $"Record file '{recordPath}': the file name is not a valid record name. {ex.Message}",
                    ex);
            }

            throw;
        }
    }

    /// <summary>
    /// Turns a record file's bytes into the entity JSON. The content decides the decoder:
    /// an envelope is decoded, anything else is read as plain JSON text. Reading never moves
    /// or changes a file; a file that cannot be read is reported with its path.
    /// </summary>
    private JsonColdStoreRecord DecodeRecordFile(
        string recordId,
        string recordPath,
        byte[] fileBytes,
        JsonColdStoreOptions options)
    {
        if (JsonColdStorePayloadCodec.IsEnvelope(fileBytes))
        {
            try
            {
                return new JsonColdStoreRecord(
                    recordId,
                    JsonColdStorePayloadCodec.Decode(
                        fileBytes,
                        options,
                        JsonColdStoreFilePath.In(_options.DatabaseDirectory, recordPath)),
                    EnvelopeFilePath: recordPath);
            }
            catch (InvalidDataException ex) when (JsonColdStorePayloadCodec.IsChecksumMismatch(ex, out _))
            {
                throw new InvalidDataException(
                    $"Record file '{recordPath}': the payload checksum is invalid. The file is damaged, "
                    + "or the store was written with another integrity key. Nothing was changed.",
                    ex);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"Record file '{recordPath}': {ex.Message} Nothing was changed.", ex);
            }
            catch (AuthenticationTagMismatchException ex)
            {
                throw new AuthenticationTagMismatchException(
                    $"Record file '{recordPath}' can't be decrypted with the store's key: it is damaged, or was written "
                    + "with another key or for another place. Nothing was changed.",
                    ex);
            }
            catch (CryptographicException ex)
            {
                throw new CryptographicException($"Record file '{recordPath}': {ex.Message} Nothing was changed.", ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"Record file '{recordPath}': {ex.Message} Nothing was changed.", ex);
            }
        }

        if (options.Encryption?.RequireEncryptedStore == true)
            throw new InvalidOperationException($"Record file '{recordPath}' is not encrypted. The store requires encrypted payloads.");

        if (options.Files is { Strict: true })
            throw new InvalidDataException($"Record file '{recordPath}' is plain, and the store's files are not.");

        try
        {
            return new JsonColdStoreRecord(
                recordId,
                JsonColdStorePlainRecord.Read(fileBytes, recordPath),
                recordPath,
                FileHash: options.Encryption is null && options.Integrity.Key is null
                    ? JsonColdStoreHashStore.ComputeHash(fileBytes)
                    : null);
        }
        catch (InvalidDataException) when (!JsonColdStoreRecordFiles.IsPlainPath(recordPath))
        {
            // A .jcs file promises an envelope, so content that is neither one nor JSON is corrupt.
            throw;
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

    private bool TryDecodeCurrentRecordIdForRepair(string recordPath, JsonColdStoreRecordNames names)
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

    internal async Task<JsonColdStoreRecoveryResult> RecoverPendingManifestsAsync(
        CancellationToken cancellationToken = default)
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
        var namedTooLong = 0;
        var failedDetails = new List<string>();
        foreach (var manifestPath in Directory.GetFiles(pendingDirectory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            byte[] manifestBytes;
            try
            {
                manifestBytes = await ExecuteReplayAsync(
                    token => JsonColdStoreFileReader.ReadAllBytesAsync(_options, manifestPath, token),
                    cancellationToken);
            }
            catch (Exception exception) when (IsTransientReplayException(exception))
            {
                throw new IOException(
                    $"A save that already counted is waiting in '{manifestPath}' and can't be read: {exception.Message} "
                    + "Nothing was changed. Usually another program holds the file, or the app has no permission to read it. "
                    + "Once that's gone, start again: the save is then finished.",
                    exception);
            }

            JsonColdStoreWriteManifest? manifest;
            JsonColdStoreJournalManifest? journal;
            try
            {
                // A plain manifest counts only while the store is plain. Recovery runs before the switch to encrypted,
                // so every save of the plain store is finished by then.
                var place = JsonColdStoreFilePath.In(_options.DatabaseDirectory, manifestPath);
                var manifestJson = _protectManifests
                    ? JsonColdStorePayloadCodec.Decode(manifestBytes, _options, place)
                    : JsonColdStorePayloadCodec.DecodeDocument(manifestBytes, _options, place);
                journal = JsonColdStoreJournal.TryReadManifest(manifestJson);
                manifest = journal is null
                    ? JsonSerializer.Deserialize<JsonColdStoreWriteManifest>(manifestJson, ManifestJsonOptions)
                    : null;
                ThrowIfIncomplete(manifestPath, journal, manifest);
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
                await SetAsideAsync(manifestPath, cancellationToken);
                if (_protectManifests && !JsonColdStorePayloadCodec.IsEnvelope(manifestBytes))
                {
                    await _eventLog.AppendAsync(
                        "manifest.failed",
                        detail: "not-encrypted",
                        cancellationToken: cancellationToken);
                }

                failed++;
                continue;
            }

            if (journal is not null)
            {
                // Looked at first: a step with such a name can't even be looked at on disk.
                if (journal.Operations.Any(operation => !FitsFileNames(operation)))
                {
                    await SetAsideTooLongAsync(manifestPath, journal, failedDetails, cancellationToken);
                    failed++;
                    namedTooLong++;
                    continue;
                }

                try
                {
                    // The whole manifest is looked at before the first step is applied: with the content of a step gone,
                    // nothing more is applied and the save is set aside with its staged files.
                    Journal.CheckBeforeReplay(journal);
                    await Journal.ReplayAsync(journal, cancellationToken);
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonColdStoreJournalContentMissingException)
                {
                    // The note comes BEFORE the setting aside: a kill in between leaves the manifest pending, and the next start
                    // sets it aside again; a save set aside without its note would never be reported as only half there.
                    if (exception is JsonColdStoreJournalContentMissingException contentMissing)
                    {
                        failedDetails.Add(exception.Message);
                        await JsonColdStorePartialSaves.WriteNoteAsync(_options, journal.JournalId.ToString("N"), contentMissing, cancellationToken);
                    }

                    await SetAsideAsync(manifestPath, cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.failed",
                        manifestId: journal.JournalId,
                        detail: exception is JsonColdStoreJournalContentMissingException ? "content-missing" : "unsupported-operation",
                        cancellationToken: cancellationToken);
                    failed++;
                    continue;
                }

                await _eventLog.AppendAsync(
                    "manifest.recovered",
                    manifestId: journal.JournalId,
                    detail: "journal",
                    cancellationToken: cancellationToken);
                completed++;
                continue;
            }

            if (manifest is null)
            {
                await SetAsideAsync(manifestPath, cancellationToken);
                failed++;
                continue;
            }

            if (!JsonColdStoreNameEncoder.FitsFileNames(manifest.TargetPathSegments)
                || (manifest.StagedPathSegments is not null && !JsonColdStoreNameEncoder.FitsFileNames(manifest.StagedPathSegments)))
            {
                await SetAsideAsync(manifestPath, cancellationToken);
                await LogNameTooLongAsync(manifest.ManifestId, cancellationToken);
                failed++;
                namedTooLong++;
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
                // With a manifest present the staged payload is the newer version, so it wins over an existing target.
                case JsonColdStoreManifestOperation.Write
                    when manifest.StagedPathSegments is not null
                    && StagedPayloadExists(manifest):
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            PublishStagedWrite(manifest);
                            DeleteAlternateRecordFile(manifest.TargetPathSegments);
                            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, manifestPath);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.recovered",
                        manifestId: manifest.ManifestId,
                        detail: "write-staged",
                        cancellationToken: cancellationToken);
                    completed++;
                    break;

                case JsonColdStoreManifestOperation.Write when JsonColdStoreFileSystem.FileExists(targetPath):
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            DeleteStagedIfExists(manifest);
                            DeleteAlternateRecordFile(manifest.TargetPathSegments);
                            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, manifestPath);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.recovered",
                        manifestId: manifest.ManifestId,
                        detail: "write",
                        cancellationToken: cancellationToken);
                    completed++;
                    break;

                case JsonColdStoreManifestOperation.Write:
                    await SetAsideAsync(manifestPath, cancellationToken);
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
                            DeleteAlternateRecordFile(manifest.TargetPathSegments);
                            DeleteFileIfExists(manifestPath);
                            return Task.CompletedTask;
                        },
                        cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.recovered",
                        manifestId: manifest.ManifestId,
                        detail: "delete",
                        cancellationToken: cancellationToken);
                    completed++;
                    break;

                default:
                    await SetAsideAsync(manifestPath, cancellationToken);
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
        if (failed > 0)
        {
            var why = namedTooLong == 0 ? "their description is damaged"
                : namedTooLong == failed ? "they name a file the file system can't hold"
                : "their description is damaged or names a file the file system can't hold";
            throw new InvalidDataException(
                $"{failed} save(s) that already counted can't be finished, because {why}. "
                + $"Their files were kept in '{Path.Combine(_options.DatabaseDirectory, "_transactions", "failed")}'. "
                + (failedDetails.Count > 0 ? string.Join(" ", failedDetails) + " " : string.Empty)
                + "Records of such a save can be old or new. The next start works again; "
                + "check the records, then delete that folder to end this warning.");
        }

        return new JsonColdStoreRecoveryResult(completed, failed, deletedOrphanedStagedWrites);
    }

    private static bool FitsFileNames(JsonColdStoreJournalOperation operation) =>
        JsonColdStoreNameEncoder.FitsFileNames(operation.Target)
        && (operation.Staged is null || JsonColdStoreNameEncoder.FitsFileNames(operation.Staged));

    // A save that names a file the file system can't hold can never be applied; kept pending, it would stop every
    // later access. It goes to failed/ with its staged files. Steps run in order, so those before the first such
    // name may be in place already: then it is noted and reported like any save that is only partly there.
    private async Task SetAsideTooLongAsync(
        string manifestPath,
        JsonColdStoreJournalManifest journal,
        List<string> failedDetails,
        CancellationToken cancellationToken)
    {
        var done = new List<string>();
        var missing = new List<string>();
        var notApplied = new List<string>();
        foreach (var operation in journal.Operations)
        {
            var name = string.Join('/', operation.Target);
            if (!FitsFileNames(operation))
            {
                missing.Add(name);
                continue;
            }

            if (operation.Action != JsonColdStoreJournal.PublishAction || operation.Staged is null)
                continue;

            JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, operation.Staged);
            var staged = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. operation.Staged]);
            (JsonColdStoreFileSystem.FileExists(staged) ? notApplied : done).Add(name);
        }

        if (done.Count > 0)
        {
            var partly = new JsonColdStoreJournalContentMissingException(
                $"The save {journal.JournalId:N} counted, but it names a file the file system can't hold: "
                + $"{string.Join(", ", missing)}. Done: {string.Join(", ", done)}. "
                + $"Not applied: {(notApplied.Count == 0 ? "none" : string.Join(", ", notApplied))}. "
                + "This save is only partly in place: some records are new and some are old."
                + (JsonColdStorePartialSaves.HasHeads(_options) ? " " + JsonColdStorePartialSaves.TakeOrRestore : ""),
                done.Count)
            {
                Done = done,
                Missing = missing,
                NotApplied = notApplied,
            };
            failedDetails.Add(partly.Message);
            await JsonColdStorePartialSaves.WriteNoteAsync(_options, journal.JournalId.ToString("N"), partly, cancellationToken);
        }

        await SetAsideAsync(manifestPath, cancellationToken);
        await LogNameTooLongAsync(journal.JournalId, cancellationToken);
    }

    // Written also with the event log off: nothing else tells that a save was set aside.
    private Task LogNameTooLongAsync(Guid manifestId, CancellationToken cancellationToken) =>
        _eventLog.AppendAsync(
            "manifest.failed",
            manifestId: manifestId,
            detail: "name-too-long",
            cancellationToken: cancellationToken,
            evenIfDisabled: true);

    /// <summary>A manifest that parses but lacks what a replay needs is as damaged as one that doesn't parse.</summary>
    private static void ThrowIfIncomplete(
        string manifestPath,
        JsonColdStoreJournalManifest? journal,
        JsonColdStoreWriteManifest? manifest)
    {
        var incomplete = journal is not null
            ? journal.Operations is null
                || !string.Equals(journal.JournalId.ToString("N"), Path.GetFileNameWithoutExtension(manifestPath), StringComparison.OrdinalIgnoreCase)
                || journal.Operations.Any(operation => operation is null
                    || !IsPath(operation.Target)
                    || (operation.Action == JsonColdStoreJournal.PublishAction && !IsPath(operation.Staged)))
            : manifest is not null
                && (!IsPath(manifest.TargetPathSegments)
                    || (manifest.StagedPathSegments is not null && !IsPath(manifest.StagedPathSegments)));
        if (incomplete)
            throw new InvalidDataException("The manifest lacks what a replay needs, or names no place in the store.");
    }

    // A name that leads out of the store's folder can never be applied: kept pending, it would stop every later opening.
    private static bool IsPath(string[]? segments) =>
        segments is { Length: > 0 } && segments.All(JsonColdStorePathValidator.IsChildName);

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
        foreach (var stagedPath in Directory.EnumerateFiles(stagedDirectory).Where(JsonColdStoreRecordFiles.IsRecordFileName))
        {
            var stagedName = Path.GetFileNameWithoutExtension(stagedPath);
            if (Guid.TryParseExact(stagedName, "N", out var manifestId)
                && activeManifestIds.Contains(manifestId))
            {
                continue;
            }

            if (JsonColdStoreFileSystem.IsReparsePoint(stagedPath))
                continue;

            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, stagedPath);
            deleted++;
        }

        // A journal entry stages its files in a directory named after its manifest.
        foreach (var stagedDirectoryPath in Directory.EnumerateDirectories(stagedDirectory))
        {
            if (Guid.TryParseExact(Path.GetFileName(stagedDirectoryPath), "N", out var journalId)
                && activeManifestIds.Contains(journalId))
            {
                continue;
            }

            if (JsonColdStoreFileSystem.IsReparsePoint(stagedDirectoryPath))
                continue;

            JsonColdStoreSafeFiles.DeleteFolder(_options.RootDirectory, stagedDirectoryPath, recursive: true);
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
        return JsonColdStoreFileSystem.FileExists(stagedPath);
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
        return _protectManifests || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(
                json,
                _options,
                JsonColdStoreFilePath.Of(GetPendingManifestPathSegments(manifest.ManifestId)))
            : json;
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
                var found = JsonColdStoreFileSystem.TryGetAttributes(directory);
                if (found is null)
                    return false;

                attributes = found.Value;
            }
            catch (IOException exception)
            {
                throw new JsonColdStoreUnsafePathException(
                    $"The JSONColdStore transaction recovery directory cannot be safely inspected: {exception.Message}",
                    exception);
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

    /// <summary>The path under the name made of the key, as a store that is not encrypted has it.</summary>
    internal static string[] GetRecordPathSegments(string entityName, string recordId, bool envelope) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "records",
        JsonColdStoreNameEncoder.EncodeRecordName(recordId) + JsonColdStoreRecordFiles.GetExtension(envelope),
    ];

    private JsonColdStoreRecordNames Names(string entityName, JsonColdStoreJournalBatch? batch = null) =>
        JsonColdStoreRecordNames.ForEntity(_options, entityName, batch);

    private static string[] RecordPath(JsonColdStoreRecordNames names, string recordId, bool envelope) =>
    [
        "entities",
        names.Folder,
        "records",
        names.Name(recordId) + JsonColdStoreRecordFiles.GetExtension(envelope),
    ];

    /// <summary>Candidate record paths in read order: each name a lookup tries, as .json then .jcs.</summary>
    private static IEnumerable<string[]> GetRecordPathCandidates(JsonColdStoreRecordNames names, string recordId)
    {
        foreach (var name in names.LookupNames(recordId))
        {
            yield return ["entities", names.Folder, "records", name + JsonColdStoreRecordFiles.PlainExtension];
            yield return ["entities", names.Folder, "records", name + JsonColdStoreRecordFiles.EnvelopeExtension];
        }
    }

    private string[] ResolveRecordPathSegments(string entityName, string recordId)
    {
        string[]? fallback = null;
        foreach (var segments in GetRecordPathCandidates(Names(entityName, Overlay), recordId))
        {
            fallback = segments;
            if (Overlay is not null && Overlay.TryGet(segments, out var staged))
            {
                if (staged is not null)
                    return segments;

                continue;
            }

            var path = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. segments]);
            if (JsonColdStoreFileSystem.FileExists(path))
                return segments;
        }

        return fallback!;
    }

    /// <summary>
    /// Removes every other file that holds the same record (the other extension, and the readable
    /// or encoded spelling of the name) so that a record id never exists twice.
    /// </summary>
    private void DeleteAlternateRecordFile(IReadOnlyList<string> targetPathSegments)
    {
        if (!JsonColdStoreRecordFiles.IsRecordPathSegments(targetPathSegments))
            return;

        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. targetPathSegments]);
        var names = JsonColdStoreRecordNames.ForDirectory(_options, Path.GetDirectoryName(targetPath)!);
        foreach (var sibling in JsonColdStoreRecordFiles.GetSiblingPaths(targetPath, names))
            DeleteFileIfExists(sibling);
    }

    internal static string[] GetPendingManifestPathSegments(Guid manifestId) =>
    [
        "_transactions",
        "pending",
        manifestId.ToString("N") + ".json",
    ];

    internal static string[] GetStagedWritePathSegments(Guid manifestId, bool envelope) =>
    [
        "_transactions",
        "staged",
        manifestId.ToString("N") + JsonColdStoreRecordFiles.GetExtension(envelope),
    ];

    private void DeleteIfExists(IEnumerable<string> pathSegments)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. pathSegments]);

        DeleteFileIfExists(path);
    }

    /// <summary>
    /// Keeps a save that can't be finished: its staged files first, then its manifest, so that a
    /// kill in between loses nothing and the next run finishes the move.
    /// </summary>
    private Task SetAsideAsync(string manifestPath, CancellationToken cancellationToken)
    {
        return ExecuteReplayAsync(
            _ =>
            {
                SetAside(manifestPath);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    private void SetAside(string manifestPath)
    {
        var failedDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options,
            "_transactions",
            "failed");
        var id = Path.GetFileNameWithoutExtension(manifestPath);
        var keptDirectory = Path.Combine(failedDirectory, id);

        if (RecoveryDirectoryExistsAndIsSafe("_transactions", "staged"))
        {
            var stagedDirectory = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                "_transactions",
                "staged");
            var stagedForSave = Path.Combine(stagedDirectory, id);
            if (JsonColdStoreFileSystem.DirectoryExists(stagedForSave) && !JsonColdStoreFileSystem.IsReparsePoint(stagedForSave))
            {
                JsonColdStoreSafeFiles.Move(_options.RootDirectory, stagedForSave, keptDirectory, overwrite: false);
            }

            // An old per-record manifest has one staged file named after it.
            foreach (var stagedFile in Directory.EnumerateFiles(stagedDirectory)
                         .Where(file => string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.Ordinal))
                         .Where(file => !JsonColdStoreFileSystem.IsReparsePoint(file)))
            {
                JsonColdStoreSafeFiles.CreateFolder(_options.RootDirectory, keptDirectory);
                JsonColdStoreSafeFiles.Move(
                    _options.RootDirectory,
                    stagedFile,
                    Path.Combine(keptDirectory, Path.GetFileName(stagedFile)),
                    overwrite: true);
            }
        }

        var failedPath = Path.Combine(failedDirectory, Path.GetFileName(manifestPath));
        JsonColdStoreSafeFiles.Move(_options.RootDirectory, manifestPath, failedPath, overwrite: true);
    }

    /// <summary>
    /// Moves a file that a repair found damaged into <c>_quarantine/&lt;folder&gt;/&lt;entity folder&gt;</c>. Returns its new path.
    /// </summary>
    // With a batch the move is staged into it; without one the file is moved at once.
    private string? MoveRecordToQuarantine(
        string entitiesDirectory,
        string recordPath,
        string folder,
        JsonColdStoreJournalBatch? batch = null)
    {
        if (!_allowStorageMutations)
            return null;

        if (!JsonColdStoreFileSystem.FileExists(recordPath))
            return null;

        // The entity's folder is the first part of the path below entities/: the file's name alone does not say whose it is.
        var entityFolder = Path.GetRelativePath(entitiesDirectory, recordPath)
            .Split(Path.DirectorySeparatorChar)[0];
        if (string.IsNullOrEmpty(entityFolder) || entityFolder == Path.GetFileName(recordPath))
            entityFolder = "_none";

        var keptDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options,
            "_quarantine",
            folder,
            entityFolder);

        var quarantinedAt = DateTimeOffset.UtcNow;
        var keptPath = GetQuarantinePath(keptDirectory, recordPath, quarantinedAt);
        if (batch is null)
        {
            JsonColdStoreSafeFiles.Move(_options.RootDirectory, recordPath, keptPath, overwrite: false);
            JsonColdStoreSafeFiles.SetLastWriteTimeUtc(_options.RootDirectory, keptPath, quarantinedAt.UtcDateTime);
        }
        else
        {
            var root = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
            batch.Stage(
                Path.GetRelativePath(root, keptPath).Split(Path.DirectorySeparatorChar),
                JsonColdStoreSafeFiles.ReadAllBytes(_options.RootDirectory, recordPath));
            batch.Delete(Path.GetRelativePath(root, recordPath).Split(Path.DirectorySeparatorChar));
        }
        return keptPath;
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
        JsonColdStoreAtomicFileWriter.Write(
            _options.RootDirectory,
            notePath,
            System.Text.Encoding.UTF8.GetBytes(
                Path.GetRelativePath(Path.GetFullPath(_options.DatabaseDirectory), recordPath)
                    .Replace(Path.DirectorySeparatorChar, '/')));
        return Path.Combine(quarantineDirectory, shortName + Path.GetExtension(fileName));
    }

    // Lenient on purpose: pruning only ever deletes expired files after the move that matters has been done.
    // A folder or file that can't be looked at is left alone and the next prune tries again.
    private void PruneExpiredQuarantineFiles(string quarantineDirectory)
    {
        try
        {
            PruneExpiredQuarantineFilesCore(quarantineDirectory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void PruneExpiredQuarantineFilesCore(string quarantineDirectory)
    {
        if (_options.Quarantine.Retention < TimeSpan.Zero
            || !JsonColdStoreFileSystem.DirectoryExists(quarantineDirectory)
            || JsonColdStoreFileSystem.IsReparsePoint(quarantineDirectory)
            || JsonColdStoreFileSystem.IsReparsePoint(Path.GetDirectoryName(quarantineDirectory)!))
            return;

        var cutoff = DateTimeOffset.UtcNow.Subtract(_options.Quarantine.Retention).UtcDateTime;
        // 0.2.0 wrote the files flat; from 0.2.1 they are in one folder per entity.
        var files = Directory.EnumerateFiles(quarantineDirectory)
            .Concat(Directory.EnumerateDirectories(quarantineDirectory)
                .Where(directory => !JsonColdStoreFileSystem.IsReparsePoint(directory))
                .SelectMany(directory => Directory.EnumerateFiles(directory)));
        foreach (var file in files.Where(JsonColdStoreRecordFiles.IsRecordFileName).ToArray())
        {
            try
            {
                // A link is an error here, and stays.
                if (JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, file) < cutoff)
                {
                    JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, file);
                    JsonColdStoreSafeFiles.DeleteFile(
                        _options.RootDirectory,
                        Path.ChangeExtension(file, QuarantineNoteExtension));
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
        if (JsonColdStoreFileSystem.FileOrLinkExists(path))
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

    internal static JsonColdStoreWriteManifest CreateStagedWrite(
        string[] targetPathSegments,
        int payloadLength,
        bool envelope)
    {
        if (payloadLength < 0)
            throw new ArgumentOutOfRangeException(nameof(payloadLength), "Payload length cannot be negative.");

        var manifestId = Guid.NewGuid();
        return new JsonColdStoreWriteManifest(
            manifestId,
            DateTimeOffset.UtcNow,
            targetPathSegments,
            payloadLength,
            JsonColdStoreRecordStore.GetStagedWritePathSegments(manifestId, envelope),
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

/// <summary>
/// A current record. <paramref name="PlainFilePath"/> is set when the record was read from
/// a plain text file, so later conversion errors can name that file. <paramref name="EnvelopeFilePath"/>
/// is set when it was read from an envelope: a plain file that was encrypted as it was can still
/// hold hand-written or broken text, which the plain reader then reports by file name.
/// </summary>
internal sealed record JsonColdStoreRecord(
    string RecordId,
    byte[] Payload,
    string? PlainFilePath = null,
    string? EnvelopeFilePath = null,
    string? FileHash = null);

internal sealed record JsonColdStoreStartupValidationResult(int VerifiedRecords);

internal sealed record JsonColdStoreRecordRepairResult(
    int VerifiedRecords,
    int QuarantinedRecords)
{
    internal IReadOnlyList<JsonColdStoreQuarantinedFile> MovedFiles { get; init; } = [];

    internal IReadOnlyList<string> WithoutChecksum { get; init; } = [];
}

internal enum JsonColdStoreManifestOperation
{
    Write,
    Delete,
}
