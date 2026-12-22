using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The files one save will change, held in memory until the journal writes them. A staged file
/// replaces its target, a deleted target is removed; asking the batch for a path returns what
/// the store will hold there once the save is applied, so later steps of the same save read
/// the earlier ones.
/// </summary>
internal sealed class JsonColdStoreJournalBatch
{
    // Immutable, so that the copy a save stages into costs nothing and shares all it doesn't change.
    private ImmutableDictionary<string, int> _positions = ImmutableDictionary<string, int>.Empty;
    private ImmutableList<JsonColdStoreJournalPlannedFile> _files = [];
    private ImmutableDictionary<string, IJsonColdStoreBatchDocument> _documents =
        ImmutableDictionary<string, IJsonColdStoreBatchDocument>.Empty;
    // Per entity folder, the names of the records this batch writes or has written.
    private ImmutableDictionary<string, ImmutableHashSet<string>> _recordNames =
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;
    // The same names without case, for folders that ignore it.
    private ImmutableDictionary<string, ImmutableHashSet<string>> _recordNamesIgnoringCase =
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;
    // Held documents that are written after every other change.
    private ImmutableSortedDictionary<string, (string[] Target, IJsonColdStoreBatchDocument Document)> _trailing =
        ImmutableSortedDictionary.Create<string, (string[] Target, IJsonColdStoreBatchDocument Document)>(
            StringComparer.Ordinal);

    /// <summary>
    /// With <paramref name="keepsDocuments"/>, as for a transaction, the hash and index documents are held parsed
    /// until the commit instead of being written into the batch at every change.
    /// </summary>
    internal JsonColdStoreJournalBatch(bool keepsDocuments = false) => KeepsDocuments = keepsDocuments;

    internal bool KeepsDocuments { get; }

    /// <summary>
    /// In a transaction's batch: a save of this batch has brought the store's files in line with the model, so
    /// later saves don't read <c>_model.json</c> again. The writer lock is held, so nobody else changes it.
    /// </summary>
    internal bool ModelCatalogInLine { get; set; }

    internal bool IsEmpty => _files.Count == 0 && _trailing.Count == 0;

    /// <summary>Rises with every change: what was read through the batch holds while it stays.</summary>
    internal long Version { get; private set; }

    /// <summary>The changes in the order they were first made. A held document's content is empty until <see cref="Materialize"/>.</summary>
    internal IReadOnlyList<JsonColdStoreJournalPlannedFile> Files => _files;

    internal void StageDocument(string[] target, IJsonColdStoreBatchDocument document)
    {
        Set(target, []);
        _documents = _documents.SetItem(Key(target), document);
    }

    /// <summary>A held document that is written after every other change.</summary>
    internal void StageTrailingDocument(string[] target, IJsonColdStoreBatchDocument document)
    {
        _trailing = _trailing.SetItem(Key(target), (target, document));
        Version++;
    }

    internal IJsonColdStoreBatchDocument? FindDocument(IReadOnlyList<string> target)
    {
        if (_documents.IsEmpty && _trailing.IsEmpty)
            return null;

        var key = Key(target);
        return _trailing.TryGetValue(key, out var trailing) ? trailing.Document : _documents.GetValueOrDefault(key);
    }

    /// <summary>Writes every held document into its place in the batch.</summary>
    internal void Materialize()
    {
        foreach (var (key, document) in _documents)
        {
            var position = _positions[key];
            _files = _files.SetItem(position, _files[position] with { Content = document.ToFileBytes(_files[position].Target) });
        }

        _documents = _documents.Clear();
        foreach (var (target, document) in _trailing.Values.ToArray())
            Set(target, document.ToFileBytes(target));

        _trailing = _trailing.Clear();
    }

    internal void Stage(string[] target, byte[] content, DateTime? lastWriteTimeUtc = null) =>
        Set(target, content, lastWriteTimeUtc);

    internal void Delete(string[] target) => Set(target, null);

    internal void Clear()
    {
        _positions = _positions.Clear();
        _files = _files.Clear();
        _documents = _documents.Clear();
        _recordNames = _recordNames.Clear();
        _recordNamesIgnoringCase = _recordNamesIgnoringCase.Clear();
        ModelCatalogInLine = false;
        _trailing = _trailing.Clear();
        Version++;
    }

    /// <summary>A batch with the same changes, to stage a save into: kept only if the whole save succeeds.</summary>
    internal JsonColdStoreJournalBatch Clone()
    {
        return new JsonColdStoreJournalBatch(KeepsDocuments)
        {
            _positions = _positions,
            _files = _files,
            _documents = _documents,
            _trailing = _trailing,
            _recordNames = _recordNames,
            _recordNamesIgnoringCase = _recordNamesIgnoringCase,
            ModelCatalogInLine = ModelCatalogInLine,
            Version = Version,
        };
    }

    /// <summary>
    /// Whether the batch holds a change for the path. <paramref name="content"/> is null when the
    /// change is a delete.
    /// </summary>
    internal bool TryGet(IReadOnlyList<string> target, out byte[]? content)
    {
        if (_trailing.Count > 0 && _trailing.TryGetValue(Key(target), out var trailing))
        {
            content = trailing.Document.ToFileBytes(trailing.Target);
            return true;
        }

        if (_positions.TryGetValue(Key(target), out var position))
        {
            content = _documents.TryGetValue(Key(target), out var document)
                ? document.ToFileBytes(_files[position].Target)
                : _files[position].Content;
            return true;
        }

        content = null;
        return false;
    }

    internal IEnumerable<string> RecordNames(string entityFolder) =>
        _recordNames.GetValueOrDefault(entityFolder) ?? Enumerable.Empty<string>();

    internal bool HoldsRecordNameIgnoringCase(string entityFolder, string name) =>
        _recordNamesIgnoringCase.GetValueOrDefault(entityFolder)?.Contains(name) == true;

    private void Set(string[] target, byte[]? content, DateTime? lastWriteTimeUtc = null)
    {
        // Every step of every save passes here before anything is written. A name the file system can't hold
        // would be found only after the save counted, and the save could then never be finished.
        if (!JsonColdStoreNameEncoder.FitsFileNames(target))
        {
            throw new InvalidOperationException(
                $"The save would need a file or folder name longer than {JsonColdStoreNameEncoder.MaxFileNameLength} bytes "
                + "(a key, or the name of an entity or index, is too long). Nothing was changed.");
        }

        // A delete leaves the name listed: whoever reads the list asks for the record anyway.
        if (content is not null && target.Length == 4 && target[0] == "entities" && target[2] == "records")
        {
            var name = Path.GetFileNameWithoutExtension(target[3]);
            var names = _recordNames.GetValueOrDefault(target[1]) ?? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
            _recordNames = _recordNames.SetItem(target[1], names.Add(name));
            var caseless = _recordNamesIgnoringCase.GetValueOrDefault(target[1])
                ?? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
            _recordNamesIgnoringCase = _recordNamesIgnoringCase.SetItem(target[1], caseless.Add(name));
        }

        Version++;
        var key = Key(target);
        _documents = _documents.Remove(key);
        _trailing = _trailing.Remove(key);
        var file = new JsonColdStoreJournalPlannedFile(target, content, lastWriteTimeUtc);
        if (_positions.TryGetValue(key, out var position))
        {
            _files = _files.SetItem(position, file);
            return;
        }

        _positions = _positions.Add(key, _files.Count);
        _files = _files.Add(file);
    }

    private static string Key(IReadOnlyList<string> target) => string.Join('/', target);
}

internal sealed record JsonColdStoreJournalPlannedFile(string[] Target, byte[]? Content, DateTime? LastWriteTimeUtc = null);

/// <summary>A journal entry whose manifest is on disk: the save is decided but not yet published.</summary>
internal sealed record JsonColdStoreJournalEntry(
    Guid JournalId,
    JsonColdStoreJournalManifest Manifest);

internal sealed record JsonColdStoreJournalManifest(
    Guid JournalId,
    DateTimeOffset CreatedAt,
    JsonColdStoreJournalOperation[] Operations);

/// <summary>
/// One step of a journal entry: <c>publish</c> renames the staged file over the target,
/// <c>delete</c> removes the target.
/// </summary>
internal sealed record JsonColdStoreJournalOperation(
    string Action,
    string[] Target,
    string[]? Staged = null,
    string? Sha256 = null);

/// <summary>
/// A pending save whose content is gone: for a step, the staged file is missing or damaged and the target doesn't hold what
/// the save meant to write. <see cref="InPlaceSteps"/> counts the steps that are already in place.
/// </summary>
internal sealed class JsonColdStoreJournalContentMissingException(string message, int inPlaceSteps)
    : Exception(message)
{
    internal int InPlaceSteps { get; } = inPlaceSteps;

    internal IReadOnlyList<string> Done { get; init; } = [];

    internal IReadOnlyList<string> Missing { get; init; } = [];

    internal IReadOnlyList<string> NotApplied { get; init; } = [];
}

/// <summary>
/// Applies a batch of file changes as one unit. The new files are written to
/// <c>_transactions/staged/&lt;id&gt;/</c> and one manifest in <c>_transactions/pending/</c> lists
/// every step; the manifest appearing is the commit point. Before it, a crash leaves only staged
/// files that recovery deletes. After it, recovery replays the manifest, so the store ends up with
/// every change or with none of them. Each step can be repeated without harm.
/// </summary>
internal sealed class JsonColdStoreJournal
{
    internal const string PublishAction = "publish";
    internal const string DeleteAction = "delete";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly bool _protectManifests;
    private readonly JsonColdStoreEventLog _eventLog;
    private Exception? _unfinished;

    internal JsonColdStoreJournal(JsonColdStoreOptions options, bool protectManifests)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protectManifests = protectManifests;
        _eventLog = new JsonColdStoreEventLog(options, protectManifests);
    }

    /// <summary>
    /// Why the last save of this session counted but isn't in place yet, or null. Its manifest stays in
    /// <c>pending/</c>; the next access to the store finishes it.
    /// </summary>
    internal Exception? Unfinished => _unfinished;

    /// <summary>
    /// For an operation that is not a user's save (a conversion, a rebuild, a repair): its result would claim
    /// something that isn't so while a commit is not in place, so it throws the reason instead of going on.
    /// </summary>
    internal void ThrowIfUnfinished()
    {
        if (_unfinished is { } unfinished)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(unfinished).Throw();
    }

    /// <summary>
    /// Stages, commits and publishes the batch, then empties it. Once the manifest is written the save
    /// counted: a failure to put its files in place is kept in <see cref="Unfinished"/>, not thrown, and
    /// the token is no longer looked at.
    /// </summary>
    internal async Task CommitAsync(
        JsonColdStoreJournalBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.IsEmpty)
            return;

        if (_unfinished is not null)
        {
            throw new IOException(
                "An earlier save in this session counted but isn't finished yet: "
                + _unfinished.Message
                + " This save was not made. The next access to the store finishes the earlier one.",
                _unfinished);
        }

        // Another journal of the session can have left one, as for a counter: replayed after this save, it would
        // put its older _heads.json over this save's.
        if (JsonColdStoreCommitSequence.HasPendingManifest(_options))
        {
            throw new IOException(
                "An earlier save counted but isn't finished yet. This save was not made. "
                + "The next access to the store finishes the earlier one.");
        }

        var entry = await StageAsync(batch, cancellationToken).ConfigureAwait(false);
        batch.Clear();

        // The manifest is the commit point: the save is decided, so a cancellation after it must not
        // stop the publish and report a failure for a save that counts. A failure of the publish itself
        // is kept in _unfinished and reported by the next write.
        try
        {
            await PublishAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _unfinished = exception;
        }
    }

    /// <summary>
    /// Writes the staged files and then the manifest. When this returns the save is committed;
    /// when it throws, nothing of the save is visible and its staged files are removed.
    /// </summary>
    internal async Task<JsonColdStoreJournalEntry> StageAsync(
        JsonColdStoreJournalBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        // Every file now has its final bytes and nothing is on disk yet: what is derived from those bytes, as
        // _heads.json, is staged into the batch here.
        batch.Materialize();
        await StageCurrentFormatAsync(batch, cancellationToken).ConfigureAwait(false);
        JsonColdStoreHeads.AddTo(_options, batch);

        var journalId = Guid.NewGuid();
        var operations = new List<JsonColdStoreJournalOperation>(batch.Files.Count);
        var staged = 0;
        try
        {
            foreach (var file in batch.Files)
            {
                _ = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. file.Target]);
                JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, file.Target);
                if (file.Content is null)
                {
                    operations.Add(new JsonColdStoreJournalOperation(DeleteAction, file.Target));
                    continue;
                }

                var stagedPath = GetStagedPathSegments(journalId, staged++);
                await JsonColdStoreAtomicFileWriter.WriteAsync(
                    _options,
                    stagedPath,
                    file.Content,
                    cancellationToken,
                    file.LastWriteTimeUtc).ConfigureAwait(false);
                operations.Add(new JsonColdStoreJournalOperation(
                    PublishAction,
                    file.Target,
                    stagedPath,
                    Convert.ToHexStringLower(SHA256.HashData(file.Content))));
            }

            var manifest = new JsonColdStoreJournalManifest(journalId, DateTimeOffset.UtcNow, [.. operations]);
            await JsonColdStoreAtomicFileWriter.WriteAsync(
                _options,
                GetManifestPathSegments(journalId),
                EncodeManifest(manifest),
                cancellationToken).ConfigureAwait(false);
            return new JsonColdStoreJournalEntry(journalId, manifest);
        }
        catch
        {
            TryDeleteStagedDirectory(journalId);
            throw;
        }
    }

    // A store of format 3 gets this release's number with its first save, in the same entry; no other file
    // changes for it.
    private async Task StageCurrentFormatAsync(JsonColdStoreJournalBatch batch, CancellationToken cancellationToken)
    {
        if (_options.Files is not { Format: JsonColdStoreFileBinding.BoundFormat, Pending: false }
            || batch.IsEmpty
            || batch.TryGet([JsonColdStoreCatalog.StoreFileName], out _))
        {
            return;
        }

        var catalog = new JsonColdStoreCatalog(_options);
        var stored = await catalog.LoadAndValidateAsync(cancellationToken).ConfigureAwait(false);
        if (stored.FileFormat == JsonColdStoreFileBinding.BoundFormat)
            batch.Stage([JsonColdStoreCatalog.StoreFileName], catalog.CreateMetadataBytes(stored));
    }

    /// <summary>Applies the entry's steps, counts the commit and removes the manifest.</summary>
    internal async Task PublishAsync(
        JsonColdStoreJournalEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await ReplayAsync(entry.Manifest, cancellationToken).ConfigureAwait(false);
        await _eventLog.AppendAsync(
            "journal.commit",
            manifestId: entry.JournalId,
            detail: entry.Manifest.Operations.Length.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs every step of a manifest again from the start. A publish whose staged file is gone was
    /// already done; a delete of a missing file is already done too.
    /// </summary>
    internal async Task ReplayAsync(
        JsonColdStoreJournalManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ThrowIfLinkInFolders(manifest);

        foreach (var operation in manifest.Operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await JsonColdStoreRetryPolicy.ExecuteAsync(
                _options.TransactionReplay,
                _ =>
                {
                    ApplyOperation(operation);
                    return Task.CompletedTask;
                },
                JsonColdStoreRecordStore.IsTransientReplayException,
                cancellationToken).ConfigureAwait(false);
        }

        await JsonColdStoreCommitSequence.IncrementAsync(_options, cancellationToken).ConfigureAwait(false);
        await JsonColdStoreRetryPolicy.ExecuteAsync(
            _options.TransactionReplay,
            _ =>
            {
                DeleteFile(GetManifestPathSegments(manifest.JournalId));
                TryDeleteStagedDirectory(manifest.JournalId);
                return Task.CompletedTask;
            },
            JsonColdStoreRecordStore.IsTransientReplayException,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a journal manifest, or returns null when the JSON is an old per-record manifest.</summary>
    internal static JsonColdStoreJournalManifest? TryReadManifest(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("operations", out _))
        {
            return null;
        }

        return document.RootElement.Deserialize<JsonColdStoreJournalManifest>(ManifestJsonOptions);
    }

    internal static string[] GetManifestPathSegments(Guid journalId) =>
        JsonColdStoreRecordStore.GetPendingManifestPathSegments(journalId);

    internal static string[] GetStagedPathSegments(Guid journalId, int index) =>
    [
        "_transactions",
        "staged",
        journalId.ToString("N"),
        index.ToString(CultureInfo.InvariantCulture) + ".json",
    ];

    /// <summary>
    /// Recovery only: looks at the whole manifest before the first step is applied. If the content of a step is gone, nothing
    /// more is applied: the exception names the files that were done, those whose content is missing, and those that were
    /// not applied, and says whether the save is partly in place.
    /// A manifest with sha256 (0.2.1): each publish step needs its staged file with that content, or a target that already
    /// holds it. A manifest of 0.2.0 has no sha256; what can be told without it: the steps run in order, so a missing staged
    /// file while an EARLIER step still has its own was never applied (lost); the staged folder is only deleted after the
    /// manifest, but a missing folder alone proves nothing (a copy that leaves out empty folders lacks it too); and a leading run
    /// of missing staged files is the normal picture after a crash, where each record step is checked against its hash in the
    /// save's hashes.json. Not detectable: the staged files of the steps that have no hash of their own (hashes.json, index files)
    /// gone while the rest was applied.
    /// </summary>
    internal void CheckBeforeReplay(JsonColdStoreJournalManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ThrowIfLinkInFolders(manifest);

        var publishes = manifest.Operations
            .Select((operation, index) => (operation, index))
            .Where(item => item.operation.Action == PublishAction && item.operation.Staged is not null)
            .Select(item => new PublishLook(item.operation, item.index))
            .ToList();
        if (publishes.Count == 0)
            return;

        foreach (var look in publishes)
        {
            look.StagedPath = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. look.Operation.Staged!]);
            look.TargetPath = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. look.Operation.Target]);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(look.StagedPath, "The staged payload cannot be a reparse point.");
            JsonColdStoreFileGuard.ThrowIfReparsePoint(look.TargetPath, "The target record cannot be a reparse point.");
            look.Name = string.Join('/', look.Operation.Target);
            look.StagedExists = JsonColdStoreFileSystem.FileExists(look.StagedPath);
        }

        var withSha = publishes.All(look => look.Operation.Sha256 is not null);
        if (withSha)
            CheckWithSha(publishes);
        else
            CheckWithoutSha(manifest, publishes);

        var missing = publishes.Where(look => look.State == PublishState.Missing).ToList();
        if (missing.Count == 0)
            return;

        var done = publishes.Where(look => look.State == PublishState.Done).Select(look => look.Name).ToList();
        var notApplied = publishes.Where(look => look.State == PublishState.NotApplied).Select(look => look.Name).ToList();
        var state = done.Count == 0
            ? "Nothing of this save is in place, so the store holds the state before it."
            : "This save is only partly in place: some records are new and some are old, and what was replaced can't be restored. "
              + (JsonColdStorePartialSaves.HasHeads(_options)
                  ? "Verify says so and names it. " + JsonColdStorePartialSaves.TakeOrRestore
                  : "Verify says so and names it, and Repair rebuilds the hashes and indexes over what is there.");
        throw new JsonColdStoreJournalContentMissingException(
            $"The save {manifest.JournalId:N} counted, but its content is gone for: {string.Join(", ", missing.Select(look => look.Name + look.Why))}. "
            + $"Done: {(done.Count == 0 ? "none" : string.Join(", ", done))}. "
            + $"Not applied: {(notApplied.Count == 0 ? "none" : string.Join(", ", notApplied))}. {state}",
            done.Count)
        {
            Done = done,
            Missing = [.. missing.Select(look => look.Name)],
            NotApplied = notApplied,
        };
    }

    // Every path of every step, before the first step is applied: nothing is read, moved, written or deleted through a link.
    private void ThrowIfLinkInFolders(JsonColdStoreJournalManifest manifest)
    {
        foreach (var operation in manifest.Operations)
        {
            JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, operation.Target);
            if (operation.Staged is not null)
                JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, operation.Staged);
        }
    }

    private void CheckWithSha(List<PublishLook> publishes)
    {
        foreach (var look in publishes)
        {
            if (look.StagedExists)
            {
                if (string.Equals(Sha256Of(look.StagedPath), look.Operation.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    look.State = PublishState.NotApplied;
                }
                else
                {
                    look.State = PublishState.Missing;
                    look.Why = " (its staged file is cut or damaged)";
                }

                continue;
            }

            look.State = JsonColdStoreFileSystem.FileExists(look.TargetPath)
                && string.Equals(Sha256Of(look.TargetPath), look.Operation.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? PublishState.Done
                    : PublishState.Missing;
        }
    }

    private void CheckWithoutSha(JsonColdStoreJournalManifest manifest, List<PublishLook> publishes)
    {
        // A missing staged FOLDER tells nothing exact: the folder is deleted after the manifest, but a store copied by a tool that
        // leaves out empty folders also lacks it after every step was applied. Then all staged files are missing, which is the
        // leading run below, and the records are checked against the save's hashes.json.
        var firstWithStaged = publishes.FindIndex(look => look.StagedExists);
        for (var i = 0; i < publishes.Count; i++)
        {
            var look = publishes[i];
            if (look.StagedExists)
            {
                look.State = PublishState.NotApplied;
                continue;
            }

            if (firstWithStaged >= 0 && i > firstWithStaged)
            {
                // Steps run in order: an earlier step still has its staged file, so this one was never applied.
                look.State = PublishState.Missing;
                look.Why = " (its staged file is gone while an earlier step's is still there)";
                continue;
            }

            // The leading run: the normal picture after a crash, these steps were applied.
            look.State = PublishState.Done;
        }

        // A record step in the leading run must hold what the save's hashes.json says. Without a hashes.json step in
        // the manifest, or for steps that have no hash of their own (hashes.json, indexes), nothing more can be told.
        foreach (var look in publishes.Where(look => look.State == PublishState.Done && IsRecordStep(look.Operation.Target)))
        {
            var hashesTarget = look.Operation.Target[..^2].Append("hashes.json").ToArray();
            var hashesLook = publishes.FirstOrDefault(other => other.Operation.Target.SequenceEqual(hashesTarget));
            var hashesPath = hashesLook?.StagedExists == true ? hashesLook.StagedPath : JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                [.. hashesTarget]);
            if (hashesLook is null || !JsonColdStoreFileSystem.FileExists(hashesPath))
                continue;

            string? expected;
            try
            {
                var bytes = JsonColdStoreFileReader.ReadAllBytesShared(hashesPath);
                // A hashes.json step that is gone leaves the old file, which a conversion under way may still have plain.
                if (hashesLook.State != PublishState.Missing)
                    JsonColdStorePayloadCodec.ThrowIfNotEncryptedWhereRequired(bytes, _options, "hash", hashesPath);
                var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, _options, JsonColdStoreFilePath.Of(hashesTarget));
                var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                var names = JsonColdStoreRecordNames.For(_options, look.Operation.Target[1]);
                foreach (var listed in hashes?.Keys ?? Enumerable.Empty<string>())
                    names.Learn(listed);

                var recordId = names.Id(Path.GetFileNameWithoutExtension(look.TargetPath));
                expected = hashes is not null && hashes.TryGetValue(recordId, out var found) ? found : null;
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or CryptographicException)
            {
                continue;
            }

            if (expected is null
                || !JsonColdStoreFileSystem.FileExists(look.TargetPath)
                || !string.Equals(Sha256Of(look.TargetPath), expected, StringComparison.OrdinalIgnoreCase))
            {
                look.State = PublishState.Missing;
                look.Why = " (its record isn't what the save's hashes.json says)";
            }
        }
    }

    private static bool IsRecordStep(string[] target) =>
        target.Length == 4 && target[0] == "entities" && target[2] == "records";

    private sealed class PublishLook(JsonColdStoreJournalOperation operation, int index)
    {
        internal JsonColdStoreJournalOperation Operation { get; } = operation;

        internal int Index { get; } = index;

        internal string StagedPath { get; set; } = "";

        internal string TargetPath { get; set; } = "";

        internal string Name { get; set; } = "";

        internal bool StagedExists { get; set; }

        internal PublishState State { get; set; }

        internal string Why { get; set; } = "";
    }

    private enum PublishState
    {
        Done,
        NotApplied,
        Missing,
    }

    private static string Sha256Of(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonColdStoreFileReader.ReadAllBytesShared(path)));

    private void ApplyOperation(JsonColdStoreJournalOperation operation)
    {
        switch (operation.Action)
        {
            case PublishAction:
                if (operation.Staged is null)
                    throw new InvalidDataException("A publish step has no staged file.");

                var stagedPath = JsonColdStorePathValidator.GetSafeChildPath(
                    _options.DatabaseDirectory,
                    [.. operation.Staged]);
                var targetPath = JsonColdStorePathValidator.GetSafeChildPath(
                    _options.DatabaseDirectory,
                    [.. operation.Target]);
                JsonColdStoreFileGuard.ThrowIfReparsePoint(
                    stagedPath,
                    "The staged payload cannot be a reparse point.");
                JsonColdStoreFileGuard.ThrowIfReparsePoint(
                    targetPath,
                    "The target record cannot be a reparse point.");

                // A staged file that is really missing was already moved by an earlier replay, which is only so when
                // the target holds what the save meant to write (the manifest's sha256; a manifest of 0.2.0 has none,
                // and then a target that is there counts). With the content gone the save is not in place: the manifest
                // is damaged and recovery sets it aside. A staged file that can't be looked at throws here instead,
                // and the manifest stays for the next access.
                if (!JsonColdStoreFileSystem.FileExists(stagedPath))
                {
                    if (!JsonColdStoreFileSystem.FileExists(targetPath))
                    {
                        throw new InvalidDataException(
                            $"The staged file '{stagedPath}' and its target '{targetPath}' are both missing: the content of the save is gone.");
                    }

                    if (operation.Sha256 is not null
                        && !string.Equals(Sha256Of(targetPath), operation.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"The staged file '{stagedPath}' is missing and its target '{targetPath}' doesn't hold the content the save meant to write.");
                    }

                    return;
                }

                _ = JsonColdStoreDirectoryGuard.CreateDirectory(
                    _options.DatabaseDirectory,
                    [.. operation.Target.Take(operation.Target.Length - 1)]);
                File.Move(stagedPath, targetPath, overwrite: true);
                break;

            case DeleteAction:
                DeleteFile(operation.Target);
                break;

            default:
                throw new InvalidDataException("The journal contains an unknown step.");
        }
    }

    private void DeleteFile(IReadOnlyList<string> segments)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. segments]);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            path,
            "The JSONColdStore delete target cannot be a reparse point.");
        if (JsonColdStoreFileSystem.FileExists(path))
            File.Delete(path);
    }

    private void TryDeleteStagedDirectory(Guid journalId)
    {
        try
        {
            var directory = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                "_transactions",
                "staged",
                journalId.ToString("N"));
            JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(
                _options.DatabaseDirectory,
                ["_transactions", "staged", journalId.ToString("N")]);
            if (JsonColdStoreFileSystem.DirectoryExists(directory) && !JsonColdStoreFileSystem.IsReparsePoint(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private byte[] EncodeManifest(JsonColdStoreJournalManifest manifest)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions);
        return _protectManifests || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(json, _options, JsonColdStoreFilePath.Of(GetManifestPathSegments(manifest.JournalId)))
            : json;
    }
}
