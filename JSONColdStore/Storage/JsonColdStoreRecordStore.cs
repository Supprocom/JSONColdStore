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
    /// Adds a record write to a journal batch: the new record file, plus the removal of the same
    /// record under any other name or extension. Returns the SHA-256 of the file's bytes.
    /// </summary>
    internal string StageRecordWrite(
        JsonColdStoreJournalBatch batch,
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json)
    {
        ArgumentNullException.ThrowIfNull(batch);
        RequireStorageMutations();

        var envelope = JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions);
        var recordPath = GetRecordPathSegments(entityName, recordId, envelope);
        var payload = envelope
            ? JsonColdStorePayloadCodec.Encode(utf8Json.Span, _writeOptions)
            : JsonColdStorePlainRecord.Format(utf8Json.Span);
        batch.Stage(recordPath, payload);
        StageSiblingDeletes(batch, recordPath);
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

        var recordPath = GetRecordPathSegments(
            entityName,
            recordId,
            JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions));
        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        if (File.Exists(targetPath) || batch.TryGet(recordPath, out _))
            batch.Delete(recordPath);

        StageSiblingDeletes(batch, recordPath);
    }

    /// <summary>Adds the removal of a file given by its full path to a batch when the file exists.</summary>
    internal void StageDeleteIfExists(JsonColdStoreJournalBatch batch, string? absolutePath)
    {
        if (absolutePath is null || !File.Exists(absolutePath))
            return;

        var root = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
        batch.Delete(Path.GetRelativePath(root, absolutePath).Split(Path.DirectorySeparatorChar));
    }

    private void StageSiblingDeletes(JsonColdStoreJournalBatch batch, string[] recordPath)
    {
        var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. recordPath]);
        foreach (var sibling in JsonColdStoreRecordFiles.GetSiblingPaths(targetPath))
            StageDeleteIfExists(batch, sibling);
    }

    internal async Task WriteRecordAsync(
        string entityName,
        string recordId,
        ReadOnlyMemory<byte> utf8Json,
        CancellationToken cancellationToken = default)
    {
        RequireStorageMutations();

        var envelope = JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions);
        var recordPath = GetRecordPathSegments(entityName, recordId, envelope);
        var payload = envelope
            ? JsonColdStorePayloadCodec.Encode(utf8Json.Span, _writeOptions)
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

        var recordPath = GetRecordPathSegments(
            entityName,
            recordId,
            JsonColdStoreRecordFiles.UsesEnvelope(_writeOptions));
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
        var payload = await JsonColdStoreAtomicFileWriter.ReadAsync(
            _options,
            recordPath,
            cancellationToken);

        return DecodeRecordFile(recordId, activeRecordPath, payload, _options);
    }

    internal bool RecordExists(
        string entityName,
        string recordId,
        JsonColdStoreJournalBatch? batch = null)
    {
        foreach (var segments in GetRecordPathCandidates(entityName, recordId))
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

            if (File.Exists(path))
                return true;
        }

        return false;
    }

    internal bool EntityHasRecords(string entityName)
    {
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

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
        var recordsDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

        if (!CurrentRecordsDirectoryExistsAndIsSafe(recordsDirectory))
            yield break;

        foreach (var recordPath in JsonColdStoreRecordFiles.Enumerate(recordsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = DecodeCurrentRecordId(recordPath);
            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            yield return DecodeRecordFile(recordId, recordPath, payload, _options);
        }
    }

    private static bool CurrentRecordsDirectoryExistsAndIsSafe(string recordsDirectory)
    {
        if (!Directory.Exists(recordsDirectory))
            return false;

        if (JsonColdStoreDirectoryWalker.IsReparsePoint(recordsDirectory))
        {
            throw new JsonColdStoreUnsafePathException(
                "The JSONColdStore current records directory cannot be a reparse point.");
        }

        return true;
    }

    internal async Task<JsonColdStoreStartupValidationResult> VerifyAllRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        var entitiesDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            "entities");

        if (!Directory.Exists(entitiesDirectory))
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

        foreach (var recordPath in EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = DecodeCurrentRecordId(recordPath);
            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            _ = DecodeRecordFile(string.Empty, recordPath, payload, verificationOptions);

            verifiedRecords++;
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
        var quarantinedRecords = 0;
        var recordPaths = EnumerateCurrentRecordPathsForMaintenance(entitiesDirectory)
            .ToArray();

        foreach (var recordPath in recordPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(recordPath))
                continue;

            if (!TryDecodeCurrentRecordIdForRepair(recordPath))
            {
                quarantinedRecords++;
                continue;
            }

            var payload = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, recordPath, cancellationToken);
            try
            {
                _ = DecodeRecordFile(string.Empty, recordPath, payload, repairOptions, quarantine: false);
                verifiedRecords++;
            }
            catch (InvalidDataException) when (JsonColdStoreRecordFiles.IsPlainPath(recordPath)
                && !JsonColdStorePayloadCodec.IsEnvelope(payload))
            {
                // A plain file that does not parse is left in place for its owner to fix.
            }
            catch (InvalidDataException)
            {
                QuarantineRecordPath(recordPath);
                quarantinedRecords++;
            }
        }

        return new JsonColdStoreRecordRepairResult(verifiedRecords, quarantinedRecords);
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

    private string DecodeCurrentRecordId(string recordPath)
    {
        try
        {
            ValidateCurrentRecordPathShape(recordPath);
            return JsonColdStoreNameEncoder.DecodeRecordName(
                Path.GetFileNameWithoutExtension(recordPath));
        }
        catch (InvalidDataException ex)
        {
            if (JsonColdStoreRecordFiles.IsPlainPath(recordPath))
            {
                throw new InvalidDataException(
                    $"Record file '{recordPath}': the file name is not a valid record name. {ex.Message}",
                    ex);
            }

            QuarantineRecordPath(recordPath);
            throw;
        }
    }

    /// <summary>
    /// Turns a record file's bytes into the entity JSON. The content decides the decoder:
    /// an envelope is decoded and a corrupt one is quarantined, anything else is read as
    /// plain JSON text and a file that does not parse stays where it is.
    /// </summary>
    private JsonColdStoreRecord DecodeRecordFile(
        string recordId,
        string recordPath,
        byte[] fileBytes,
        JsonColdStoreOptions options,
        bool quarantine = true)
    {
        if (JsonColdStorePayloadCodec.IsEnvelope(fileBytes))
        {
            try
            {
                return new JsonColdStoreRecord(recordId, JsonColdStorePayloadCodec.Decode(fileBytes, options));
            }
            catch (InvalidDataException)
            {
                if (quarantine)
                    QuarantineRecordPath(recordPath);
                throw;
            }
        }

        if (options.Encryption?.RequireEncryptedStore == true)
            throw new InvalidOperationException("The store requires encrypted payloads.");

        try
        {
            return new JsonColdStoreRecord(
                recordId,
                JsonColdStorePlainRecord.Read(fileBytes, recordPath),
                recordPath);
        }
        catch (InvalidDataException) when (!JsonColdStoreRecordFiles.IsPlainPath(recordPath))
        {
            // A .jcs file promises an envelope, so content that is neither one nor JSON is corrupt.
            if (quarantine)
                QuarantineRecordPath(recordPath);
            throw;
        }
    }

    private bool TryDecodeCurrentRecordIdForRepair(string recordPath)
    {
        try
        {
            ValidateCurrentRecordPathShape(recordPath);
            _ = JsonColdStoreNameEncoder.DecodeRecordName(
                Path.GetFileNameWithoutExtension(recordPath));
            return true;
        }
        catch (InvalidDataException)
        {
            QuarantineRecordPath(recordPath);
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
                var manifestJson = _protectManifests
                    ? JsonColdStorePayloadCodec.Decode(manifestBytes, _options)
                    : manifestBytes;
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
                failed++;
                continue;
            }

            if (journal is not null)
            {
                try
                {
                    await Journal.ReplayAsync(journal, cancellationToken);
                }
                catch (InvalidDataException)
                {
                    await SetAsideAsync(manifestPath, cancellationToken);
                    await _eventLog.AppendAsync(
                        "manifest.failed",
                        manifestId: journal.JournalId,
                        detail: "unsupported-operation",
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
                            File.Delete(manifestPath);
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

                case JsonColdStoreManifestOperation.Write when File.Exists(targetPath):
                    await ExecuteReplayAsync(
                        _ =>
                        {
                            DeleteStagedIfExists(manifest);
                            DeleteAlternateRecordFile(manifest.TargetPathSegments);
                            File.Delete(manifestPath);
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
            throw new InvalidDataException(
                $"{failed} save(s) that already counted can't be finished, because their description is damaged. "
                + $"Their files were kept in '{Path.Combine(_options.DatabaseDirectory, "_transactions", "failed")}'. "
                + "Records of such a save can be old or new. The next start works again; "
                + "check the records, then delete that folder to end this warning.");
        }

        return new JsonColdStoreRecoveryResult(completed, failed, deletedOrphanedStagedWrites);
    }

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
            throw new InvalidDataException("The manifest lacks a field a replay needs.");
    }

    private static bool IsPath(string[]? segments) =>
        segments is { Length: > 0 } && segments.All(segment => !string.IsNullOrEmpty(segment));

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

            if (JsonColdStoreDirectoryWalker.IsReparsePoint(stagedPath))
                continue;

            File.Delete(stagedPath);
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

            if (JsonColdStoreDirectoryWalker.IsReparsePoint(stagedDirectoryPath))
                continue;

            Directory.Delete(stagedDirectoryPath, recursive: true);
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

        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            stagedPath,
            "The staged payload cannot be a reparse point.");
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            targetPath,
            "The target record cannot be a reparse point.");

        CreateSafeTargetDirectory(manifest.TargetPathSegments);
        File.Move(stagedPath, targetPath, overwrite: true);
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
        return _protectManifests
            ? JsonColdStorePayloadCodec.Encode(json, _options)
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
            JsonColdStoreDirectoryGuard.CreateDirectory(_options.DatabaseDirectory);
            return;
        }

        JsonColdStoreDirectoryGuard.CreateDirectory(
            _options.DatabaseDirectory,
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

    internal static string[] GetRecordPathSegments(string entityName, string recordId, bool envelope) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "records",
        JsonColdStoreNameEncoder.EncodeRecordName(recordId) + JsonColdStoreRecordFiles.GetExtension(envelope),
    ];

    /// <summary>
    /// Candidate record paths in read order: the readable name first (when the id has one), then the
    /// encoded name, each as .json then .jcs.
    /// </summary>
    private static IEnumerable<string[]> GetRecordPathCandidates(string entityName, string recordId)
    {
        var entityDirectory = JsonColdStoreNameEncoder.EncodePathSegment(entityName);
        var names = new List<string>(2);
        if (JsonColdStoreNameEncoder.TryGetReadableRecordName(recordId) is { } readable)
            names.Add(readable);

        names.Add(JsonColdStoreNameEncoder.EncodePathSegment(recordId));
        foreach (var name in names)
        {
            yield return ["entities", entityDirectory, "records", name + JsonColdStoreRecordFiles.PlainExtension];
            yield return ["entities", entityDirectory, "records", name + JsonColdStoreRecordFiles.EnvelopeExtension];
        }
    }

    private string[] ResolveRecordPathSegments(string entityName, string recordId)
    {
        string[]? fallback = null;
        foreach (var segments in GetRecordPathCandidates(entityName, recordId))
        {
            fallback = segments;
            var path = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. segments]);
            if (File.Exists(path))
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
        foreach (var sibling in JsonColdStoreRecordFiles.GetSiblingPaths(targetPath))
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
            _options.DatabaseDirectory,
            "_transactions",
            "failed");
        var id = Path.GetFileNameWithoutExtension(manifestPath);
        var keptDirectory = Path.Combine(failedDirectory, id);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            keptDirectory,
            "The failed manifest target cannot be a reparse point.");

        if (RecoveryDirectoryExistsAndIsSafe("_transactions", "staged"))
        {
            var stagedDirectory = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                "_transactions",
                "staged");
            var stagedForSave = Path.Combine(stagedDirectory, id);
            if (Directory.Exists(stagedForSave) && !JsonColdStoreDirectoryWalker.IsReparsePoint(stagedForSave))
            {
                Directory.Move(stagedForSave, keptDirectory);
            }

            // An old per-record manifest has one staged file named after it.
            foreach (var stagedFile in Directory.EnumerateFiles(stagedDirectory)
                         .Where(file => string.Equals(Path.GetFileNameWithoutExtension(file), id, StringComparison.Ordinal))
                         .Where(file => !JsonColdStoreDirectoryWalker.IsReparsePoint(file)))
            {
                _ = Directory.CreateDirectory(keptDirectory);
                File.Move(stagedFile, Path.Combine(keptDirectory, Path.GetFileName(stagedFile)), overwrite: true);
            }
        }

        var failedPath = Path.Combine(failedDirectory, Path.GetFileName(manifestPath));
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            failedPath,
            "The failed manifest target cannot be a reparse point.");
        File.Move(manifestPath, failedPath, overwrite: true);
    }

    private void QuarantineRecordPath(string recordPath)
    {
        if (!_allowStorageMutations)
            return;

        if (!File.Exists(recordPath))
            return;

        var quarantineDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(
            _options.DatabaseDirectory,
            "_quarantine",
            "records");

        var quarantinedAt = DateTimeOffset.UtcNow;
        var quarantineFileName =
            quarantinedAt.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N")
            + "-"
            + Path.GetFileName(recordPath);
        var quarantinePath = Path.Combine(quarantineDirectory, quarantineFileName);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            quarantinePath,
            "The quarantine target cannot be a reparse point.");
        File.Move(recordPath, quarantinePath, overwrite: false);
        File.SetLastWriteTimeUtc(quarantinePath, quarantinedAt.UtcDateTime);
        PruneExpiredQuarantineFiles(quarantineDirectory);
    }

    private void PruneExpiredQuarantineFiles(string quarantineDirectory)
    {
        if (_options.Quarantine.Retention < TimeSpan.Zero)
            return;

        var cutoff = DateTimeOffset.UtcNow.Subtract(_options.Quarantine.Retention).UtcDateTime;
        foreach (var file in Directory.EnumerateFiles(quarantineDirectory).Where(JsonColdStoreRecordFiles.IsRecordFileName))
        {
            try
            {
                if (JsonColdStoreDirectoryWalker.IsReparsePoint(file))
                    continue;

                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void DeleteFileIfExists(string path)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            path,
            "The JSONColdStore delete target cannot be a reparse point.");

        if (File.Exists(path))
            File.Delete(path);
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
/// a plain text file, so later conversion errors can name that file.
/// </summary>
internal sealed record JsonColdStoreRecord(string RecordId, byte[] Payload, string? PlainFilePath = null);

internal sealed record JsonColdStoreStartupValidationResult(int VerifiedRecords);

internal sealed record JsonColdStoreRecordRepairResult(
    int VerifiedRecords,
    int QuarantinedRecords);

internal enum JsonColdStoreManifestOperation
{
    Write,
    Delete,
}
