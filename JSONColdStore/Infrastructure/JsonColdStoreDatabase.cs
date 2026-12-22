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
    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;

    public JsonColdStoreDatabase(
        IDbContextOptions contextOptions,
        IDbContextTransactionManager transactionManager,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(contextOptions);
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

    private async Task<int> SaveChangesInternalAsync(
        IList<IUpdateEntry> entries,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return 0;

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(entries[0].Context.Model);
        if (_transactionManager.CurrentJsonColdStoreTransaction is not null)
        {
            var batch = CreateTransactionalSaveBatch(entries, entries[0].Context.Model, modelDescriptor);
            _transactionManager.EnqueueSaveBatch(batch);
            return batch.Operations.Count;
        }

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            _options,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger));
        JsonColdStoreWriterOpenLog.Report(session, _logger);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            modelDescriptor,
            new JsonColdStoreJournalBatch());
        var pendingChanges = CreatePendingChanges(entries, modelDescriptor);
        var orphans = await RemoveOwnedRecordsAsync(entries, modelDescriptor, entityStore, pendingChanges, cancellationToken);
        // Keys that may share a record name: refused before anything is written.
        var keyedOperations = JsonColdStoreKeyCheck.Collect(entries, modelDescriptor);
        var checkedOperations = JsonColdStoreKeyCheck.Select(keyedOperations, () => entityStore.FolderIgnoresCase).ToList();
        JsonColdStoreKeyCheck.ThrowIfNameIsShared(checkedOperations);
        await JsonColdStoreKeyCheck.EnsureStoredKeysAsync(entityStore, checkedOperations, cancellationToken);
        EnsureInsertedKeysAreNew(pendingChanges, entityStore);
        await ValidatePendingUniqueIndexesAsync(
            pendingChanges,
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
                    pendingChanges.DeletedRecordIdsByEntity.TryGetValue(
                        descriptor.EntityName,
                        out var ignoredRecordIds);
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

        await entityStore.CommitAsync(cancellationToken);
        JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);
        return saved + orphans;
    }

    private static JsonColdStoreTransactionalSaveBatch CreateTransactionalSaveBatch(
        IEnumerable<IUpdateEntry> entries,
        IModel model,
        JsonColdStoreModelDescriptor modelDescriptor)
    {
        var operations = new List<JsonColdStoreTransactionalOperation>();

        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var entity = entry.ToEntityEntry().Entity;
            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var recordId = descriptor.CreateRecordIdFromEntity(entity, entry);

            var ownerKey = JsonColdStoreOwnedCleanup.NeedsCleanup(descriptor, entry)
                ? descriptor.Key.GetKeyValues(entity, entry)
                : null;
            if (entry.EntityState == EntityState.Deleted)
            {
                var deleteKey = JsonColdStoreKeyCheck.Create(descriptor, entity, entry, JsonColdStoreKeyedKind.Delete);
                operations.Add(new JsonColdStoreTransactionalDelete(descriptor, recordId)
                {
                    KeyValues = deleteKey?.KeyValues,
                    Entry = entry,
                    OwnerKeyValues = ownerKey,
                });
                continue;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                descriptor.CreateRecordPayload(entity, entry),
                EntityWriteJsonOptions);
            var indexValues = descriptor.Indexes
                .Select(index => new JsonColdStoreTransactionalIndexValue(
                    index,
                    index.CreateIndexKeyFromEntity(entity, entry),
                    index.Properties.Select(property => property.GetValue(entity, entry)).ToArray()))
                .ToArray();

            var writeKey = JsonColdStoreKeyCheck.Create(
                descriptor,
                entity,
                entry,
                IsInsert(entry) ? JsonColdStoreKeyedKind.Insert : JsonColdStoreKeyedKind.Update);
            operations.Add(new JsonColdStoreTransactionalWrite(
                descriptor,
                recordId,
                payload,
                indexValues,
                IsInsert: IsInsert(entry))
            {
                KeyValues = writeKey?.KeyValues,
                Entry = entry,
                OwnerKeyValues = ownerKey,
            });
        }

        return new JsonColdStoreTransactionalSaveBatch(model, modelDescriptor, operations);
    }

    // Stages the removal of the owned records of every owner this save removes or inserts, except those
    // the save removes itself. Done before anything else is staged, so that an insert may take their place.
    private static async Task<int> RemoveOwnedRecordsAsync(
        IEnumerable<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStorePendingChanges pendingChanges,
        CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var entry in entries)
        {
            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            if (!JsonColdStoreOwnedCleanup.NeedsCleanup(descriptor, entry))
                continue;

            var owner = entry.ToEntityEntry().Entity;
            var records = await JsonColdStoreOwnedCleanup.FindAsync(
                entityStore, modelDescriptor, descriptor, descriptor.Key.GetKeyValues(owner, entry), cancellationToken);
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
                removed++;
            }
        }

        return removed;
    }

    // An owned object replaced by another with the same key is an Added entry that shares its identity with
    // the Deleted one, which EF does not hand to the provider: it is an update of the stored record.
    internal static bool IsInsert(IUpdateEntry entry) =>
        entry.EntityState == EntityState.Added && entry.SharedIdentityEntry is null;

    private static JsonColdStorePendingChanges CreatePendingChanges(
        IEnumerable<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor)
    {
        var writes = new List<JsonColdStorePendingWrite>();
        var deletedRecordIdsByEntity = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var entity = entry.ToEntityEntry().Entity;
            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var recordId = descriptor.CreateRecordIdFromEntity(entity, entry);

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
    private static void EnsureInsertedKeysAreNew(
        JsonColdStorePendingChanges pendingChanges,
        JsonColdStoreEntityRecordStore entityStore)
    {
        foreach (var write in pendingChanges.Writes)
        {
            if (!IsInsert(write.Entry))
                continue;

            if (pendingChanges.DeletedRecordIdsByEntity.TryGetValue(write.Descriptor.EntityName, out var deleted)
                && deleted.Contains(write.RecordId))
            {
                continue;
            }

            if (entityStore.RecordExists(write.Descriptor, write.RecordId))
                throw JsonColdStoreEntityRecordStore.DuplicateKey(write.Descriptor, write.Entry);
        }
    }

    private static async Task ValidatePendingUniqueIndexesAsync(
        JsonColdStorePendingChanges pendingChanges,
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
                var indexKey = index.CreateIndexKeyFromEntity(write.Entity, write.Entry);
                var pendingKey = string.Join(
                    '\u001F',
                    write.Descriptor.EntityName,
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
            pendingChanges.DeletedRecordIdsByEntity.TryGetValue(
                write.Descriptor.EntityName,
                out var ignoredRecordIds);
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
        Dictionary<string, HashSet<string>> DeletedRecordIdsByEntity);

    private sealed record JsonColdStorePendingWrite(
        object Entity,
        Type EntityType,
        JsonColdStoreEntityDescriptor Descriptor,
        string RecordId,
        IUpdateEntry Entry);

    private sealed record JsonColdStorePendingUniqueKey(string RecordId);
}
