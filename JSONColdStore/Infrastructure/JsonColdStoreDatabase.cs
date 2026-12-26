using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreDatabase : IDatabase
{
    private static readonly JsonSerializerOptions EntityWriteJsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreTransactionManager _transactionManager;
    private readonly ICurrentDbContext _currentContext;
    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;

    public JsonColdStoreDatabase(
        IDbContextOptions contextOptions,
        IDbContextTransactionManager transactionManager,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        ICurrentDbContext currentContext)
    {
        ArgumentNullException.ThrowIfNull(contextOptions);
        _currentContext = currentContext ?? throw new ArgumentNullException(nameof(currentContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        _transactionManager = transactionManager as JsonColdStoreTransactionManager
            ?? throw new InvalidOperationException("JSONColdStore transaction services are not configured.");
    }

    public int SaveChanges(IList<IUpdateEntry> entries)
    {
        return SaveChangesAsync(entries).GetAwaiter().GetResult();
    }

    public Task<int> SaveChangesAsync(
        IList<IUpdateEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return SaveChangesInternalAsync(entries, cancellationToken);
    }

    public Func<QueryContext, TResult> CompileQuery<TResult>(Expression query, bool async)
    {
        ArgumentNullException.ThrowIfNull(query);
        return queryContext => JsonColdStoreQueryExecutor.Execute<TResult>(
            _options,
            queryContext,
            query,
            async);
    }

    public Expression<Func<QueryContext, TResult>> CompileQueryExpression<TResult>(Expression query, bool async)
    {
        ArgumentNullException.ThrowIfNull(query);

        var parameter = Expression.Parameter(typeof(QueryContext), "queryContext");
        var body = Expression.Call(
            typeof(JsonColdStoreQueryExecutor),
            nameof(JsonColdStoreQueryExecutor.Execute),
            [typeof(TResult)],
            Expression.Constant(_options),
            parameter,
            Expression.Constant(query, typeof(Expression)),
            Expression.Constant(async));

        return Expression.Lambda<Func<QueryContext, TResult>>(body, parameter);
    }

    private static NotSupportedException Unsupported(string message) =>
        new("JSONColdStore EF provider support is incomplete: " + message);

    /// <summary>
    /// Saves the seed rows of the model in one journal entry that also removes the pending-seed marker,
    /// so a kill leaves all of the rows and no marker, or none of the rows and the marker.
    /// </summary>
    internal Task<int> SaveSeedAsync(
        IList<IUpdateEntry> entries,
        IModel model,
        string[] markerPath,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken) =>
        SaveChangesInternalAsync(entries, cancellationToken, model, markerPath, writerLock);

    private async Task<int> SaveChangesInternalAsync(
        IList<IUpdateEntry> entries,
        CancellationToken cancellationToken,
        IModel? model = null,
        string[]? deleteWithSave = null,
        JsonColdStoreDatabaseLock? heldWriterLock = null)
    {
        if (entries.Count == 0 && deleteWithSave is null)
            return 0;

        var context = entries.Count > 0 ? entries[0].Context : _currentContext.Context;
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(context, model ?? context.Model);
        // Inside a transaction a save does exactly what a save outside one does, into a copy of the transaction's
        // batch; the copy becomes the batch only when the whole save is accepted, and nothing is committed.
        var transaction = deleteWithSave is null ? _transactionManager.CurrentJsonColdStoreTransaction : null;
        var legacyFolders = JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor);
        await using var ownedSession = transaction is not null
            ? null
            : heldWriterLock is null
            ? await JsonColdStoreDatabaseSession.OpenAsync(
                _options,
                acquireWriterLock: true,
                cancellationToken,
                legacyFolders: legacyFolders,
                onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger))
            : await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(
                _options,
                heldWriterLock,
                cancellationToken,
                legacyFolders: legacyFolders,
                onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger));
        var session = ownedSession
            ?? await transaction!.GetSessionAsync(context.Model, modelDescriptor, cancellationToken);
        if (ownedSession is not null)
            JsonColdStoreWriterOpenLog.Report(session, _logger);

        var journalBatch = transaction is not null ? transaction.Batch.Clone() : new JsonColdStoreJournalBatch();
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor, journalBatch);
        // Before any record name of this save is built: values stored before converters were applied are converted.
        await entityStore.ConvertStoredValuesAsync(cancellationToken);
        // Committed on its own, also in a transaction: it moves records, and changes none.
        await new JsonColdStoreEntityRecordStore(session, modelDescriptor).ImportOwnersFromOldLayoutAsync(cancellationToken);
        // Before anything reads a key of an added entry.
        await JsonColdStoreKeyGeneration.AssignAsync(entityStore.Options, entries, modelDescriptor, entityStore, cancellationToken);
        if (deleteWithSave is not null)
        {
            // A seed row whose key is already stored, under any type of its hierarchy (the app saved it itself
            // after a stopped creation), stays as it is; only the missing rows are written.
            var missing = new List<IUpdateEntry>();
            foreach (var entry in entries)
            {
                var descriptor = modelDescriptor.FindEntity(entry.EntityType);
                var holding = await entityStore.TypesHoldingKeyAsync(
                    descriptor,
                    descriptor.Key.GetKeyValues(entry.ToEntityEntry().Entity, entry),
                    cancellationToken);
                if (holding.Count == 0)
                    missing.Add(entry);
            }

            entries = missing;
        }

        entityStore.ReplacedOwnedEntries = JsonColdStoreUnknownNames.ReplacedOwned(entries);

        ThrowIfFolderNameTooLong(entries, modelDescriptor);
        ThrowIfKeyHasHalfCharacter(entries);
        // A transaction holds the writer lock from its start to its commit, so comparing here is enough there.
        await JsonColdStoreConcurrencyTokens.ApplyAsync(entityStore.Options, entries, modelDescriptor, entityStore, cancellationToken);
        ThrowIfRequiredValueMissing(entries);
        // A key type that leaves no trace in its record: refused before anything is written.
        var keyedOperations = JsonColdStoreKeyCheck.Collect(entries, modelDescriptor);
        var checkedOperations = JsonColdStoreKeyCheck.Select(keyedOperations, () => entityStore.FolderIgnoresCase).ToList();
        foreach (var operation in checkedOperations)
            JsonColdStoreKeyCheck.ThrowIfRecordCannotTellTheKey(operation);
        // Before anything of this save is staged: indexes, hashes and stamps of records changed by hand.
        await entityStore.AbsorbHandEditsAsync(
            entries
                .Where(entry => entry.EntityState is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                // Owned records are removed with an owner that is deleted, and before one that is inserted.
                .Select(entry => (
                    modelDescriptor.FindEntity(entry.EntityType),
                    entry.EntityState is EntityState.Added or EntityState.Deleted)),
            _logger,
            cancellationToken);
        var pendingChanges = await CreatePendingChangesAsync(entries, modelDescriptor, entityStore, cancellationToken);
        await RemoveOwnedRecordsAsync(entries, modelDescriptor, entityStore, pendingChanges, cancellationToken);
        var replacedRecordIds = pendingChanges.ReplacedRecordIdsByEntity();
        entityStore.PendingReplacedRecordIds = replacedRecordIds;
        await EnsureInsertedKeysAreNewAsync(pendingChanges, entityStore, cancellationToken);
        await ValidatePendingUniqueIndexesAsync(
            pendingChanges,
            replacedRecordIds,
            entityStore,
            cancellationToken);
        var saved = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (entry.EntityState)
            {
                case EntityState.Added:
                case EntityState.Modified:
                    var entity = entry.ToEntityEntry().Entity;
                    var descriptor = modelDescriptor.FindEntity(entry.EntityType);
                    replacedRecordIds.TryGetValue(descriptor.EntityName, out var ignoredRecordIds);
                    await entityStore.WriteEntityAsync(
                        entity,
                        descriptor,
                        ignoredRecordIds,
                        entry,
                        cancellationToken);
                    saved++;
                    break;

                case EntityState.Deleted:
                    var deletedEntity = entry.ToEntityEntry().Entity;
                    var deletedDescriptor = modelDescriptor.FindEntity(entry.EntityType);
                    await entityStore.DeleteEntityAsync(
                        deletedEntity,
                        deletedDescriptor,
                        cancellationToken,
                        entry);
                    saved++;
                    break;

                default:
                    break;
            }
        }

        if (transaction is not null)
        {
            transaction.Publish(journalBatch, entityStore.Written);
            return saved;
        }

        if (deleteWithSave is not null)
            journalBatch.Delete(deleteWithSave);

        await entityStore.CommitAsync(cancellationToken);
        foreach (var (instance, hash) in entityStore.Written)
            JsonColdStoreReadState.Remember(instance, hash);

        JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);
        return saved;
    }

    // Refused before anything looks at the store for such an entity, with the entry that has it.
    private static void ThrowIfFolderNameTooLong(IEnumerable<IUpdateEntry> entries, JsonColdStoreModelDescriptor modelDescriptor)
    {
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var folderLength = JsonColdStoreNameEncoder.EncodePathSegment(descriptor.EntityName).Length;
            if (folderLength > JsonColdStoreNameEncoder.MaxFileNameLength)
            {
                throw new DbUpdateException(
                    $"The name of the JSONColdStore entity '{descriptor.EntityName}' is too long: its folder name would "
                    + $"have {folderLength} characters, and at most {JsonColdStoreNameEncoder.MaxFileNameLength} are "
                    + "possible. Nothing was saved.",
                    [entry]);
            }
        }
    }

    // Before anything makes a file name of such a key: no name can be made of it.
    private static void ThrowIfKeyHasHalfCharacter(IEnumerable<IUpdateEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var half = entry.EntityType.FindPrimaryKey()?.Properties.FirstOrDefault(property =>
                entry.GetCurrentValue(property) switch
                {
                    string text => JsonColdStoreHalfCharacters.HasLoneSurrogate(text),
                    char character => char.IsSurrogate(character),
                    _ => false,
                });
            if (half is not null)
            {
                throw new DbUpdateException(
                    $"The key property '{half.Name}' of '{entry.EntityType.DisplayName()}' has half of a two-part "
                    + "character, which is stored as another character. Nothing was saved.",
                    [entry]);
            }
        }
    }

    // As EF Core's InMemory provider: an added or changed entity with null in a required property is not saved.
    private static void ThrowIfRequiredValueMissing(IEnumerable<IUpdateEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified))
                continue;

            var missing = entry.EntityType.GetProperties()
                .Where(property => !property.IsNullable && entry.GetCurrentValue(property) is null)
                .Select(property => property.Name)
                .ToArray();
            if (missing.Length == 0)
                continue;

            var shown = JsonColdStoreSensitiveData.IsShown(entry.ToEntityEntry().Context);
            var key = entry.EntityType.FindPrimaryKey()?.Properties
                .Select(property => shown
                    ? property.Name + ": " + Convert.ToString(entry.GetCurrentValue(property), CultureInfo.InvariantCulture)
                    : property.Name);
            throw new DbUpdateException(
                $"Required properties '{string.Join("', '", missing)}' are missing for an instance of entity type "
                + $"'{entry.EntityType.DisplayName()}' with the key value '{{{string.Join(", ", key ?? [])}}}'"
                + (shown ? ". Nothing was saved." : " (EnableSensitiveDataLogging shows the value). Nothing was saved."),
                [entry]);
        }
    }

    // Stages the removal of the owned records of every owner this save removes or inserts, except those
    // the save removes itself. Done before anything else is staged, so that an insert may take their place.
    private static async Task RemoveOwnedRecordsAsync(
        IEnumerable<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStorePendingChanges pendingChanges,
        CancellationToken cancellationToken)
    {
        var owners = new Dictionary<JsonColdStoreEntityDescriptor, List<object?[]>>();
        foreach (var entry in entries)
        {
            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            if (!JsonColdStoreOwnedCleanup.NeedsCleanup(descriptor, entry))
                continue;

            if (!owners.TryGetValue(descriptor, out var keys))
                owners[descriptor] = keys = [];
            keys.Add(descriptor.Key.GetKeyValues(entry.ToEntityEntry().Entity, entry));
        }

        foreach (var (descriptor, keys) in owners)
        {
            var records = await JsonColdStoreOwnedCleanup.FindManyAsync(
                entityStore, modelDescriptor, descriptor, keys, cancellationToken);
            foreach (var record in records)
            {
                if (!pendingChanges.DeletedRecordIdsByEntity.TryGetValue(record.Descriptor.EntityName, out var deleted))
                {
                    deleted = new HashSet<string>(StringComparer.Ordinal);
                    pendingChanges.DeletedRecordIdsByEntity[record.Descriptor.EntityName] = deleted;
                }

                if (!deleted.Add(record.RecordId))
                    continue;

                await entityStore.DeleteEntityAsync(record.Instance, record.Descriptor, cancellationToken);
            }
        }
    }

    // An owned object replaced by another with the same key is an Added entry that shares its identity with
    // the Deleted one, which EF does not hand to the provider: it is an update of the stored record.
    internal static bool IsInsert(IUpdateEntry entry) =>
        entry.EntityState == EntityState.Added && entry.SharedIdentityEntry is null;

    private static async Task<JsonColdStorePendingChanges> CreatePendingChangesAsync(
        IEnumerable<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        CancellationToken cancellationToken)
    {
        var writes = new List<JsonColdStorePendingWrite>();
        var deletedRecordIdsByEntity = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var entity = entry.ToEntityEntry().Entity;
            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var recordId = await entityStore.ResolveRecordIdAsync(
                descriptor, descriptor.Key.GetKeyValues(entity, entry), cancellationToken);

            if (entry.EntityState == EntityState.Deleted)
            {
                if (!deletedRecordIdsByEntity.TryGetValue(descriptor.EntityName, out var deletedRecordIds))
                {
                    deletedRecordIds = new HashSet<string>(StringComparer.Ordinal);
                    deletedRecordIdsByEntity[descriptor.EntityName] = deletedRecordIds;
                }

                deletedRecordIds.Add(recordId);
                continue;
            }

            writes.Add(new JsonColdStorePendingWrite(
                entity,
                entry.EntityType.ClrType,
                descriptor,
                recordId,
                entry));
        }

        return new JsonColdStorePendingChanges(writes, deletedRecordIdsByEntity);
    }

    // An Added entry is an insert: a record already stored under its key makes the save fail instead of
    // replacing that record. A record this save deletes may be added back.
    private static async Task EnsureInsertedKeysAreNewAsync(
        JsonColdStorePendingChanges pendingChanges,
        JsonColdStoreEntityRecordStore entityStore,
        CancellationToken cancellationToken)
    {
        foreach (var write in pendingChanges.Writes)
        {
            if (!IsInsert(write.Entry))
                continue;

            // The keys of all types of a hierarchy are one key space.
            var holding = await entityStore.TypesHoldingKeyAsync(
                write.Descriptor,
                write.Descriptor.Key.GetKeyValues(write.Entity, write.Entry),
                cancellationToken);
            foreach (var (type, recordId) in holding)
            {
                if (!pendingChanges.DeletedRecordIdsByEntity.TryGetValue(type.EntityName, out var deleted)
                    || !deleted.Contains(recordId))
                {
                    throw JsonColdStoreEntityRecordStore.DuplicateKey(write.Descriptor, write.Entry);
                }
            }
        }
    }

    private static async Task ValidatePendingUniqueIndexesAsync(
        JsonColdStorePendingChanges pendingChanges,
        IReadOnlyDictionary<string, HashSet<string>> replacedRecordIds,
        JsonColdStoreEntityRecordStore entityStore,
        CancellationToken cancellationToken)
    {
        var pendingUniqueKeys = new Dictionary<string, JsonColdStorePendingUniqueKey>(
            StringComparer.Ordinal);

        foreach (var write in pendingChanges.Writes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var index in write.Descriptor.Indexes.Where(index => index.IsUnique))
            {
                string indexKey;
                try
                {
                    indexKey = index.CreateIndexKeyFromEntity(write.Entity, write.Entry);
                }
                catch (InvalidOperationException exception) when (exception.InnerException is not null)
                {
                    var key = write.Descriptor.Key.ShowPlainKey(write.Descriptor.Key.GetKeyValues(write.Entity, write.Entry));
                    throw new InvalidOperationException(
                        $"{exception.Message} The record of '{write.Descriptor.EntityName}' with key {key}.",
                        exception);
                }
                var pendingKey = string.Join(
                    '\u001F',
                    index.DeclaringEntityName,
                    index.StorageName,
                    indexKey);

                if (pendingUniqueKeys.TryGetValue(pendingKey, out var existing)
                    && !string.Equals(existing.RecordId, write.RecordId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore unique index '{index.StorageName}' for entity "
                        + $"'{write.Descriptor.EntityName}' contains a duplicate value "
                        + "inside the current SaveChanges batch.");
                }

                pendingUniqueKeys[pendingKey] = new JsonColdStorePendingUniqueKey(write.RecordId);
            }
        }

        foreach (var write in pendingChanges.Writes)
        {
            replacedRecordIds.TryGetValue(write.Descriptor.EntityName, out var ignoredRecordIds);
            await entityStore.ValidateUniqueIndexesAsync(
                write.Entity,
                write.Descriptor,
                ignoredRecordIds,
                write.Entry,
                cancellationToken);
        }
    }

    private sealed record JsonColdStorePendingChanges(
        IReadOnlyList<JsonColdStorePendingWrite> Writes,
        Dictionary<string, HashSet<string>> DeletedRecordIdsByEntity)
    {
        // The stored records that are gone or written anew when this save is done. What they hold in a unique index
        // before it is free: the new values of the written ones are compared with each other.
        internal IReadOnlyDictionary<string, HashSet<string>> ReplacedRecordIdsByEntity()
        {
            var replaced = DeletedRecordIdsByEntity.ToDictionary(
                pair => pair.Key,
                pair => new HashSet<string>(pair.Value, StringComparer.Ordinal),
                StringComparer.Ordinal);
            foreach (var write in Writes)
            {
                if (!replaced.TryGetValue(write.Descriptor.EntityName, out var recordIds))
                    replaced[write.Descriptor.EntityName] = recordIds = new HashSet<string>(StringComparer.Ordinal);
                recordIds.Add(write.RecordId);
            }

            return replaced;
        }
    }

    private sealed record JsonColdStorePendingWrite(
        object Entity,
        Type EntityType,
        JsonColdStoreEntityDescriptor Descriptor,
        string RecordId,
        IUpdateEntry Entry);

    private sealed record JsonColdStorePendingUniqueKey(string RecordId);
}
