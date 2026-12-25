using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JSONColdStore.Storage;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed partial class JsonColdStoreEntityRecordStore
{
    private static readonly JsonSerializerOptions EntityWriteJsonOptions = new()
    {
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions EntityReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = JsonColdStoreMembers.Resolver,
        Converters = { new JsonStringEnumConverter(), new NullableGuidConverter(), new JsonColdStoreDateTimeText.Converter() },
    };

    /// <summary>The names and member types of a type as records are read.</summary>
    internal static System.Text.Json.Serialization.Metadata.JsonTypeInfo ReadTypeInfo(Type type) =>
        EntityReadJsonOptions.GetTypeInfo(type);

    /// <summary>The value as a stored record reads it back: written and read with the options of a record.</summary>
    internal static object? ReadBack(object value) =>
        JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), EntityWriteJsonOptions),
            value.GetType(),
            EntityReadJsonOptions);

    /// <summary>The value of a property as its record gives it back: written as a record is, read as a record is.</summary>
    internal static object? ReadBack(object value, Type propertyType, string entityName, string propertyName) =>
        ConvertJsonValue(
            JsonSerializer.SerializeToElement<object>(value, EntityWriteJsonOptions),
            propertyType,
            entityName,
            propertyName);

    private readonly JsonColdStoreDatabaseSession _session;
    private readonly JsonColdStoreModelDescriptor _modelDescriptor;
    private readonly JsonColdStoreModelCatalog _modelCatalog;
    private readonly JsonColdStoreIndexStore _indexStore;
    private readonly JsonColdStoreHashStore _hashStore;
    private readonly JsonColdStoreJournalBatch _batch;
    private readonly JsonColdStoreStampStore _stampStore;
    private bool _commitEachOperation;
    // Set for an import that must run before the values can be converted.
    private bool _importsBeforeConverting;
    private readonly HashSet<string> _staleIndexes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entitiesWithCheckedIndexFiles = new(StringComparer.Ordinal);
    private bool _modelCatalogValidatedForReads;
    private bool _modelCatalogValidatedForWrites;

    /// <summary>
    /// Writes and deletes are staged into <paramref name="batch"/> and applied when the caller
    /// commits it, so one save is one journal entry. Without a batch each operation is committed
    /// as its own journal entry.
    /// </summary>
    internal JsonColdStoreEntityRecordStore(
        JsonColdStoreDatabaseSession session,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreJournalBatch? batch = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _modelDescriptor = modelDescriptor ?? throw new ArgumentNullException(nameof(modelDescriptor));
        _modelCatalog = new JsonColdStoreModelCatalog(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled);
        _commitEachOperation = batch is null;
        _batch = batch ?? new JsonColdStoreJournalBatch();
        _indexStore = new JsonColdStoreIndexStore(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled,
            _batch);
        _hashStore = new JsonColdStoreHashStore(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled,
            _batch);
        _stampStore = new JsonColdStoreStampStore(session.Options, _batch);
        if (_modelDescriptor.HasConversions)
            ResolveStoredForms();
        JsonColdStoreUnknownNames.ReportCollectionsWithoutClass(
            session.Records,
            _modelDescriptor,
            session.Options.DatabaseDirectory);
        ThrowIfOldRowsBelongToAClass();
    }

    // The rows of a shared type of the old layout are read as dictionaries. For a class of its own added as a shared
    // type that is not done, so such a document is refused before anything is written from the model.
    private void ThrowIfOldRowsBelongToAClass()
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            if (descriptor.IsSharedType
                && !descriptor.IsReadAsDictionary
                && descriptor.EntityType?.IsOwned() != true
                && _session.LegacyRecords.SharedRowsDocumentExists(descriptor))
            {
                throw new NotSupportedException(
                    $"JSONColdStore can't read the rows of the shared-type entity '{descriptor.EntityName}' in the old "
                    + $"folder layout ('{JsonColdStoreOldLayout.SharedRowsFileName}'), because it has a class of its own. "
                    + "Nothing of them was changed. Map the class as an ordinary entity type and add its rows, or move "
                    + "the document out of the store.");
            }
        }
    }

    // The rows of the old layout's one document of a shared type, by record id, as they were first read.
    private readonly Dictionary<string, Dictionary<string, byte[]>> _sharedRows = new(StringComparer.Ordinal);

    /// <summary>The added entries of a save that take the place of a stored owned object.</summary>
    internal IReadOnlySet<IUpdateEntry> ReplacedOwnedEntries { get; set; } = new HashSet<IUpdateEntry>();

    /// <summary>Whether the store's indexes still wait for their one-time rebuild (a store written before 0.2.0).</summary>
    internal bool IndexesNeedRebuild => _session.Metadata.IndexesNeedRebuild;

    /// <summary>
    /// For a store written before 0.2.0, which has no journal and may hold an index without a record after a
    /// crash: rebuilds every index of the model from the records and sets <c>indexesRebuiltAt</c> in
    /// <c>_store.json</c>, all in one journal entry. A kill leaves either nothing of it or all of it. A record that
    /// can't be read is left out and named in the warning, a duplicate in a unique index stays in it.
    /// </summary>
    internal async Task RebuildIndexesOfOldStoreAsync(CancellationToken cancellationToken)
    {
        var metadata = _session.Metadata;
        if (!metadata.IndexesNeedRebuild)
            return;

        var logger = _session.Logger;
        if (logger is not null)
            JsonColdStoreOldIndexes.ReportStarting(logger, _session.Options.DatabaseDirectory, metadata.ProviderVersion);

        var batch = new JsonColdStoreJournalBatch();
        var target = new JsonColdStoreIndexStore(_session.Options, metadata.Policy.EncryptionEnabled, batch);
        var report = new JsonColdStoreIndexRebuildReport();
        var records = 0;
        var indexes = 0;
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var unreadableBefore = report.Unreadable.Count;
            var readable = await BuildIndexesAsync(
                descriptor,
                descriptor.Indexes,
                enforceUnique: false,
                cancellationToken,
                target,
                report);

            // Records of one type exist and none of them can be read: a wrong key or setting, or a class that fails
            // for every row. Its index files are deleted in the same entry (an empty index marked as rebuilt would hide
            // the records once that is fixed); the next use of such an index says it is missing, and the other types go on.
            if (readable == 0 && report.Unreadable.Count > unreadableBefore)
            {
                foreach (var index in descriptor.Indexes)
                {
                    batch.Delete(
                    [
                        "entities",
                        JsonColdStoreNameEncoder.EncodePathSegment(descriptor.EntityName),
                        "indexes",
                        JsonColdStoreNameEncoder.EncodePathSegment(index.StorageName) + ".json",
                    ]);
                }

                report.TypesWithoutReadableRecords.Add(
                    $"{descriptor.EntityName}, first: {report.Unreadable.Items[unreadableBefore]}");
            }

            records += readable;
            indexes += descriptor.Indexes.Count;
        }

        // Index files of folders the model doesn't know (another context on this store, a removed class) can't be
        // trusted either, and nobody rebuilds them: they go in the same entry.
        var known = _modelDescriptor.Entities
            .Select(entity => JsonColdStoreNameEncoder.EncodePathSegment(entity.EntityName))
            .ToHashSet(StringComparer.Ordinal);
        var entitiesDirectory = JsonColdStorePathValidator.GetSafeChildPath(_session.Options.DatabaseDirectory, "entities");
        if (JsonColdStoreFileSystem.DirectoryExists(entitiesDirectory))
        {
            // Links are skipped, as the directory walker does: nothing is deleted through one.
            foreach (var folder in Directory.EnumerateDirectories(entitiesDirectory).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(folder);
                var indexFolder = Path.Combine(folder, "indexes");
                if (known.Contains(name)
                    || JsonColdStoreFileSystem.IsReparsePoint(folder)
                    || !JsonColdStoreFileSystem.DirectoryExists(indexFolder)
                    || JsonColdStoreFileSystem.IsReparsePoint(indexFolder))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(indexFolder, "*.json").Order(StringComparer.Ordinal))
                {
                    if (!JsonColdStoreFileSystem.IsReparsePoint(file))
                        batch.Delete(["entities", name, "indexes", Path.GetFileName(file)]);
                }

                report.UnknownTypesCleared.Add(name);
            }
        }

        if (TracksHandEdits)
        {
            var stampTarget = new JsonColdStoreStampStore(_session.Options, batch);
            foreach (var descriptor in _modelDescriptor.Entities)
                StampAll(descriptor, stampTarget);
        }

        var marked = metadata with { IndexesRebuiltAt = DateTimeOffset.UtcNow };
        batch.Stage(
            [JsonColdStoreCatalog.StoreFileName],
            new JsonColdStoreCatalog(_session.Options).CreateMetadataBytes(marked));
        await _session.Records.Journal.CommitAsync(batch, cancellationToken);
        _session.Metadata = marked;

        if (logger is not null)
            JsonColdStoreOldIndexes.ReportDone(logger, _session.Options.DatabaseDirectory, records, indexes, report);
    }

    /// <summary>Applies everything staged so far as one journal entry.</summary>
    internal Task CommitAsync(CancellationToken cancellationToken = default)
    {
        // Before anything is written: paths that differ only in case are one file on a folder that ignores case.
        if (!_batch.IsEmpty && FolderIgnoresCase)
            JsonColdStoreKeyCheck.ThrowIfPathsDifferOnlyInCase(_batch.Files);

        return _session.Records.Journal.CommitAsync(_batch, cancellationToken);
    }

    private bool? _folderIgnoresCase;

    internal JsonColdStoreModelDescriptor ModelDescriptor => _modelDescriptor;

    /// <summary>The options of the open session, which know the store's format.</summary>
    internal JsonColdStoreOptions Options => _session.Options;

    /// <summary>Asked once per store instance, and only when a key with an encoded name needs it.</summary>
    internal bool FolderIgnoresCase => _folderIgnoresCase ??= JsonColdStoreKeyCheck.FolderIgnoresCase(_session.Options);

    /// <summary>The stored SHA-256 of a record's file bytes, or null when none is stored.</summary>
    internal Task<string?> ReadRecordHashAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default) =>
        _hashStore.ReadHashAsync(entityName, recordId, cancellationToken);

    private Task CommitIfStandaloneAsync(CancellationToken cancellationToken) =>
        _commitEachOperation ? CommitAsync(cancellationToken) : Task.CompletedTask;

    internal async Task WriteEntityAsync<TEntity>(
        TEntity entity,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        await WriteEntityAsync(entity, typeof(TEntity), cancellationToken);
    }

    internal async Task WriteEntityAsync(
        object entity,
        Type entityType,
        CancellationToken cancellationToken = default)
    {
        await WriteEntityAsync(
            entity,
            entityType,
            ignoredRecordIds: null,
            cancellationToken);
    }

    internal async Task WriteEntityAsync(
        object entity,
        Type entityType,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await WriteEntityAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            cancellationToken);
    }

    internal Task WriteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken = default) =>
        WriteEntityAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    // The source is the record this one is made from when it is brought over from the old layout.
    internal async Task WriteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken = default,
        byte[]? source = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await BuildMissingIndexFilesAsync(descriptor, cancellationToken);
        var recordId = await ResolveRecordIdAsync(descriptor, descriptor.Key.GetKeyValues(entity, updateEntry), cancellationToken);
        await EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry,
            cancellationToken);
        var values = descriptor.CreateRecordPayload(entity, updateEntry);
        IReadOnlySet<string> kept = new HashSet<string>();
        var update = updateEntry is null || !JsonColdStoreDatabase.IsInsert(updateEntry);
        // A new record, also one removed and added again, takes nothing over.
        var keepsNames = updateEntry is null || updateEntry.EntityState != EntityState.Added
            || ReplacedOwnedEntries.Contains(updateEntry);
        var stored = keepsNames || (update && JsonColdStoreValueRoundTrip.HasInexactValue(descriptor, values))
            ? await ReadStoredJsonAsync(descriptor, recordId, source, cancellationToken)
            : null;
        if (update && stored is { } before && JsonColdStoreValueRoundTrip.HasInexactValue(descriptor, values))
            kept = JsonColdStoreValueRoundTrip.KeepStored(descriptor, values, before);

        // A record from the old layout holds what was read from it, and nobody could change a refused value.
        if (source is null)
        {
            var hidden = JsonColdStoreValueRoundTrip.ThrowIfLost(descriptor, values, kept, entity, updateEntry);
            if (hidden.Count > 0 && _session.Logger is { } logger)
                JsonColdStoreHiddenMemberLog.Report(logger, _session.Options.DatabaseDirectory, hidden);
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(values, EntityWriteJsonOptions);
        // The names of the stored record that the model has no property for are written back as they are.
        if (keepsNames && stored is { } previous)
            payload = JsonColdStoreUnknownNames.Keep(descriptor, previous, payload);

        if (JsonColdStoreNameEncoder.IsExactId(recordId))
            StageExactNamesFormat(_batch);
        var hash = _session.Records.StageRecordWrite(_batch, descriptor.EntityName, recordId, payload, out var stamp);
        await _hashStore.SetAsync(descriptor.EntityName, recordId, hash, cancellationToken);
        if (TracksHandEdits)
        {
            await _stampStore.SetAsync(descriptor.EntityName, recordId, stamp, cancellationToken);
            _written.Add((entity, hash));
        }

        await UpsertIndexesAsync(descriptor, entity, recordId, updateEntry, cancellationToken);
        // The import removes each file it has brought over itself.
        await StageLegacyRecordDeleteAsync(
            descriptor,
            recordId,
            descriptor.Key.GetKeyValues(entity, updateEntry),
            underEveryName: source is null,
            cancellationToken);
        await CommitIfStandaloneAsync(cancellationToken);
    }

    // The JSON of the record as it is before this save, or null when there is none or it can't be read.
    private async Task<JsonElement?> ReadStoredJsonAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        byte[]? source,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = source;
            if (payload is null && _session.Records.RecordExists(descriptor.EntityName, recordId))
                payload = await _session.Records.ReadRecordAsync(descriptor.EntityName, recordId, cancellationToken);
            else if (payload is null && !descriptor.IsSharedType && _session.LegacyRecords.RecordExists(descriptor, recordId))
                payload = await _session.LegacyRecords.ReadRecordAsync(descriptor, recordId, cancellationToken);
            else if (payload is null && descriptor.IsSharedType
                     && _session.LegacyRecords.SharedRowsDocumentExists(descriptor))
            {
                payload = (await SharedRowsAsync(descriptor, cancellationToken)).GetValueOrDefault(recordId);
            }

            if (payload is null)
                return null;

            using var document = JsonDocument.Parse(
                JsonColdStorePlainRecord.ToUtf8Text(payload, recordId),
                JsonColdStorePlainRecord.ReadOptions);
            return document.RootElement.Clone();
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            // Nothing can be kept from a damaged record: the save replaces it, as it always did.
            return null;
        }
    }

    private async Task<Dictionary<string, byte[]>> SharedRowsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (_sharedRows.TryGetValue(descriptor.EntityName, out var rows))
            return rows;

        rows = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            await foreach (var row in _session.LegacyRecords.ReadAllSharedRowsAsync(descriptor, cancellationToken))
                rows[row.RecordId] = row.Source;
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            // A damaged document: nothing to keep from it, and it isn't read again for the next row.
        }

        return _sharedRows[descriptor.EntityName] = rows;
    }

    internal async Task ValidateUniqueIndexesAsync(
        object entity,
        Type entityType,
        IReadOnlySet<string>? ignoredRecordIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await ValidateUniqueIndexesAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            cancellationToken);
    }

    internal Task ValidateUniqueIndexesAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds = null,
        CancellationToken cancellationToken = default) =>
        ValidateUniqueIndexesAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    internal async Task ValidateUniqueIndexesAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds = null,
        IUpdateEntry? updateEntry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await BuildMissingIndexFilesAsync(descriptor, cancellationToken);
        var recordId = await ResolveRecordIdAsync(descriptor, descriptor.Key.GetKeyValues(entity, updateEntry), cancellationToken);
        await EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry,
            cancellationToken);
    }

    internal async Task<TEntity?> ReadEntityAsync<TEntity>(
        object keyValue,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        return (TEntity?)await ReadEntityAsync(
                descriptor,
                keyValue,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<object?> ReadEntityAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object keyValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        object? found = null;
        JsonColdStoreEntityDescriptor? foundIn = null;
        foreach (var type in _modelDescriptor.TypesToRead(descriptor))
        {
            var entity = await ReadOwnEntityAsync(type, keyValue, cancellationToken).ConfigureAwait(false);
            if (entity is null)
                continue;

            // Version 0.2.0 allowed one key under two types of a hierarchy. Never answer with one of them.
            if (found is not null)
            {
                var keyValues = descriptor.Key.ToKeyValues(keyValue);
                var (firstId, _) = await FindRecordIdAsync(foundIn!, keyValues, cancellationToken).ConfigureAwait(false);
                var (secondId, _) = await FindRecordIdAsync(type, keyValues, cancellationToken).ConfigureAwait(false);
                throw KeyInTwoTypes(
                    _session.Options,
                    descriptor.Key.ShowKey(keyValues),
                    (foundIn!.EntityName, firstId!),
                    (type.EntityName, secondId!));
            }

            found = entity;
            foundIn = type;
        }

        return found;
    }

    internal static InvalidOperationException KeyInTwoTypes(
        JsonColdStoreOptions options,
        string key,
        (string Entity, string RecordId) first,
        (string Entity, string RecordId) second) =>
        new(
            $"The key {key} is stored under two types of one hierarchy: '{first.Entity}' and '{second.Entity}' "
            + $"(the files {RecordFile(options, first)} and {RecordFile(options, second)} in the store folder, "
            + "names as the store writes them). Version 0.2.0 allowed this. Delete or move one of the two records "
            + "(list both with AsNoTracking and no filter by the key, or query each type on its own), then call VerifyJsonColdStoreAsync.");

    // In the same journal entry as the first record with such a name. Asked of the batch, not remembered in the
    // session: a save that is refused takes its batch with it.
    private void StageExactNamesFormat(JsonColdStoreJournalBatch batch)
    {
        string[] target = [JsonColdStoreCatalog.StoreFileName];
        if (_session.Metadata.FormatVersion >= JsonColdStoreCatalog.ExactNamesFormatVersion || batch.TryGet(target, out _))
            return;

        batch.Stage(
            target,
            new JsonColdStoreCatalog(_session.Options).CreateMetadataBytes(
                _session.Metadata with { FormatVersion = JsonColdStoreCatalog.ExactNamesFormatVersion }));
    }

    /// <summary>
    /// The record ids that the key in a record's own JSON can have in the given entity folder, for a repair that
    /// has a file whose name doesn't give its id. None for a folder of no type of the model and for a record whose
    /// key can't be read.
    /// </summary>
    internal IEnumerable<string> RecordIdsOfDocument(string entityFolder, byte[] payload)
    {
        // An entity's folder, or a folder of the old layout.
        var descriptor = _modelDescriptor.Entities.FirstOrDefault(candidate => string.Equals(
                JsonColdStoreNameEncoder.EncodePathSegment(candidate.EntityName),
                entityFolder,
                StringComparison.Ordinal))
            ?? _modelDescriptor.Entities.FirstOrDefault(candidate => string.Equals(
                JsonColdStoreLegacyRecordStore.GetLegacyEntityDirectoryName(candidate),
                entityFolder,
                StringComparison.Ordinal));
        if (descriptor is null)
            return [];

        try
        {
            if (DeserializeEntity(payload, descriptor) is not { } entity)
                return [];

            var keyValues = descriptor.Key.GetKeyValues(entity);
            return
            [
                descriptor.Key.CreateRecordIdFromValues(keyValues),
                JsonColdStoreKeyNames.For(descriptor.Key, keyValues).ExactId,
            ];
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            return [];
        }
    }

    private static string RecordFile(JsonColdStoreOptions options, (string Entity, string RecordId) record)
    {
        var names = JsonColdStoreRecordNames.ForEntity(options, record.Entity);
        return $"entities/{names.Folder}/records/{names.Name(record.RecordId)}";
    }

    // The names the record files really have: in an encrypted store they don't show the key.
    private string FileNames(string entityName, IEnumerable<string> recordIds)
    {
        var names = JsonColdStoreRecordNames.ForEntity(_session.Options, entityName);
        return string.Join(", ", recordIds.Select(names.Name).Order(StringComparer.Ordinal));
    }

    private string FileName(string entityName, string recordId) => FileNames(entityName, [recordId]);

    // Whether the type itself (not a derived one) stores a record of this key, the saves of a transaction included.
    internal async Task<bool> IsStoredAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        return (await FindRecordIdAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false)).RecordId is not null
            || await OldSharedRowAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false) is not null;
    }

    // The row of this key in the rows document that the old layout keeps for a shared type, or null.
    private async Task<byte[]?> OldSharedRowAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken)
    {
        if (!descriptor.IsSharedType || !_session.LegacyRecords.SharedRowsDocumentExists(descriptor))
            return null;

        var rows = await SharedRowsAsync(descriptor, cancellationToken).ConfigureAwait(false);
        return rows.GetValueOrDefault(descriptor.Key.CreateRecordIdFromValues(keyValues));
    }

    // For the message about a key that is not stored: the other key that the file of its name holds, or nothing.
    internal async Task<string> DescribeNameHolderAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken)
    {
        var name = JsonColdStoreKeyNames.For(descriptor.Key, keyValues).OldId;
        if (descriptor.Key.NeverEncodedName || name is null || !HasRecord(descriptor, name))
            return "";

        try
        {
            var stored = await ReadStoredKeysAsync(descriptor, name, cancellationToken).ConfigureAwait(false);
            if (stored.Count == 0 || IsKey(descriptor, stored[0], keyValues))
                return "";

            if (!descriptor.Key.ShowsValues)
                return " (the file of that name holds another key)";

            return " (the file of that name holds key "
                + (descriptor.Key.ReadsBackExactly()
                    ? descriptor.Key.DescribeKey(stored[0].Values)
                    : "(" + string.Join(", ", stored[0].Json) + ")")
                + ")";
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            // A record that can't be read says nothing about its key.
            return "";
        }
    }

    internal async Task<object?> ReadOwnEntityAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object keyValue,
        CancellationToken cancellationToken)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var keyValues = descriptor.Key.ToKeyValues(keyValue);
        var (recordId, compared) = await FindRecordIdAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false);
        if (recordId is null)
        {
            return await OldSharedRowAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false) is { } row
                ? DeserializeEntity(row, descriptor)
                : null;
        }

        if (_session.Records.RecordExists(descriptor.EntityName, recordId))
        {
            var record = await _session.Records.ReadNamedRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
            return DeserializeEntity(record, descriptor, checkFileName: !compared);
        }

        var payload = await _session.LegacyRecords.ReadRecordAsync(
            descriptor,
            recordId,
            cancellationToken);
        return DeserializeEntity(payload, descriptor);
    }

    // The record id a save of this key writes to or removes: the one that holds the key, or for a key that is
    // not stored a free one. One answer per key for the whole save.
    private readonly Dictionary<(string Entity, string Key), string> _resolved = [];
    private readonly HashSet<(string Entity, string Name)> _claimedNames = [];
    private readonly Dictionary<string, string[]> _listedRecordIds = new(StringComparer.Ordinal);

    internal async Task<string> ResolveRecordIdAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken = default)
    {
        // A key of one integer or Guid has one name.
        if (descriptor.Key.NeverEncodedName)
            return descriptor.Key.CreateRecordIdFromValues(keyValues);

        var cacheKey = (descriptor.EntityName, JsonColdStoreKeyNames.ExactText(descriptor.Key, keyValues));
        if (_resolved.TryGetValue(cacheKey, out var known))
            return known;

        var (found, _) = await FindRecordIdAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false);
        var recordId = found;
        if (recordId is null)
        {
            var names = JsonColdStoreKeyNames.For(descriptor.Key, keyValues);
            // The old name is taken when a file has it, or a record of this save: on a folder that ignores
            // case also under another case.
            recordId = names.OldIsExact
                && !_session.Records.RecordExists(descriptor.EntityName, names.OldId!)
                && !_session.LegacyRecords.RecordExists(descriptor, names.OldId!)
                && !_claimedNames.Contains(ClaimedName(descriptor, names.OldId!))
                // On a folder that ignores case an earlier save of the transaction may have the name in another case.
                && !(FolderIgnoresCase && _session.Records.IsNameStagedIgnoringCase(descriptor.EntityName, names.OldId!))
                    ? names.OldId!
                    : names.ExactId;
        }

        _claimedNames.Add(ClaimedName(descriptor, recordId));
        _resolved[cacheKey] = recordId;
        return recordId;
    }

    private (string, string) ClaimedName(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        var name = JsonColdStoreNameEncoder.EncodeRecordName(recordId);
        return (descriptor.EntityName, FolderIgnoresCase ? name.ToUpperInvariant() : name);
    }

    // The record that holds exactly this key, or null. Compared tells whether its own key was read for that.
    internal async Task<(string? RecordId, bool Compared)> FindRecordIdAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken = default)
    {
        if (descriptor.Key.NeverEncodedName)
        {
            var only = descriptor.Key.CreateRecordIdFromValues(keyValues);
            return (HasRecord(descriptor, only) ? only : null, false);
        }

        var names = JsonColdStoreKeyNames.For(descriptor.Key, keyValues);
        var hasOld = names.OldId is not null && HasRecord(descriptor, names.OldId);
        var hasExact = _session.Records.RecordExists(descriptor.EntityName, names.ExactId);
        var severalSpellings = JsonColdStoreKeyNames.HasSeveralSpellings(descriptor.Key);
        var mustCompare = hasExact
            || severalSpellings
            || descriptor.Key.NeedsCheck(keyValues)
            || (hasOld && !JsonColdStoreNameEncoder.IsReadableRecordName(names.OldId!) && FolderIgnoresCase);
        if (!mustCompare)
            return (hasOld ? names.OldId : null, false);

        var holders = new List<string>(1);
        if (hasOld && await RecordHoldsKeyAsync(descriptor, names.OldId!, keyValues, cancellationToken).ConfigureAwait(false))
            holders.Add(names.OldId!);
        if (hasExact && await RecordHoldsKeyAsync(descriptor, names.ExactId, keyValues, cancellationToken).ConfigureAwait(false))
            holders.Add(names.ExactId);
        if (severalSpellings)
        {
            foreach (var other in OtherSpellings(descriptor, keyValues))
            {
                if (other != names.OldId && other != names.ExactId
                    // A record that is only in the old layout counts where no other one holds the key.
                    && (holders.Count == 0 || _session.Records.RecordExists(descriptor.EntityName, other))
                    && await RecordHoldsKeyAsync(descriptor, other, keyValues, cancellationToken).ConfigureAwait(false))
                {
                    holders.Add(other);
                }
            }
        }

        if (holders.Count > 1)
            throw KeyStoredTwice(_session.Options, descriptor, holders[0], holders[1]);

        return (holders.Count == 1 ? holders[0] : null, true);
    }

    private bool HasRecord(JsonColdStoreEntityDescriptor descriptor, string recordId) =>
        _session.Records.RecordExists(descriptor.EntityName, recordId)
        || _session.LegacyRecords.RecordExists(descriptor, recordId);

    // A current file decides for its name; a legacy file counts only where there is no current one.
    private async Task<bool> RecordHoldsKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken)
    {
        var stored = await ReadStoredKeysAsync(descriptor, recordId, cancellationToken).ConfigureAwait(false);
        return stored.Count > 0 && IsKey(descriptor, stored[0], keyValues);
    }

    // The records whose name can be another spelling of the key, from the names in the folder. Exact names
    // and keys of several parts can't be judged by name and are opened.
    private IEnumerable<string> OtherSpellings(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues)
    {
        if (!_listedRecordIds.TryGetValue(descriptor.EntityName, out var listed))
        {
            listed =
            [
                .. _session.Records.ListStoredRecordIds(descriptor.EntityName)
                    .Union(_session.Records.ListStagedRecordIds(descriptor.EntityName), StringComparer.Ordinal)
                    // Last: a current record of the key is met before one that is still in the old layout.
                    .Union(_session.LegacyRecords.ListRecordIds(descriptor), StringComparer.Ordinal),
            ];
            _listedRecordIds[descriptor.EntityName] = listed;
        }

        var matcher = keyValues.Count == 1 && keyValues[0] is { } value
            ? JsonColdStoreIndexLookup.KeyNameMatcher(descriptor.Key.Properties[0], value)
            : null;
        return listed.Where(recordId =>
            matcher is null || JsonColdStoreNameEncoder.IsExactId(recordId) || matcher(recordId));
    }

    internal static InvalidOperationException KeyStoredTwice(
        JsonColdStoreOptions options,
        JsonColdStoreEntityDescriptor descriptor,
        string first,
        string second)
    {
        string FileOf(string recordId) => RecordFile(options, (descriptor.EntityName, recordId));
        return new InvalidOperationException(
            $"The store holds this key twice: {FileOf(first)} and {FileOf(second)}. Decide which one is right, move "
            + "the other file out of the store's folder, then call RebuildJsonColdStoreIndexesAsync().");
    }

    private static bool HoldsKey(
        JsonColdStoreEntityDescriptor descriptor,
        object? entity,
        byte[] payload,
        IReadOnlyList<object?> keyValues) =>
        entity is not null && IsKey(descriptor, ReadKey(descriptor, entity, payload), keyValues);

    private static JsonColdStoreStoredKey ReadKey(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        byte[] payload)
    {
        using var document = JsonDocument.Parse(payload);
        var json = descriptor.Key.PropertyNames
            .Select(name => document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(name, out var value)
                    ? JsonSerializer.Serialize(value)
                    : null)
            .ToArray();
        return new JsonColdStoreStoredKey(descriptor.Key.GetKeyValues(entity), json);
    }

    // The same key is what EF Core's key comparer says. A key type of one's own is not always read back
    // as it was written (a struct with a constructor and no setters comes back as its default value):
    // such a key is compared by the stored text of the key, which is what was written.
    internal static bool IsKey(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreStoredKey stored,
        IReadOnlyList<object?> requested)
    {
        bool SameStoredText() => Enumerable.Range(0, stored.Json.Count)
            .All(i => ToJson(descriptor.Key.ToProviderKeyValue(i, requested[i])) == stored.Json[i]);

        // A converted key is the same when it is stored as the same value, or when its comparer says so.
        if (descriptor.Key.Properties.Any(property => property.IsConverted))
            return SameStoredText() || descriptor.Key.KeysEqual(stored.Values, requested);

        return descriptor.Key.ReadsBackExactly()
            ? descriptor.Key.KeysEqual(stored.Values, requested)
            : SameStoredText();
    }

    internal static string ToJson(object? value) =>
        value is null ? "null" : JsonSerializer.Serialize(value, value.GetType(), EntityWriteJsonOptions);

    // The keys the files under this record name hold: the current file and a legacy file, if stored.
    // Read under the writer lock by a save that must not write over another key's record.
    internal async Task<IReadOnlyList<JsonColdStoreStoredKey>> ReadStoredKeysAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        var keys = new List<JsonColdStoreStoredKey>();
        if (_session.Records.RecordExists(descriptor.EntityName, recordId))
        {
            var record = await _session.Records.ReadNamedRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
            keys.Add(ReadKey(descriptor, DeserializeEntity(record, descriptor, checkFileName: false)!, record.Payload));
        }

        if (_session.LegacyRecords.RecordExists(descriptor, recordId))
        {
            var payload = await _session.LegacyRecords.ReadRecordAsync(
                descriptor,
                recordId,
                cancellationToken);
            keys.Add(ReadKey(descriptor, DeserializeEntity(payload, descriptor)!, payload));
        }

        return keys;
    }

    // A lookup by primary key where the record's name can't be built from the searched value (1.5m for a
    // record named "1.50"): the names are read from the folder, each one that might be the searched
    // value is read, and the filter decides. A name that can't be judged is a candidate.
    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByKeyNameAsync<TEntity>(
        Func<string, bool> mightMatch,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        var results = new List<TEntity>();
        var foundIn = new Dictionary<string, (string Entity, string RecordId)>(StringComparer.Ordinal);
        foreach (var type in _modelDescriptor.TypesToRead(descriptor))
        {
            foreach (var (recordId, entity) in await ReadOwnEntitiesByKeyNameAsync(type, mightMatch, cancellationToken)
                .ConfigureAwait(false))
            {
                // One key under two types of a hierarchy is never answered with one of them (see ReadEntityAsync).
                var identity = JsonColdStoreKeyNames.Identity(type, entity);
                if (foundIn.TryGetValue(identity, out var first))
                {
                    throw KeyInTwoTypes(
                        _session.Options,
                        type.Key.ShowKey(type.Key.GetKeyValues(entity)),
                        first,
                        (type.EntityName, recordId));
                }

                foundIn[identity] = (type.EntityName, recordId);
                results.Add((TEntity)entity);
            }
        }

        return results;
    }

    private async Task<List<(string RecordId, object Entity)>> ReadOwnEntitiesByKeyNameAsync(
        JsonColdStoreEntityDescriptor descriptor,
        Func<string, bool> mightMatch,
        CancellationToken cancellationToken)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var results = new List<(string, object)>();
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var recordId in _session.Records.ListRecordIds(descriptor.EntityName).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            seenRecordIds.Add(recordId);
            if (!JsonColdStoreNameEncoder.IsExactId(recordId) && !mightMatch(recordId))
                continue;

            var record = await _session.Records.ReadNamedRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
            if (DeserializeEntity(record, descriptor) is { } entity)
                results.Add((recordId, entity));
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken))
        {
            if (seenRecordIds.Contains(legacyRecord.RecordId) || !mightMatch(legacyRecord.RecordId))
                continue;

            if (DeserializeEntity(legacyRecord.Payload, descriptor) is { } entity)
                results.Add((legacyRecord.RecordId, entity));
        }

        return results;
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexAsync<TEntity>(
        string propertyName,
        object indexValue,
        CancellationToken cancellationToken = default,
        int? maxResults = null)
        where TEntity : class
    {
        var results = new List<TEntity>();
        foreach (var type in _modelDescriptor.TypesToRead(_modelDescriptor.FindEntity(typeof(TEntity))))
        {
            var remaining = maxResults is null ? (int?)null : maxResults.Value - results.Count;
            if (remaining <= 0)
                break;

            results.AddRange(await ReadOwnEntitiesByIndexAsync<TEntity>(
                type,
                propertyName,
                indexValue,
                cancellationToken,
                remaining).ConfigureAwait(false));
        }

        return results;
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByCompositeIndexAsync<TEntity>(
        IReadOnlyList<string> propertyNames,
        object?[] indexValues,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var results = new List<TEntity>();
        foreach (var type in _modelDescriptor.TypesToRead(_modelDescriptor.FindEntity(typeof(TEntity))))
        {
            var index = type.Indexes.First(candidate =>
                candidate.PropertyNames.SequenceEqual(propertyNames, StringComparer.Ordinal));
            results.AddRange(await ReadByIndexKeyAsync<TEntity>(
                type,
                index,
                index.CreateIndexKeyFromValues(indexValues),
                cancellationToken,
                maxResults: null).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<IReadOnlyList<TEntity>> ReadOwnEntitiesByIndexAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        string propertyName,
        object indexValue,
        CancellationToken cancellationToken,
        int? maxResults)
        where TEntity : class
    {
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        return await ReadByIndexKeyAsync<TEntity>(
            descriptor,
            index,
            index.CreateIndexKeyFromValues(indexValue),
            cancellationToken,
            maxResults).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<TEntity>> ReadByIndexKeyAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        CancellationToken cancellationToken,
        int? maxResults)
        where TEntity : class
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        if (maxResults <= 0)
            return [];

        // The model changed and nothing has been saved since: the records answer. A query asks its gate before it
        // gets here, so only ReadJsonColdStoreIndexAsync does.
        if (IsIndexStale(descriptor, index))
        {
            var matching = new List<TEntity>();
            await foreach (var entity in ScanOwnEntitiesAsync(descriptor, cancellationToken))
            {
                if (!EntityMatchesIndexKey(index, entity, indexKey))
                    continue;

                matching.Add((TEntity)entity);
                if (HasReachedLimit(matching, maxResults))
                    break;
            }

            return matching;
        }

        await EnsureCurrentIndexAvailableAsync(descriptor, index, cancellationToken);

        var recordIds = await _indexStore.ReadRecordIdsAsync(
            descriptor.EntityName,
            index.StorageName,
            indexKey,
            cancellationToken);
        var results = new List<TEntity>();
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        var (candidateIds, changed) = await WithHandEditsAsync(descriptor, recordIds, cancellationToken);

        foreach (var recordId in candidateIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await ReadIndexedRecordAsync(descriptor, recordId, changed, cancellationToken);
            if (record is null)
                continue;

            var entity = (TEntity?)DeserializeEntity(record, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(recordId);
                if (!EntityMatchesIndexKey(index, entity, indexKey))
                    continue;

                results.Add(entity);
                if (HasReachedLimit(results, maxResults))
                    return results;
            }
        }

        await AddLegacyIndexResultsAsync(
            descriptor,
            index,
            indexKey,
            seenRecordIds,
            results,
            maxResults,
            cancellationToken);

        return results;
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexedPropertyAsync<TEntity>(
        string propertyName,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var results = new List<TEntity>();
        foreach (var type in _modelDescriptor.TypesToRead(_modelDescriptor.FindEntity(typeof(TEntity))))
            results.AddRange(await ReadOwnEntitiesByIndexedPropertyAsync<TEntity>(type, propertyName, cancellationToken).ConfigureAwait(false));

        return results;
    }

    private async Task<IReadOnlyList<TEntity>> ReadOwnEntitiesByIndexedPropertyAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        string propertyName,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        await EnsureCurrentIndexAvailableAsync(descriptor, index, cancellationToken);

        var recordIds = await _indexStore.ReadAllRecordIdsAsync(
            descriptor.EntityName,
            index.StorageName,
            cancellationToken);
        return await ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
            descriptor,
            recordIds,
            cancellationToken);
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexedRangeAsync<TEntity>(
        string propertyName,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (constraints.Count == 0)
            throw new ArgumentException("At least one range constraint is required.", nameof(constraints));

        var results = new List<TEntity>();
        foreach (var type in _modelDescriptor.TypesToRead(_modelDescriptor.FindEntity(typeof(TEntity))))
            results.AddRange(await ReadOwnEntitiesByIndexedRangeAsync<TEntity>(type, propertyName, constraints, cancellationToken).ConfigureAwait(false));

        return results;
    }

    private async Task<IReadOnlyList<TEntity>> ReadOwnEntitiesByIndexedRangeAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        string propertyName,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        await EnsureCurrentIndexAvailableAsync(descriptor, index, cancellationToken);

        var recordIds = await ReadRangeRecordIdsAsync(
            descriptor,
            index,
            constraints,
            cancellationToken);
        return await ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
            descriptor,
            recordIds,
            cancellationToken);
    }

    internal async IAsyncEnumerable<TEntity> ScanEntitiesAsync<TEntity>(
        JsonColdStoreScanGate gate,
        JsonColdStoreScanReason? reason,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        await foreach (var entity in ScanEntitiesAsync(descriptor, gate, reason, cancellationToken))
            yield return (TEntity)entity;
    }

    // The text of each key part of every stored record of this one type, from the record names. A record is
    // opened when its name is an exact one, when it cannot be split (a key text with U+001F) or it is in the old layout.
    internal async IAsyncEnumerable<string[]> ReadKeyTextsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var count = descriptor.Key.PropertyNames.Count;
        string[] Texts(object entity) => descriptor.Key.GetKeyValues(entity)
            .Select((value, index) => JsonColdStoreKeyDescriptor.CreateRecordIdPart(descriptor.Key.PropertyNames[index], value))
            .ToArray();

        // The name of a converted key is the text of the stored value, not of the key: such records are opened.
        var converted = descriptor.Key.Properties.Any(property => property.IsConverted);
        foreach (var recordId in _session.Records.ListRecordIds(descriptor.EntityName).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // An exact name is not the text of the key: such a record is opened.
            if (!converted
                && !JsonColdStoreNameEncoder.IsExactId(recordId)
                && (count == 1 ? [recordId] : recordId.Split('\u001F')) is var parts
                && parts.Length == count)
            {
                yield return parts;
                continue;
            }

            var record = await _session.Records.ReadNamedRecordAsync(descriptor.EntityName, recordId, cancellationToken);
            if (DeserializeEntity(record, descriptor) is { } entity)
                yield return Texts(entity);
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken))
        {
            if (DeserializeEntity(legacyRecord.Payload, descriptor) is { } entity)
                yield return Texts(entity);
        }
    }

    /// <summary>The counters as far as the stored records tell them: the highest row version and generated keys.</summary>
    internal async Task<Dictionary<string, ulong>> ReadStoredCountersAsync(CancellationToken cancellationToken)
    {
        var counters = new Dictionary<string, ulong>(StringComparer.Ordinal);
        void Raise(string name, ulong number)
        {
            if (number > counters.GetValueOrDefault(name))
                counters[name] = number;
        }

        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var versions = descriptor.Properties
                .Where(property => property.Metadata is { } metadata && JsonColdStoreConcurrencyTokens.IsGenerated(metadata))
                .ToArray();
            var keys = descriptor.Properties
                .Where(property => property.Metadata is { } metadata && JsonColdStoreKeyGeneration.IsGenerated(metadata))
                .ToArray();
            if (versions.Length == 0 && keys.Length == 0)
                continue;

            await foreach (var entity in ScanOwnEntitiesAsync(descriptor, cancellationToken))
            {
                foreach (var version in versions)
                    Raise(JsonColdStoreCounters.RowVersion, JsonColdStoreConcurrencyTokens.NumberOf(version.GetValue(entity)));
                foreach (var key in keys)
                {
                    var number = Convert.ToInt64(key.GetValue(entity), System.Globalization.CultureInfo.InvariantCulture);
                    Raise(JsonColdStoreKeyGeneration.CounterName(key.Metadata!), (ulong)Math.Max(number, 0));
                }
            }
        }

        return counters;
    }

    // Every record of the type and of those derived from it: only through a gate.
    internal async IAsyncEnumerable<object> ScanEntitiesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreScanGate gate,
        JsonColdStoreScanReason? reason,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        gate.Enter(reason ?? JsonColdStoreScanReason.NoIndex(descriptor.EntityName, null));
        foreach (var type in _modelDescriptor.TypesToRead(descriptor))
        {
            await foreach (var entity in ScanOwnEntitiesAsync(type, cancellationToken))
                yield return entity;
        }
    }

    private async IAsyncEnumerable<object> ScanOwnEntitiesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            var entity = DeserializeEntity(record, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(record.RecordId);
                yield return entity;
            }
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (seenRecordIds.Contains(legacyRecord.RecordId))
                continue;

            var entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null)
                yield return entity;
        }
    }

    internal async Task<int> RebuildIndexesAsync<TEntity>(
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        return await RebuildIndexesAsync(descriptor, cancellationToken);
    }

    internal async Task<int> RebuildIndexesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var records = 0;

        foreach (var descriptor in _modelDescriptor.Entities)
            records += await RebuildIndexesAsync(descriptor, cancellationToken);

        return records;
    }

    private async Task<int> RebuildIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var records = await BuildIndexesAsync(descriptor, descriptor.Indexes, enforceUnique: false, cancellationToken);
        await CommitIfStandaloneAsync(cancellationToken);
        return records;
    }

    /// <summary>
    /// Reads every record and stages fresh index documents for the given indexes. With
    /// <paramref name="enforceUnique"/> a unique index that meets duplicate values is an error.
    /// </summary>
    private async Task<int> BuildIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<JsonColdStoreIndexDescriptor> indexes,
        bool enforceUnique,
        CancellationToken cancellationToken,
        JsonColdStoreIndexStore? target = null,
        JsonColdStoreIndexRebuildReport? report = null)
    {
        var bucketsByIndex = indexes.ToDictionary(
            index => index,
            _ => new Dictionary<string, List<string>>(StringComparer.Ordinal));
        var records = 0;
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);

        // With a report a record that can't be read or decoded is listed and doesn't keep the store from
        // opening; without one the first such file is an error. Its values are unknown, so its ids are kept
        // to take over what the old index files say about it.
        var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
        var currentRecords = report is null
            ? _session.Records.ReadAllNamedRecordsAsync(descriptor.EntityName, cancellationToken)
            : _session.Records.ReadAllNamedRecordsSkippingUnreadableAsync(
                descriptor.EntityName,
                (path, exception) =>
                {
                    report.Unreadable.Add(path, exception);
                    try
                    {
                        unreadableIds.Add(JsonColdStoreRecordNames.ForDirectory(_session.Options, Path.GetDirectoryName(path)!)
                            .Id(Path.GetFileNameWithoutExtension(path)));
                    }
                    catch (InvalidDataException)
                    {
                        // A file name that is no record name: no index can name it.
                    }
                },
                cancellationToken);
        await foreach (var record in currentRecords)
        {
            object? entity;
            string recordId;
            try
            {
                entity = DeserializeEntity(record, descriptor);
                recordId = record.RecordId;
            }
            catch (Exception exception) when (report is not null && JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
            {
                report.Unreadable.Add(record.PlainFilePath ?? record.EnvelopeFilePath ?? record.RecordId, exception);
                unreadableIds.Add(record.RecordId);
                continue;
            }

            if (entity is null)
                continue;

            seenRecordIds.Add(recordId);
            records++;
            AddEntityToIndexBuckets(bucketsByIndex, entity, recordId);
        }

        // Every query reads all legacy files, so a damaged one stays an error there without any index entry.
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsSkippingUnreadableAsync(
            descriptor,
            report is null ? null : report.Unreadable.Add,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            object? entity;
            try
            {
                entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            }
            catch (Exception exception) when (report is not null && JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
            {
                report.Unreadable.Add(legacyRecord.FilePath ?? RecordFile(_session.Options, (descriptor.EntityName, legacyRecord.RecordId)), exception);
                continue;
            }

            if (entity is null)
                continue;

            records++;
            AddEntityToIndexBuckets(bucketsByIndex, entity, legacyRecord.RecordId);
        }

        foreach (var (index, buckets) in bucketsByIndex)
        {
            var duplicate = buckets.FirstOrDefault(pair => pair.Value.Count > 1);
            if (enforceUnique && index.IsUnique && duplicate.Value is not null)
            {
                throw new InvalidDataException(
                    $"The unique index '{index.StorageName}' of '{descriptor.EntityName}' has "
                    + (descriptor.Key.ShowsValues ? $"the value '{duplicate.Key}'" : "one value")
                    + $" in the record files {FileNames(descriptor.EntityName, duplicate.Value)}.");
            }

            if (report is not null && index.IsUnique)
            {
                foreach (var (_, ids) in buckets.Where(pair => pair.Value.Count > 1))
                    report.Duplicates.Add($"{descriptor.EntityName}.{index.StorageName}: records {FileNames(descriptor.EntityName, ids)} hold the same value");
            }

            if (unreadableIds.Count > 0)
                await TakeOverOldEntriesAsync(target ?? _indexStore, descriptor.EntityName, index, unreadableIds, buckets, cancellationToken);

            await (target ?? _indexStore).ReplaceAsync(
                descriptor.EntityName,
                index.StorageName,
                buckets.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<string>)pair.Value,
                    StringComparer.Ordinal),
                cancellationToken);
        }

        return records;
    }

    // A record that can't be read stays in the new index under every value the old index file has it under. A
    // filter on such a value then still reads the record and says that it is damaged, instead of finding nothing.
    private static async Task TakeOverOldEntriesAsync(
        JsonColdStoreIndexStore indexStore,
        string entityName,
        JsonColdStoreIndexDescriptor index,
        HashSet<string> unreadableIds,
        Dictionary<string, List<string>> buckets,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> old;
        try
        {
            old = await indexStore.ReadBucketsAsync(entityName, index.StorageName, cancellationToken);
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            // The old index file is damaged too: there is nothing to take over.
            return;
        }

        foreach (var (indexKey, oldIds) in old)
        {
            foreach (var recordId in oldIds.Where(unreadableIds.Contains))
            {
                if (!buckets.TryGetValue(indexKey, out var recordIds))
                    buckets[indexKey] = recordIds = [];
                if (!recordIds.Contains(recordId, StringComparer.Ordinal))
                    recordIds.Add(recordId);
            }
        }
    }

    /// <summary>
    /// Two records of the old layout with one key become one record when they are brought over. Where they hold
    /// the same content nothing is lost; otherwise this stops before anything is written.
    /// </summary>
    internal async Task ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(CancellationToken cancellationToken)
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var keys = new OldLayoutKeys(descriptor);

            void Take(object entity, byte[] json, string where)
            {
                var first = keys.Add(entity, json, where);
                if (ReferenceEquals(first.Json, json) || SameContent(first.Json, json))
                    return;

                throw new InvalidDataException(
                    $"Two records of '{descriptor.EntityName}' in the old folder layout hold one key and differ: "
                    + $"{first.Where} and {where}. Decide which one is right, take the other one out, then call "
                    + "Database.EnsureCreated() again. Nothing was changed.");
            }

            if (descriptor.IsSharedType)
            {
                var row = 0;
                await foreach (var legacyRow in _session.LegacyRecords.ReadAllSharedRowsAsync(descriptor, cancellationToken))
                {
                    row++;
                    Take(
                        legacyRow.Entity,
                        legacyRow.Source,
                        $"row {row} of '{descriptor.EntityName}/{JsonColdStoreOldLayout.SharedRowsFileName}'");
                }

                continue;
            }

            await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken))
            {
                var entity = DeserializeEntity(legacyRecord.Payload, descriptor)
                    ?? throw new InvalidDataException(
                        $"The legacy JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");
                Take(
                    entity,
                    legacyRecord.Payload,
                    $"'{Path.GetRelativePath(_session.Options.DatabaseDirectory, legacyRecord.FilePath ?? legacyRecord.RecordId)}'");
            }
        }
    }

    // The first record met for each key of one type in the old layout.
    private sealed class OldLayoutKeys(JsonColdStoreEntityDescriptor descriptor)
    {
        private readonly Dictionary<IReadOnlyList<object?>, (string Where, byte[] Json)> _byKey =
            new(JsonColdStoreKeyNames.Grouping(descriptor.Key));

        // A key that is not read back as it was written is told apart by its stored text.
        private readonly Dictionary<string, (string Where, byte[] Json)> _byText = new(StringComparer.Ordinal);

        internal (string Where, byte[] Json) Add(object entity, byte[] json, string where)
        {
            var stored = ReadKey(descriptor, entity, json);
            var record = (Where: where, Json: json);
            if (descriptor.Key.ReadsBackExactly())
                return _byKey.TryAdd(stored.Values, record) ? record : _byKey[stored.Values];

            var text = string.Join('\u001F', stored.Json);
            return _byText.TryAdd(text, record) ? record : _byText[text];
        }
    }

    private static bool SameContent(byte[] first, byte[] second)
    {
        using var one = JsonDocument.Parse(first);
        using var other = JsonDocument.Parse(second);
        return JsonElement.DeepEquals(one.RootElement, other.RootElement);
    }

    internal async Task<int> ImportLegacyRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        _importsBeforeConverting = ConversionWaitsForImport;
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var imported = 0;

        foreach (var descriptor in _modelDescriptor.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            imported += await ImportLegacyRecordsAsync(descriptor, cancellationToken);
        }

        return imported;
    }

    // A record of the old layout that holds owned objects is read without them. So that a save does not replace such a
    // record with what was read, the types that own objects are imported before anything is saved.
    internal async Task ImportOwnersFromOldLayoutAsync(CancellationToken cancellationToken)
    {
        var owners = _modelDescriptor.Entities
            .Where(descriptor => !descriptor.IsSharedType
                && descriptor.EntityType?.IsOwned() != true
                && descriptor.HasOwnedNavigationsHereOrBelow
                && _session.LegacyRecords.EntityHasRecords(descriptor))
            .ToList();
        if (owners.Count == 0)
            return;

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        foreach (var descriptor in owners)
            await ImportLegacyRecordsAsync(descriptor, cancellationToken);
    }

    private async Task<int> ImportLegacyRecordsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (descriptor.IsSharedType)
            return await ImportLegacySharedRowsAsync(descriptor, cancellationToken);

        var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            currentRecordIds.Add(record.RecordId);
        }

        var legacyRecords = new List<JsonColdStoreLegacyRecord>();
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            legacyRecords.Add(legacyRecord);
        }

        var imported = 0;
        var keys = new OldLayoutKeys(descriptor);
        foreach (var legacyRecord in legacyRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is null)
                throw new InvalidDataException(
                    $"The legacy JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");

            // A second file of one key with the same content goes: the first one has been brought over.
            var first = keys.Add(entity, legacyRecord.Payload, legacyRecord.RecordId);
            if (!ReferenceEquals(first.Json, legacyRecord.Payload) && SameContent(first.Json, legacyRecord.Payload))
            {
                await RemoveImportedAsync(descriptor, legacyRecord.RecordId, cancellationToken);
                continue;
            }

            // The same name can hold another key: only a current record of this key makes the old file obsolete.
            var keyValues = descriptor.Key.GetKeyValues(entity);
            var (found, _) = await FindRecordIdAsync(descriptor, keyValues, cancellationToken);
            if (found is not null && currentRecordIds.Contains(found))
            {
                // The record of its own is the newer one, but the old file may hold owned objects that have none.
                await InOneEntryAsync(
                    () => ImportEmbeddedOwnedAsync(entity, descriptor, legacyRecord.Payload, cancellationToken),
                    cancellationToken);
                await RemoveImportedAsync(descriptor, legacyRecord.RecordId, cancellationToken);
                continue;
            }

            await InOneEntryAsync(
                async () =>
                {
                    await WriteEntityAsync(
                        entity,
                        descriptor,
                        ignoredRecordIds: null,
                        updateEntry: null,
                        cancellationToken,
                        legacyRecord.Payload);
                    await ImportEmbeddedOwnedAsync(entity, descriptor, legacyRecord.Payload, cancellationToken);
                },
                cancellationToken);
            currentRecordIds.Add(await ResolveRecordIdAsync(descriptor, keyValues, cancellationToken));
            await RemoveImportedAsync(descriptor, legacyRecord.RecordId, cancellationToken);
            imported++;
        }

        return imported;
    }

    // What a record of the old layout brings, also the removal of its file, is one journal entry: a stop in between
    // would leave an owner that the next import takes for done.
    private async Task InOneEntryAsync(Func<Task> write, CancellationToken cancellationToken)
    {
        var alone = _commitEachOperation;
        _commitEachOperation = false;
        try
        {
            await write();
            if (alone)
                await CommitAsync(cancellationToken);
        }
        finally
        {
            _commitEachOperation = alone;
        }
    }

    // A record of the old layout holds its owned objects inside itself; they get records of their own here. An owned
    // object that has a record already is the newer one and stays.
    private async Task ImportEmbeddedOwnedAsync(
        object owner,
        JsonColdStoreEntityDescriptor descriptor,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (descriptor.OwnedNavigations.Count == 0)
            return;

        using var document = JsonDocument.Parse(payload);
        await ImportEmbeddedOwnedAsync(owner, descriptor, document.RootElement, cancellationToken);
    }

    private async Task ImportEmbeddedOwnedAsync(
        object owner,
        JsonColdStoreEntityDescriptor descriptor,
        JsonElement json,
        CancellationToken cancellationToken)
    {
        foreach (var navigation in descriptor.OwnedNavigations)
        {
            if (!TryGetJsonProperty(json, navigation.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;

            var target = _modelDescriptor.FindEntity(navigation.TargetEntityName) with { IsSharedType = false };
            JsonElement[] items = navigation.IsCollection ? [.. value.EnumerateArray()] : [value];
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (var position = 0; position < items.Length; position++)
            {
                var item = items[position];
                if (item.ValueKind == JsonValueKind.Null)
                    continue;

                var owned = DeserializeEntity(Encoding.UTF8.GetBytes(item.GetRawText()), target)
                    ?? throw new InvalidDataException(
                        $"An owned object of '{descriptor.EntityName}.{navigation.Name}' in the old layout can't be read.");
                for (var part = 0; part < navigation.ForeignKeyPropertyNames.Count; part++)
                {
                    target.FindProperty(navigation.ForeignKeyPropertyNames[part]).SetValue(
                        owned,
                        descriptor.FindProperty(navigation.PrincipalKeyPropertyNames[part]).GetValue(owner));
                }

                // An item that the old record gives no Id is numbered by its place in the list.
                foreach (var name in target.Key.PropertyNames.Except(navigation.ForeignKeyPropertyNames))
                {
                    var property = target.FindProperty(name);
                    var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                    if (!TryGetJsonProperty(item, name, out _)
                        && (type == typeof(int) || type == typeof(long) || type == typeof(short)))
                    {
                        property.SetValue(owned, Convert.ChangeType(position + 1, type, CultureInfo.InvariantCulture));
                    }
                }

                if (!keys.Add(string.Join('\u001F', target.Key.GetKeyValues(owned))))
                {
                    throw new InvalidDataException(
                        $"Two items of '{descriptor.EntityName}.{navigation.Name}' in one record of the old layout "
                        + "have the same key.");
                }

                var (stored, _) = await FindRecordIdAsync(target, target.Key.GetKeyValues(owned), cancellationToken);
                if (stored is null || !_session.Records.RecordExists(target.EntityName, stored))
                    await WriteEntityAsync(owned, target, ignoredRecordIds: null, cancellationToken);
                await ImportEmbeddedOwnedAsync(owned, target, item, cancellationToken);
            }
        }
    }

    private async Task<int> ImportLegacySharedRowsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (!_session.LegacyRecords.SharedRowsDocumentExists(descriptor))
            return 0;

        var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            currentRecordIds.Add(record.RecordId);
        }

        var legacyRows = new List<JsonColdStoreLegacySharedRow>();
        await foreach (var legacyRow in _session.LegacyRecords.ReadAllSharedRowsAsync(
            descriptor,
            cancellationToken))
        {
            legacyRows.Add(legacyRow);
        }

        var imported = 0;
        foreach (var legacyRow in legacyRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (stored, _) = await FindRecordIdAsync(
                descriptor, descriptor.Key.GetKeyValues(legacyRow.Entity), cancellationToken);
            if (stored is not null && currentRecordIds.Contains(stored))
                continue;

            await WriteEntityAsync(
                legacyRow.Entity,
                descriptor,
                ignoredRecordIds: null,
                updateEntry: null,
                cancellationToken,
                legacyRow.Source);
            currentRecordIds.Add(legacyRow.RecordId);
            imported++;
        }

        if (JsonColdStoreHeads.Applies(_session.Options))
        {
            _session.LegacyRecords.StageDeleteSharedRows(_batch, descriptor);
            await CommitIfStandaloneAsync(cancellationToken);
        }
        else
        {
            _session.LegacyRecords.DeleteSharedRowsIfExists(descriptor);
        }

        _sharedRows.Remove(descriptor.EntityName);

        return imported;
    }

    // Where the old-layout files are listed, the file and its line go in one save.
    private async Task RemoveImportedAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        if (!JsonColdStoreHeads.Applies(_session.Options))
        {
            _session.LegacyRecords.DeleteRecordIfExists(descriptor, recordId);
            return;
        }

        _session.LegacyRecords.StageDelete(_batch, descriptor, recordId);
        await CommitIfStandaloneAsync(cancellationToken);
    }

    private static void AddEntityToIndexBuckets(
        Dictionary<JsonColdStoreIndexDescriptor, Dictionary<string, List<string>>> bucketsByIndex,
        object entity,
        string recordId)
    {
        foreach (var (index, buckets) in bucketsByIndex)
        {
            var indexKey = index.CreateIndexKeyFromEntity(entity);
            if (!buckets.TryGetValue(indexKey, out var recordIds))
            {
                recordIds = [];
                buckets[indexKey] = recordIds;
            }

            if (!recordIds.Contains(recordId, StringComparer.Ordinal))
                recordIds.Add(recordId);
        }
    }

    internal async Task<JsonColdStoreEntityVerificationResult> VerifyEntitiesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var verifiedRecords = 0;
        var verifiedLegacyRecords = 0;
        var verifiedIndexes = 0;
        var caseOnly = new List<string>();

        var keyOwners = new Dictionary<string, (string Entity, string RecordId)>(StringComparer.Ordinal);
        var uniqueOwners = new Dictionary<string, (string Entity, string RecordId)>(StringComparer.Ordinal);
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentRecords = new List<JsonColdStoreVerifiedEntityRecord>();
            var indexRecords = new List<JsonColdStoreVerifiedEntityRecord>();
            var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);
            var recordOfKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var fileNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var edits = TracksHandEdits
                ? await FindHandEditsAsync(descriptor, Look.Everything, cancellationToken)
                : new HandEdits();
            var changed = edits.Changed.Select(record => record.RecordId).ToHashSet(StringComparer.Ordinal);

            await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
                descriptor.EntityName,
                cancellationToken))
            {
                var entity = VerifyRecord(record, descriptor);
                var names = JsonColdStoreRecordNames.ForEntity(_session.Options, descriptor.EntityName);
                var fileName = names.Name(record.RecordId);
                if (!fileNames.TryAdd(fileName, fileName))
                {
                    var folder = $"entities/{names.Folder}/records/";
                    caseOnly.Add($"{folder}{fileNames[fileName]} and {folder}{fileName}");
                }

                var identity = descriptor.Key.ReadsBackExactly()
                    ? JsonColdStoreKeyNames.Identity(descriptor, entity)
                    : record.RecordId;
                if (!recordOfKey.TryAdd(identity, record.RecordId))
                    throw new InvalidDataException(
                        KeyStoredTwice(_session.Options, descriptor, recordOfKey[identity], record.RecordId).Message);
                if (record.PlainFilePath is not null)
                    paths[record.RecordId] = record.PlainFilePath;
                VerifyHierarchyOwnership(descriptor, record.RecordId, entity, keyOwners, uniqueOwners);
                var verifiedRecord = new JsonColdStoreVerifiedEntityRecord(record.RecordId, entity);
                currentRecords.Add(verifiedRecord);
                indexRecords.Add(verifiedRecord);
                currentRecordIds.Add(record.RecordId);
                verifiedRecords++;
            }

            await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
                descriptor,
                cancellationToken))
            {
                var entity = VerifyPayload(legacyRecord.Payload, descriptor);
                if (!currentRecordIds.Contains(legacyRecord.RecordId))
                    indexRecords.Add(new JsonColdStoreVerifiedEntityRecord(legacyRecord.RecordId, entity));

                verifiedLegacyRecords++;
            }

            if (TracksHandEdits)
                await VerifyUniqueHandEditsAsync(descriptor, indexRecords, paths, changed, cancellationToken);

            // Indexes follow changed and deleted records at the next save; queries answer for them without it.
            var excluded = changed.Concat(edits.Deleted).ToHashSet(StringComparer.Ordinal);
            var requireCurrentIndexes = currentRecords.Count > 0
                && (currentRecords.Any(record => !excluded.Contains(record.RecordId))
                    || !TracksHandEdits
                    || await HasSavedDocumentsAsync(descriptor.EntityName, cancellationToken));
            verifiedIndexes += await VerifyIndexesAsync(
                descriptor,
                [.. indexRecords.Where(record => !excluded.Contains(record.RecordId))],
                excluded,
                requireCurrentIndexes,
                cancellationToken);
        }

        return new JsonColdStoreEntityVerificationResult(
            verifiedRecords,
            verifiedLegacyRecords,
            verifiedIndexes,
            caseOnly);
    }

    // Over a hierarchy, one key and one value of a unique index belong to one record. A store of version
    // 0.2.0 may hold the same key, or the same unique value, under two types of a hierarchy.
    private void VerifyHierarchyOwnership(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        object? entity,
        Dictionary<string, (string Entity, string RecordId)> keyOwners,
        Dictionary<string, (string Entity, string RecordId)> uniqueOwners)
    {
        if (descriptor.HierarchyEntityNames.Count <= 1)
            return;

        var keyName = string.Join(
            '\u001F',
            descriptor.HierarchyEntityNames[0],
            entity is null || !descriptor.Key.ReadsBackExactly() ? recordId : JsonColdStoreKeyNames.Identity(descriptor, entity));
        if (keyOwners.TryGetValue(keyName, out var owner) && !string.Equals(owner.Entity, descriptor.EntityName, StringComparison.Ordinal))
        {
            var key = entity is null ? descriptor.Key.Show(recordId) : descriptor.Key.ShowKey(descriptor.Key.GetKeyValues(entity));
            throw new InvalidDataException(
                KeyInTwoTypes(_session.Options, key, owner, (descriptor.EntityName, recordId)).Message);
        }

        keyOwners[keyName] = (descriptor.EntityName, recordId);
        if (entity is null)
            return;

        foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
        {
            var uniqueName = string.Join('\u001F', index.DeclaringEntityName, index.StorageName, index.CreateIndexKeyFromEntity(entity));
            if (uniqueOwners.TryGetValue(uniqueName, out var other)
                && !string.Equals(other.Entity, descriptor.EntityName, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"The unique index '{index.StorageName}' holds one value for two records of one hierarchy: "
                    + $"'{RecordFile(_session.Options, other)}' of '{other.Entity}' and "
                    + $"'{RecordFile(_session.Options, (descriptor.EntityName, recordId))}' of "
                    + $"'{descriptor.EntityName}'. "
                    + "Version 0.2.0 allowed this. Change or delete one of the two records, then call VerifyJsonColdStoreAsync.");
            }

            uniqueOwners[uniqueName] = (descriptor.EntityName, recordId);
        }
    }

    private async Task<int> VerifyIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<JsonColdStoreVerifiedEntityRecord> indexRecords,
        IReadOnlySet<string> excluded,
        bool requireCurrentIndexes,
        CancellationToken cancellationToken)
    {
        var verifiedIndexes = 0;
        var indexedRecordIds = indexRecords
            .Select(record => record.RecordId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var index in descriptor.Indexes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_indexStore.DocumentExists(descriptor.EntityName, index.StorageName))
            {
                if (requireCurrentIndexes)
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' is missing. "
                        + "Rebuild JSONColdStore indexes before verification can complete.");
                }

                continue;
            }

            IReadOnlyDictionary<string, IReadOnlyList<string>> actualBuckets = (await _indexStore.ReadBucketsAsync(
                    descriptor.EntityName,
                    index.StorageName,
                    cancellationToken))
                .Select(pair => (pair.Key, Ids: (IReadOnlyList<string>)pair.Value.Where(id => !excluded.Contains(id)).ToArray()))
                .Where(pair => pair.Ids.Count > 0)
                .ToDictionary(pair => pair.Key, pair => pair.Ids, StringComparer.Ordinal);

            foreach (var recordId in actualBuckets.Values.SelectMany(recordIds => recordIds).Distinct(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (indexedRecordIds.Contains(recordId))
                    continue;

                throw new InvalidDataException(
                    $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' "
                    + $"references missing record '{FileName(descriptor.EntityName, recordId)}'.");
            }

            var expectedBuckets = CreateExpectedIndexBuckets(index, indexRecords);
            if (!IndexBucketsEqual(expectedBuckets, actualBuckets))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' "
                    + "does not match current record values. Rebuild JSONColdStore indexes before verification can complete.");
            }

            verifiedIndexes++;
        }

        return verifiedIndexes;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> CreateExpectedIndexBuckets(
        JsonColdStoreIndexDescriptor index,
        IReadOnlyList<JsonColdStoreVerifiedEntityRecord> currentRecords)
    {
        var buckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var record in currentRecords)
        {
            var indexKey = index.CreateIndexKeyFromEntity(record.Entity);
            if (!buckets.TryGetValue(indexKey, out var recordIds))
            {
                recordIds = [];
                buckets[indexKey] = recordIds;
            }

            recordIds.Add(record.RecordId);
        }

        return buckets
            .Where(pair => pair.Value.Count > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);
    }

    private static bool IndexBucketsEqual(
        IReadOnlyDictionary<string, IReadOnlyList<string>> expected,
        IReadOnlyDictionary<string, IReadOnlyList<string>> actual)
    {
        if (expected.Count != actual.Count)
            return false;

        foreach (var expectedBucket in expected)
        {
            if (!actual.TryGetValue(expectedBucket.Key, out var actualRecordIds))
                return false;
            if (!expectedBucket.Value.SequenceEqual(actualRecordIds, StringComparer.Ordinal))
                return false;
        }

        return true;
    }

    private async Task<IReadOnlyList<string>> ReadRangeRecordIdsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints,
        CancellationToken cancellationToken)
    {
        var buckets = await _indexStore.ReadBucketsAsync(
            descriptor.EntityName,
            index.StorageName,
            cancellationToken);

        return buckets
            .Where(bucket => ShouldReadRangeBucket(index, bucket.Key, constraints))
            .SelectMany(bucket => bucket.Value)
            .Where(recordId => !string.IsNullOrWhiteSpace(recordId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<TEntity>> ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<string> recordIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var results = new List<TEntity>();
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        var (candidateIds, changed) = await WithHandEditsAsync(descriptor, recordIds, cancellationToken);

        foreach (var recordId in candidateIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await ReadIndexedRecordAsync(descriptor, recordId, changed, cancellationToken);
            if (record is null)
                continue;

            var entity = (TEntity?)DeserializeEntity(record, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(recordId);
                results.Add(entity);
            }
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            var entity = (TEntity?)DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null)
                results.Add(entity);
        }

        return results;
    }

    private static bool ShouldReadRangeBucket(
        JsonColdStoreIndexDescriptor index,
        string bucketKey,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints)
    {
        // A converter need not keep the order of the values, so a converted index names every record for a range.
        if (index.Properties.Any(property => property.IsConverted))
            return true;

        if (string.Equals(bucketKey, "<null>", StringComparison.Ordinal))
            return false;

        var propertyType = index.Properties[0].ClrType;
        if (!TryConvertRangeOperand(bucketKey, propertyType, out var bucketValue, exact: false))
            return true;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        foreach (var constraint in constraints)
        {
            if (!TryConvertRangeOperand(constraint.IndexValue, propertyType, out var comparisonValue, exact: true))
                return true;

            var operatorType = constraint.OperatorType;
            if (targetType == typeof(DateTime) || targetType == typeof(DateTimeOffset))
            {
                // The index text of these types stops at whole seconds, so the bound is cut to them too and
                // is inclusive; the filter that runs over what is read decides the fractions.
                comparisonValue = TruncateToSeconds(comparisonValue);
                operatorType = operatorType switch
                {
                    ExpressionType.GreaterThan => ExpressionType.GreaterThanOrEqual,
                    ExpressionType.LessThan => ExpressionType.LessThanOrEqual,
                    _ => operatorType,
                };
            }

            var comparison = bucketValue.CompareTo(comparisonValue);
            if (!SatisfiesRangeConstraint(comparison, operatorType))
                return false;
        }

        return true;
    }

    private static IComparable TruncateToSeconds(IComparable value) =>
        value switch
        {
            DateTime dateTime => new DateTime(dateTime.Ticks - dateTime.Ticks % TimeSpan.TicksPerSecond),
            DateTimeOffset dateTimeOffset => new DateTimeOffset(
                dateTimeOffset.Ticks - dateTimeOffset.Ticks % TimeSpan.TicksPerSecond,
                dateTimeOffset.Offset),
            _ => value,
        };

    private static bool SatisfiesRangeConstraint(int comparison, ExpressionType operatorType) =>
        operatorType switch
        {
            ExpressionType.GreaterThan => comparison > 0,
            ExpressionType.GreaterThanOrEqual => comparison >= 0,
            ExpressionType.LessThan => comparison < 0,
            ExpressionType.LessThanOrEqual => comparison <= 0,
            _ => true,
        };

    private static bool TryConvertRangeOperand(
        object? value,
        Type propertyType,
        out IComparable comparable,
        bool exact)
    {
        comparable = default!;
        if (value is null)
            return false;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (string.Equals(text, "<null>", StringComparison.Ordinal))
            return false;

        try
        {
            object converted;
            if (targetType == typeof(DateTime))
            {
                converted = value is DateTime dateTime
                    ? dateTime
                    : DateTime.Parse(text!, CultureInfo.InvariantCulture);
            }
            else if (targetType == typeof(DateTimeOffset))
            {
                converted = value is DateTimeOffset dateTimeOffset
                    ? dateTimeOffset
                    : DateTimeOffset.Parse(text!, CultureInfo.InvariantCulture);
            }
            else if (targetType == typeof(Guid))
            {
                converted = value is Guid guid
                    ? guid
                    : Guid.Parse(text!);
            }
            else if (targetType.IsEnum)
            {
                converted = value is string enumText
                    ? Enum.Parse(targetType, enumText)
                    : Enum.ToObject(targetType, value);
            }
            else
            {
                converted = value.GetType() == targetType
                    ? value
                    : Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);

                // A searched number that the property's type can't hold as it is (2.5 for an int) is not
                // rounded into a bound: that would drop rows. The caller then reads every bucket.
                if (exact && value is not string && !JsonColdStoreIndexLookup.RoundTrips(converted, value))
                    return false;
            }

            if (converted is not IComparable convertedComparable)
                return false;

            comparable = convertedComparable;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static object VerifyRecord(
        JsonColdStoreRecord record,
        JsonColdStoreEntityDescriptor descriptor) =>
        VerifyPayload(DeserializeEntity(record, descriptor), descriptor);

    private static object VerifyPayload(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor) =>
        VerifyPayload(DeserializeEntity(payload, descriptor), descriptor);

    private static object VerifyPayload(
        object? entity,
        JsonColdStoreEntityDescriptor descriptor)
    {
        if (entity is null)
            throw new InvalidDataException(
                $"The JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");

        return entity;
    }

    internal async Task DeleteEntityAsync(
        object entity,
        Type entityType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await DeleteEntityAsync(entity, descriptor, cancellationToken);
    }

    internal async Task DeleteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken = default,
        IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await BuildMissingIndexFilesAsync(descriptor, cancellationToken);
        var recordId = await ResolveRecordIdAsync(descriptor, descriptor.Key.GetKeyValues(entity, updateEntry), cancellationToken);

        _session.Records.StageRecordDelete(_batch, descriptor.EntityName, recordId);
        await _hashStore.RemoveAsync(descriptor.EntityName, recordId, cancellationToken);
        if (TracksHandEdits)
            await _stampStore.RemoveAsync(descriptor.EntityName, recordId, cancellationToken);
        await RemoveIndexesAsync(descriptor, recordId, cancellationToken);
        await StageLegacyRecordDeleteAsync(
            descriptor,
            recordId,
            descriptor.Key.GetKeyValues(entity, updateEntry),
            underEveryName: true,
            cancellationToken);
        await CommitIfStandaloneAsync(cancellationToken);
    }

    // The old layout's files of a saved or deleted key go in the same save: one left behind, also one that spells
    // the key in another way, would be brought over later. A file that holds another key is a record of its own.
    private async Task StageLegacyRecordDeleteAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        IReadOnlyList<object?> keyValues,
        bool underEveryName,
        CancellationToken cancellationToken)
    {
        if (!_session.LegacyRecords.EntityHasRecords(descriptor))
            return;

        var candidates = new HashSet<string>(StringComparer.Ordinal) { recordId };
        if (underEveryName && !descriptor.Key.NeverEncodedName)
        {
            var names = JsonColdStoreKeyNames.For(descriptor.Key, keyValues);
            if (names.OldId is { } oldId)
                candidates.Add(oldId);
            candidates.Add(names.ExactId);
            if (JsonColdStoreKeyNames.HasSeveralSpellings(descriptor.Key))
                candidates.UnionWith(OtherSpellings(descriptor, keyValues));
        }

        foreach (var candidate in candidates)
        {
            if (!_session.LegacyRecords.RecordExists(descriptor, candidate))
                continue;

            // A file that can't be opened or decrypted stops the save.
            var payload = await _session.LegacyRecords.ReadRecordAsync(descriptor, candidate, cancellationToken);
            bool goes;
            try
            {
                goes = HoldsKey(descriptor, DeserializeEntity(payload, descriptor), payload, keyValues);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                // Not readable as a record: the file under the record's own name goes, as before.
                goes = string.Equals(candidate, recordId, StringComparison.Ordinal);
            }

            if (goes)
                _session.LegacyRecords.StageDelete(_batch, descriptor, candidate);
        }
    }

    internal Task LoadModelStateAsync(CancellationToken cancellationToken = default) =>
        EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);

    /// <summary>Brings the store in line with the live model.</summary>
    internal Task SynchronizeModelAsync(CancellationToken cancellationToken = default) =>
        EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);

    /// <summary>
    /// Whether the index on the property cannot be trusted because the model changed since the
    /// store's files were last arranged for it.
    /// </summary>
    internal bool IsIndexStale(JsonColdStoreEntityDescriptor descriptor, JsonColdStoreIndexDescriptor index) =>
        _staleIndexes.Contains(StaleKey(descriptor, index));

    internal bool IsIndexStale(JsonColdStoreEntityDescriptor descriptor, string propertyName) =>
        descriptor.Indexes.Any(index =>
            index.PropertyNames.Length == 1
            && string.Equals(index.PropertyNames[0], propertyName, StringComparison.Ordinal)
            && _staleIndexes.Contains(StaleKey(descriptor, index)));

    private static string StaleKey(JsonColdStoreEntityDescriptor descriptor, JsonColdStoreIndexDescriptor index) =>
        descriptor.EntityName + "\u001F" + index.StorageName;

    /// <summary>
    /// Compares the live model with <c>_model.json</c>. A writer brings the files in line with the
    /// live model, in the same journal entry as the write that follows: indexes that are new or whose
    /// definition changed are built from the records, indexes the model no longer has are deleted,
    /// and <c>_model.json</c> is rewritten. A reader never writes; it only notes which indexes it
    /// must not use, so its queries scan instead. The model never stops the store from opening.
    /// A changed key makes the old records fail the file-name check when read, and a renamed entity
    /// type starts empty because its records live under the old name.
    /// </summary>
    private async Task EnsureModelCatalogAsync(
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        if (createIfMissing)
        {
            if (_modelCatalogValidatedForWrites)
                return;

            if (!_importsBeforeConverting)
                await ConvertStoredValuesAsync(cancellationToken);
            await RebuildIndexesOfOldStoreAsync(cancellationToken);
            if (_batch.ModelCatalogInLine)
            {
                _modelCatalogValidatedForReads = true;
                _modelCatalogValidatedForWrites = true;
                return;
            }
        }
        else if (_modelCatalogValidatedForReads || _modelCatalogValidatedForWrites)
        {
            return;
        }
        else if (_session.Metadata.IndexesNeedRebuild)
        {
            // Not rebuilt yet: no index of this store is used, queries read the records.
            foreach (var entity in _modelDescriptor.Entities)
            {
                foreach (var index in entity.Indexes)
                    _staleIndexes.Add(StaleKey(entity, index));
            }
        }

        var live = JsonColdStoreModelSnapshot.FromDescriptor(_modelDescriptor);
        var stored = await _modelCatalog.ReadStoredAsync(cancellationToken);
        var catalogExists = stored is not null;
        if (stored is not null)
            ThrowIfConvertedValuesLostTheirConverter(stored);
        if (stored is null)
        {
            if (createIfMissing)
            {
                _batch.Stage(JsonColdStoreModelCatalog.ModelFileSegments, _modelCatalog.CreateDocumentBytes(live, converted: MarksToWrite(stored)));
                await CommitIfStandaloneAsync(cancellationToken);
                catalogExists = true;
            }
        }
        else if (!string.Equals(stored.ModelHash, JsonColdStoreModelCatalog.ComputeHash(live), StringComparison.Ordinal)
            // A type that got its first converted value changes no model, only the marks.
            || (createIfMissing && !MarksToWrite(stored).ToHashSet().SetEquals(stored.ConvertedProperties ?? [])))
        {
            if (createIfMissing)
                await SynchronizeIndexesAsync(stored, live, cancellationToken);
            else
                FindStaleIndexes(stored.Model);
        }

        if (catalogExists)
            _modelCatalogValidatedForReads = true;
        if (createIfMissing)
        {
            _modelCatalogValidatedForWrites = true;
            _batch.ModelCatalogInLine = _batch.KeepsDocuments;
        }
    }

    private static bool IndexIsRecorded(
        JsonColdStoreModelSnapshot stored,
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index)
    {
        var entity = stored.Entities.FirstOrDefault(candidate =>
            string.Equals(candidate.EntityName, descriptor.EntityName, StringComparison.Ordinal));
        // Without the assembly parts: a version in the name of a generic property type doesn't change the index.
        var types = index.Properties
            .Select(property => JsonColdStoreEntityNames.WithoutAssemblyParts(property.ClrType.FullName ?? property.ClrType.Name))
            .ToArray();
        return entity is not null
            && entity.Indexes.Any(recorded =>
                recorded.IsUnique == index.IsUnique
                && recorded.PropertyNames.SequenceEqual(index.PropertyNames, StringComparer.Ordinal)
                && recorded.PropertyTypeNames.Select(JsonColdStoreEntityNames.WithoutAssemblyParts)
                    .SequenceEqual(types, StringComparer.Ordinal));
    }

    /// <summary>
    /// An index file that is gone while the entity has records is built whole from them, in this
    /// save's journal entry and before the save touches the entity, so the save never starts a new
    /// file with its own record alone. A duplicate in a unique index refuses the save.
    /// </summary>
    private async Task BuildMissingIndexFilesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (!_entitiesWithCheckedIndexFiles.Add(descriptor.EntityName))
            return;

        var missing = descriptor.Indexes
            .Where(index => !_indexStore.DocumentExists(descriptor.EntityName, index.StorageName))
            .ToArray();
        if (missing.Length > 0
            && (_session.Records.EntityHasRecords(descriptor.EntityName)
                || _session.LegacyRecords.EntityHasRecords(descriptor)))
            await BuildIndexesAsync(descriptor, missing, enforceUnique: true, cancellationToken);
    }

    private bool IndexNeedsBuilding(
        JsonColdStoreModelSnapshot stored,
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index) =>
        !IndexIsRecorded(stored, descriptor, index)
        || (!_indexStore.DocumentExists(descriptor.EntityName, index.StorageName)
            && _session.Records.EntityHasRecords(descriptor.EntityName));

    private void FindStaleIndexes(JsonColdStoreModelSnapshot stored)
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            foreach (var index in descriptor.Indexes.Where(index => IndexNeedsBuilding(stored, descriptor, index)))
                _staleIndexes.Add(StaleKey(descriptor, index));
        }
    }

    private async Task SynchronizeIndexesAsync(
        JsonColdStoreModelDocument stored,
        JsonColdStoreModelSnapshot live,
        CancellationToken cancellationToken)
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var toBuild = descriptor.Indexes
                .Where(index => IndexNeedsBuilding(stored.Model, descriptor, index))
                .ToArray();
            if (toBuild.Length > 0)
                await BuildIndexesAsync(descriptor, toBuild, enforceUnique: true, cancellationToken);

            StageRemovedIndexDeletes(descriptor);
        }

        _batch.Stage(
            JsonColdStoreModelCatalog.ModelFileSegments,
            _modelCatalog.CreateDocumentBytes(live, stored.CreatedAt, MarksToWrite(stored)));
        await CommitIfStandaloneAsync(cancellationToken);
    }

    /// <summary>Deletes index files of the entity that no index in the live model uses.</summary>
    private void StageRemovedIndexDeletes(JsonColdStoreEntityDescriptor descriptor)
    {
        var directory = JsonColdStorePathValidator.GetSafeChildPath(
            _session.Options.DatabaseDirectory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(descriptor.EntityName),
            "indexes");
        if (!JsonColdStoreFileSystem.DirectoryExists(directory))
            return;

        var live = descriptor.Indexes
            .Select(index => JsonColdStoreNameEncoder.EncodePathSegment(index.StorageName) + ".json")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (live.Contains(name))
                continue;

            _batch.Delete(
            [
                "entities",
                JsonColdStoreNameEncoder.EncodePathSegment(descriptor.EntityName),
                "indexes",
                name,
            ]);
        }
    }

    private async Task UpsertIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes)
        {
            await _indexStore.UpsertAsync(
                descriptor.EntityName,
                index.StorageName,
                index.CreateIndexKeyFromEntity(entity, updateEntry),
                recordId,
                cancellationToken);
        }
    }

    private Task EnsureUniqueIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken) =>
        EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    private async Task EnsureUniqueIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IReadOnlySet<string>? ignoredRecordIds,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
        {
            var indexKey = index.CreateIndexKeyFromEntity(entity, updateEntry);
            var currentRecordIds = await _indexStore.ReadRecordIdsAsync(
                descriptor.EntityName,
                index.StorageName,
                indexKey,
                cancellationToken);

            foreach (var currentRecordId in currentRecordIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSameRecord(currentRecordId, recordId)
                    || IsIgnoredRecord(currentRecordId, ignoredRecordIds))
                {
                    continue;
                }

                if (_session.Records.RecordExists(descriptor.EntityName, currentRecordId, _batch))
                    ThrowUniqueIndexConflict(descriptor, index);
            }

            ThrowIfHandEditHoldsValue(descriptor, index, indexKey, recordId, ignoredRecordIds);

            await EnsureUniqueInOtherTypesAsync(descriptor, index, indexKey, cancellationToken);
            await EnsureLegacyUniqueIndexAsync(
                descriptor,
                index,
                recordId,
                indexKey,
                ignoredRecordIds,
                cancellationToken);
        }
    }

    // A unique index declared on a base type holds over the whole hierarchy: another type of it that has the
    // same index must not hold the value either (one table would refuse it).
    private async Task EnsureUniqueInOtherTypesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        CancellationToken cancellationToken)
    {
        foreach (var other in _modelDescriptor.TypesOfHierarchy(descriptor))
        {
            var otherIndex = other.Indexes.FirstOrDefault(candidate => candidate.IsUnique
                && candidate.StorageName == index.StorageName
                && candidate.DeclaringEntityName == index.DeclaringEntityName);
            if (otherIndex is null
                || string.Equals(other.EntityName, descriptor.EntityName, StringComparison.Ordinal))
            {
                continue;
            }

            // As for the saved type itself: a missing index file is built from the records first.
            await BuildMissingIndexFilesAsync(other, cancellationToken);
            var recordIds = await _indexStore.ReadRecordIdsAsync(
                other.EntityName,
                index.StorageName,
                indexKey,
                cancellationToken);
            IReadOnlySet<string>? ignored = null;
            if (PendingReplacedRecordIds?.TryGetValue(other.EntityName, out var replaced) == true)
                ignored = replaced;

            foreach (var recordId in recordIds)
            {
                if (IsIgnoredRecord(recordId, ignored))
                    continue;

                if (_session.Records.RecordExists(other.EntityName, recordId, _batch))
                    ThrowUniqueIndexConflict(other, index);
            }

            ThrowIfHandEditHoldsValue(other, otherIndex, indexKey, recordId: string.Empty, ignored);

            // Records of the other type still in the old layout. None of them is the record being saved.
            await EnsureLegacyUniqueIndexAsync(
                other,
                otherIndex,
                recordId: string.Empty,
                indexKey,
                ignored,
                cancellationToken);
        }
    }

    private async Task EnsureLegacyUniqueIndexAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string recordId,
        string indexKey,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken)
    {
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (IsSameRecord(legacyRecord.RecordId, recordId)
                || IsIgnoredRecord(legacyRecord.RecordId, ignoredRecordIds))
            {
                continue;
            }

            var legacyEntity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (legacyEntity is not null
                && string.Equals(
                    index.CreateIndexKeyFromEntity(legacyEntity),
                    indexKey,
                    StringComparison.Ordinal))
            {
                ThrowUniqueIndexConflict(descriptor, index);
            }
        }
    }

    private async Task EnsureCurrentIndexAvailableAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        CancellationToken cancellationToken)
    {
        if (_indexStore.DocumentExists(descriptor.EntityName, index.StorageName)
            || !_session.Records.EntityHasRecords(descriptor.EntityName))
        {
            return;
        }

        // Records of a type that was never saved were all put there by hand: they are all read.
        if (TracksHandEdits && !await HasSavedDocumentsAsync(descriptor.EntityName, cancellationToken))
            return;

        throw new InvalidOperationException(
            $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' is missing. "
            + "Rebuild JSONColdStore indexes before using this index.");
    }

    private static bool IsSameRecord(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool IsIgnoredRecord(string recordId, IReadOnlySet<string>? ignoredRecordIds) =>
        ignoredRecordIds?.Contains(recordId) == true;

    // The records this save deletes or writes, per entity type: a unique value one of them held is free for another type.
    internal IReadOnlyDictionary<string, HashSet<string>>? PendingReplacedRecordIds { get; set; }

    // The types whose keys share one key space with this type: every type of its hierarchy.
    internal IReadOnlyList<JsonColdStoreEntityDescriptor> TypesOfHierarchy(JsonColdStoreEntityDescriptor descriptor) =>
        _modelDescriptor.TypesOfHierarchy(descriptor);

    // The types of the hierarchy that hold a record of this key, in the current or in the old layout.
    internal async Task<List<(JsonColdStoreEntityDescriptor Type, string RecordId)>> TypesHoldingKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        CancellationToken cancellationToken = default)
    {
        var holding = new List<(JsonColdStoreEntityDescriptor, string)>();
        foreach (var type in TypesOfHierarchy(descriptor))
        {
            var (recordId, _) = await FindRecordIdAsync(type, keyValues, cancellationToken).ConfigureAwait(false);
            if (recordId is not null)
                holding.Add((type, recordId));
        }

        return holding;
    }

    internal static DbUpdateException DuplicateKey(
        JsonColdStoreEntityDescriptor descriptor,
        IUpdateEntry? entry)
    {
        var message = $"The JSONColdStore entity '{descriptor.EntityName}' already contains a record with the added entity's key.";
        return entry is null
            ? new DbUpdateException(message)
            : new DbUpdateException(message, [entry]);
    }

    private static void ThrowUniqueIndexConflict(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index)
    {
        throw new InvalidOperationException(
            $"The JSONColdStore unique index '{index.StorageName}' for entity '{descriptor.EntityName}' "
            + "already contains the requested value.");
    }

    private async Task AddLegacyIndexResultsAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        HashSet<string> seenRecordIds,
        List<TEntity> results,
        int? maxResults,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            var entity = (TEntity?)DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null && string.Equals(
                    index.CreateIndexKeyFromEntity(entity),
                    indexKey,
                    StringComparison.Ordinal))
            {
                results.Add(entity);
                if (HasReachedLimit(results, maxResults))
                    return;
            }
        }
    }

    private static bool HasReachedLimit<TEntity>(List<TEntity> results, int? maxResults) =>
        maxResults is not null && results.Count >= maxResults.Value;

    private static bool EntityMatchesIndexKey(
        JsonColdStoreIndexDescriptor index,
        object entity,
        string indexKey) =>
        string.Equals(
            index.CreateIndexKeyFromEntity(entity),
            indexKey,
            StringComparison.Ordinal);

    // checkFileName is false where the key a file holds is being compared with another key: on a folder
    // that ignores case the file asked for can be the file of another key.
    private static object? DeserializeEntity(
        JsonColdStoreRecord record,
        JsonColdStoreEntityDescriptor descriptor,
        bool checkFileName = true)
    {
        if (record.PlainFilePath is not null)
            return DeserializePlainEntity(record, descriptor, checkFileName);

        try
        {
            return DeserializeEntity(record.Payload, descriptor);
        }
        catch (Exception ex) when (record.EnvelopeFilePath is not null
            && ex is JsonException or InvalidDataException)
        {
            // A plain file is encrypted as it was, so hand-written text (a byte order mark, comments)
            // or a mistake in it arrives here; the plain reader accepts the first and names the file for the second.
            return DeserializePlainEntity(
                record with
                {
                    Payload = JsonColdStorePlainRecord.ToUtf8Text(record.Payload, record.EnvelopeFilePath!),
                    PlainFilePath = record.EnvelopeFilePath,
                },
                descriptor,
                checkFileName);
        }
    }

    /// <summary>
    /// Reads a record from a plain text file that may have been edited by hand. Every
    /// failure names the file, the line and column, and the property where it is known.
    /// </summary>
    private static object? DeserializePlainEntity(
        JsonColdStoreRecord record,
        JsonColdStoreEntityDescriptor descriptor,
        bool checkFileName = true)
    {
        var filePath = record.PlainFilePath!;
        var positions = new Lazy<Dictionary<string, (int Line, int Column)>>(
            () => JsonColdStorePlainRecord.GetPropertyPositions(record.Payload));
        (int Line, int Column) PositionOf(string name) =>
            positions.Value.TryGetValue(name, out var position)
                ? position
                : positions.Value.GetValueOrDefault(string.Empty, (1, 1));

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(record.Payload, JsonColdStorePlainRecord.ReadOptions);
        }
        catch (JsonException ex)
        {
            throw JsonColdStorePlainRecord.SyntaxError(filePath, ex);
        }

        using (document)
        {
            var root = document.RootElement;
            foreach (var keyProperty in descriptor.Key.Properties)
            {
                if (!TryGetJsonProperty(root, keyProperty.Name, out _))
                {
                    throw JsonColdStorePlainRecord.Error(
                        filePath,
                        PositionOf(string.Empty),
                        $"key property '{keyProperty.Name}' is missing.");
                }
            }

            foreach (var property in descriptor.Properties)
            {
                if (!TryGetJsonProperty(root, property.Name, out var value))
                    continue;

                // A converted property holds a value of its provider type.
                if (value.ValueKind == JsonValueKind.Null && property.IsConverted)
                    continue;

                var problem = JsonColdStorePlainValueCheck.Check(value, property.StoredType);
                if (problem is not null)
                {
                    throw JsonColdStorePlainRecord.Error(
                        filePath,
                        PositionOf(property.Name),
                        $"property '{property.Name}' value "
                        + (descriptor.Key.ShowsValues ? JsonColdStorePlainValueCheck.Describe(value) : $"of kind {value.ValueKind}") + " "
                        + $"cannot be read as {JsonColdStorePlainValueCheck.DescribeType(property.StoredType)}: {problem}.");
                }
            }

            object? entity;
            try
            {
                entity = descriptor.IsReadAsDictionary
                    ? BuildSharedEntity(root, descriptor, tolerateMissing: true)
                    : BuildMappedEntity(root, descriptor);
            }
            catch (JsonException ex)
            {
                var name = GetPropertyNameFromPath(ex.Path);
                throw JsonColdStorePlainRecord.Error(
                    filePath,
                    PositionOf(name),
                    descriptor.Key.ShowsValues
                        ? $"property '{name}' cannot be read: {JsonColdStorePlainRecord.Describe(ex)}"
                        : $"property '{name}' cannot be read.");
            }
            catch (InvalidDataException ex)
            {
                throw JsonColdStorePlainRecord.Error(filePath, PositionOf(string.Empty), ex.Message);
            }

            if (entity is null)
                return null;

            string computedRecordId;
            try
            {
                computedRecordId = JsonColdStoreNameEncoder.IsExactId(record.RecordId)
                    ? JsonColdStoreKeyNames.For(descriptor.Key, descriptor.Key.GetKeyValues(entity)).ExactId
                    : descriptor.CreateRecordIdFromEntity(entity);
            }
            catch (InvalidOperationException ex)
            {
                throw JsonColdStorePlainRecord.Error(filePath, PositionOf(string.Empty), ex.Message);
            }

            // An exact name can't be checked against a key that is not read back as it was written.
            if (JsonColdStoreNameEncoder.IsExactId(record.RecordId) && !descriptor.Key.ReadsBackExactly())
                checkFileName = false;

            if (checkFileName && !string.Equals(computedRecordId, record.RecordId, StringComparison.Ordinal))
            {
                throw JsonColdStorePlainRecord.Error(
                    filePath,
                    PositionOf(string.Empty),
                    descriptor.Key.ShowsValues
                        ? $"the key values give record id '{computedRecordId}' but the file name gives '{record.RecordId}'."
                        : "the key values in the file belong to another file name.");
            }

            if (record.FileHash is not null)
                JsonColdStoreReadState.Remember(entity, record.FileHash);

            return entity;
        }
    }

    private static string GetPropertyNameFromPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith("$.", StringComparison.Ordinal))
            return string.Empty;

        var name = path[2..];
        var end = name.IndexOfAny(['.', '[']);
        return end >= 0 ? name[..end] : name;
    }

    private static object? DeserializeEntity(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor)
    {
        if (!descriptor.IsReadAsDictionary)
            return DeserializeMappedEntity(payload, descriptor);

        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The shared JSONColdStore record for '{descriptor.EntityName}' must be a JSON object.");
        }

        return BuildSharedEntity(document.RootElement, descriptor, tolerateMissing: false);
    }

    private static Dictionary<string, object?> BuildSharedEntity(
        JsonElement root,
        JsonColdStoreEntityDescriptor descriptor,
        bool tolerateMissing)
    {
        JsonColdStoreUnknownNames.ReportOnRead(descriptor, root);
        var entity = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in descriptor.Properties)
        {
            if (!TryGetJsonProperty(root, property.Name, out var value))
            {
                if (!tolerateMissing)
                {
                    throw new InvalidDataException(
                        $"The shared JSONColdStore record for '{descriptor.EntityName}' is missing '{property.Name}'.");
                }

                entity[property.Name] = property.ClrType.IsValueType
                    ? Activator.CreateInstance(property.ClrType)
                    : null;
                continue;
            }

            entity[property.Name] = property.FromStored(value, descriptor.EntityName);
        }

        return entity;
    }

    private static object? DeserializeMappedEntity(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The JSONColdStore record for '{descriptor.EntityName}' must be a JSON object.");
        }

        return BuildMappedEntity(document.RootElement, descriptor);
    }

    // EF makes the instance (constructor binding, init and private setters, backing fields), as it does for
    // any provider; the JSON only carries single property values. A property that is not in the file keeps
    // what the class gives it.
    private static object? BuildEntityThroughEf(
        JsonElement root,
        JsonColdStoreEntityDescriptor descriptor)
    {
        var entityType = descriptor.EntityType!;
        var plan = JsonColdStoreReadPlan.For(entityType);
        var properties = plan.Properties;
        var values = new object?[properties.Length];
        var present = new bool[properties.Length];
        for (var index = 0; index < properties.Length; index++)
        {
            var property = properties[index];
            if (TryGetJsonProperty(root, property.Name, out var json))
            {
                values[index] = descriptor.FindProperty(property.Name).FromStored(json, descriptor.EntityName);
                present[index] = true;
            }
            else if (plan.ConstructorDefaults.TryGetValue(index, out var parameterDefault))
            {
                values[index] = parameterDefault;
            }
            else if (property.ClrType.IsValueType && Nullable.GetUnderlyingType(property.ClrType) is null)
            {
                values[index] = Activator.CreateInstance(property.ClrType);
            }
        }

        var materializationContext = new MaterializationContext(new ValueBuffer(values), descriptor.Context!);
        var consumed = new bool[properties.Length];
        object entity;
        if (plan.UsesConstructor)
        {
            // A class that grew a property since the record was written: the constructor gets the default of its
            // parameter, or of the type, as it does on 0.2.0. Only a key that is not in the file is an error.
            foreach (var index in plan.ConstructorKeys)
            {
                if (!present[index])
                {
                    throw new InvalidDataException(
                        $"The JSONColdStore record for '{descriptor.EntityName}' has no value for the key '{properties[index].Name}'.");
                }
            }

            if (!entityType.GetComplexProperties().Any())
            {
                plan.AddInitialValues(materializationContext, values, present);
                return descriptor.Materializer!.GetMaterializer(entityType)(materializationContext);
            }

            // EF's materializer for this constructor also reads the complex values from a value buffer that
            // holds the complex types' properties; they are read from their own JSON object instead.
            entity = JsonColdStoreComplexValues.ConstructEntity(entityType, properties, values, consumed);
        }
        else
        {
            entity = descriptor.Materializer!.GetEmptyMaterializer(entityType)(materializationContext);
        }

        for (var index = 0; index < properties.Length; index++)
        {
            if (!present[index] || consumed[index])
                continue;

            plan.Setters[index]?.Invoke(entity, values[index]);
        }

        JsonColdStoreComplexValues.ReadInto(entityType, root, entity, descriptor.EntityName);
        return entity;
    }

    private static object? BuildMappedEntity(
        JsonElement root,
        JsonColdStoreEntityDescriptor descriptor)
    {
        JsonColdStoreUnknownNames.ReportOnRead(descriptor, root);
        if (descriptor.Materializer is null || descriptor.EntityType is null || descriptor.Context is null)
        {
            throw new InvalidOperationException(
                $"The JSONColdStore entity '{descriptor.EntityName}' cannot be read: its descriptor was made without a context, "
                + "and EF makes the instance.");
        }

        var built = BuildEntityThroughEf(root, descriptor);
        if (built is not null)
            CaptureShadowPropertyValues(root, descriptor, built);

        return built;
    }

    private static void CaptureShadowPropertyValues(
        JsonElement document,
        JsonColdStoreEntityDescriptor descriptor,
        object entity)
    {
        foreach (var property in descriptor.Properties.Where(property => property.IsShadowProperty))
        {
            if (!TryGetJsonProperty(document, property.Name, out var value))
                continue;

            JsonColdStoreShadowPropertyStore.Set(
                entity,
                property.Name,
                property.FromStored(value, descriptor.EntityName));
        }
    }

    internal static bool TryGetJsonProperty(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
            return true;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Dictionary<string, object>> EnumNameMaps = new();

    // The text the serializer writes for each defined value of an enum (names as changed by
    // [JsonStringEnumMemberName], or flags), mapped to that value, case-sensitively.
    private static Dictionary<string, object> EnumNames(Type enumType) =>
        EnumNameMaps.GetOrAdd(enumType, type =>
        {
            var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var defined in Enum.GetValues(type))
            {
                var text = JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(defined, type, options));
                if (text is not null)
                    map.TryAdd(text, defined);
            }

            return map;
        });

    private static ReadOnlySpan<byte> CompactText(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            value.WriteTo(writer);

        return buffer.WrittenSpan;
    }

    internal static object? ConvertJsonValue(
        JsonElement value,
        Type propertyType,
        string entityName,
        string propertyName)
    {
        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (Nullable.GetUnderlyingType(propertyType) is not null || !propertyType.IsValueType)
                return null;

            throw new InvalidDataException(
                $"The JSONColdStore record for '{entityName}' has null for '{propertyName}', which cannot be null.");
        }

        try
        {
            if (targetType == typeof(string))
                return value.GetString();
            if (value.ValueKind is JsonValueKind.Number)
            {
                if (targetType == typeof(int) && value.TryGetInt32(out var asInt))
                    return asInt;
                if (targetType == typeof(long) && value.TryGetInt64(out var asLong))
                    return asLong;
                if (targetType == typeof(double))
                    return value.GetDouble();
                if (targetType == typeof(decimal) && value.TryGetDecimal(out var asDecimal))
                    return asDecimal;
                if (targetType == typeof(short) && value.TryGetInt16(out var asShort))
                    return asShort;
                if (targetType == typeof(byte) && value.TryGetByte(out var asByte))
                    return asByte;
            }
            else if (targetType == typeof(bool) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }
            if (targetType == typeof(Guid))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetGuid()
                    : JsonSerializer.Deserialize<Guid>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType == typeof(DateTime))
            {
                return value.ValueKind == JsonValueKind.String
                    ? JsonColdStoreDateTimeText.GetDateTime(value)
                    : JsonSerializer.Deserialize<DateTime>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType == typeof(DateTimeOffset))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetDateTimeOffset()
                    : JsonSerializer.Deserialize<DateTimeOffset>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType.IsEnum)
            {
                // Only what the serializer itself gives for it is taken without the serializer: a number that fits
                // the underlying type, or a name the serializer writes for a defined value (exact, as it reads).
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var asNumber))
                {
                    try
                    {
                        return Enum.ToObject(
                            targetType,
                            Convert.ChangeType(asNumber, Enum.GetUnderlyingType(targetType), CultureInfo.InvariantCulture));
                    }
                    catch (OverflowException)
                    {
                        // Out of range: the serializer says so, as before.
                    }
                }
                else if (value.ValueKind == JsonValueKind.String
                    && EnumNames(targetType).TryGetValue(value.GetString()!, out var named))
                {
                    return named;
                }

                return JsonSerializer.Deserialize(value.GetRawText(), targetType, EntityReadJsonOptions);
            }

            // As compact text, the way the record was written before it was read: a value that keeps its raw
            // text (JsonDocument, JsonElement, JsonNode, object, a class holding one) has no file indentation in it.
            return JsonSerializer.Deserialize(CompactText(value), targetType, EntityReadJsonOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                $"The shared JSONColdStore record for '{entityName}' has invalid '{propertyName}'.",
                ex);
        }
    }

    private sealed class NullableGuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? Guid.Empty : reader.GetGuid();

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private async Task RemoveIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes)
        {
            await _indexStore.RemoveAsync(
                descriptor.EntityName,
                index.StorageName,
                recordId,
                cancellationToken);
        }
    }
}

internal sealed record JsonColdStoreStoredKey(object?[] Values, IReadOnlyList<string?> Json);

internal sealed record JsonColdStoreEntityVerificationResult(
    int VerifiedRecords,
    int VerifiedLegacyRecords,
    int VerifiedIndexes,
    IReadOnlyList<string> FileNamesDifferingOnlyInCase);

internal sealed record JsonColdStoreVerifiedEntityRecord(string RecordId, object Entity);

internal sealed record JsonColdStoreRangeConstraint(
    object IndexValue,
    ExpressionType OperatorType);
