using System.Globalization;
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
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);
    private readonly List<JsonColdStoreJournalPlannedFile> _files = [];

    internal bool IsEmpty => _files.Count == 0;

    internal IReadOnlyList<JsonColdStoreJournalPlannedFile> Files => _files;

    internal void Stage(string[] target, byte[] content) => Set(target, content);

    internal void Delete(string[] target) => Set(target, null);

    internal void Clear()
    {
        _positions.Clear();
        _files.Clear();
    }

    /// <summary>
    /// Whether the batch holds a change for the path. <paramref name="content"/> is null when the
    /// change is a delete.
    /// </summary>
    internal bool TryGet(IReadOnlyList<string> target, out byte[]? content)
    {
        if (_positions.TryGetValue(Key(target), out var position))
        {
            content = _files[position].Content;
            return true;
        }

        content = null;
        return false;
    }

    private void Set(string[] target, byte[]? content)
    {
        var key = Key(target);
        var file = new JsonColdStoreJournalPlannedFile(target, content);
        if (_positions.TryGetValue(key, out var position))
        {
            _files[position] = file;
            return;
        }

        _positions[key] = _files.Count;
        _files.Add(file);
    }

    private static string Key(IReadOnlyList<string> target) => string.Join('/', target);
}

internal sealed record JsonColdStoreJournalPlannedFile(string[] Target, byte[]? Content);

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
    string[]? Staged = null);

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

        var journalId = Guid.NewGuid();
        var operations = new List<JsonColdStoreJournalOperation>(batch.Files.Count);
        var staged = 0;
        try
        {
            foreach (var file in batch.Files)
            {
                _ = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. file.Target]);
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
                    cancellationToken).ConfigureAwait(false);
                operations.Add(new JsonColdStoreJournalOperation(PublishAction, file.Target, stagedPath));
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

                // A missing staged file means an earlier replay already moved it.
                if (!File.Exists(stagedPath))
                    return;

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
        if (File.Exists(path))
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
            if (Directory.Exists(directory) && !JsonColdStoreDirectoryWalker.IsReparsePoint(directory))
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
        return _protectManifests
            ? JsonColdStorePayloadCodec.Encode(json, _options)
            : json;
    }
}
