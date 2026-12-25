using System.Linq.Expressions;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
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
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(contextOptions);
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

        foreach (var entry in entries)
            ThrowIfCannotBeReadBack(entry.EntityType);

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(entries[0].Context);
        if (_transactionManager.CurrentJsonColdStoreTransaction is { } transaction)
        {
            // The transaction holds the writer lock from its start to its commit, so comparing here is enough.
            if (JsonColdStoreConcurrencyTokens.AreAnyIn(entries))
            {
                await using var reading = await transaction.OpenSessionAsync(modelDescriptor, cancellationToken);
                await JsonColdStoreConcurrencyTokens.ApplyAsync(
                    reading.Options,
                    entries,
                    modelDescriptor,
                    new JsonColdStoreEntityRecordStore(reading, modelDescriptor),
                    transaction,
                    cancellationToken);
            }

            var batch = CreateTransactionalSaveBatch(entries, modelDescriptor);
            _transactionManager.EnqueueSaveBatch(batch);
            return batch.Operations.Count;
        }

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            _options,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
                modelDescriptor),
            model: modelDescriptor);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        await JsonColdStoreConcurrencyTokens.ApplyAsync(
            session.Options,
            entries,
            modelDescriptor,
            entityStore,
            transaction: null,
            cancellationToken);
        var pendingChanges = CreatePendingChanges(entries, modelDescriptor);
        ThrowIfOldFileCannotBeOpened(pendingChanges, modelDescriptor, entityStore);
        EnsureInsertedKeysAreNew(pendingChanges, entityStore);
        await entityStore.CheckIndexDocumentsAsync(
            entries
                .Where(entry => entry.EntityState is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(entry => modelDescriptor.FindEntity(entry.EntityType)),
            cancellationToken);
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
                        cancellationToken);
                    saved++;
                    break;

                default:
                    break;
            }
        }

        await entityStore.CommitAsync(cancellationToken);
        JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);
        return saved;
    }

    // A shared-type dictionary entity can be written but not read back, so it is refused before anything is written.
    // The join entity of a many-to-many relationship is read through its navigations.
    private static void ThrowIfCannotBeReadBack(IEntityType entityType)
    {
        if (!entityType.HasSharedClrType || !entityType.IsPropertyBag || entityType.IsOwned())
            return;
        if (entityType.Model.GetEntityTypes()
            .SelectMany(type => type.GetDeclaredSkipNavigations())
            .Any(navigation => navigation.JoinEntityType == entityType))
        {
            return;
        }

        throw new NotSupportedException(
            $"JSONColdStore can't read the shared-type entity '{entityType.Name}' back, so it doesn't save it. "
            + "Map a class of its own for it. A dictionary entity is supported as the join of a many-to-many relationship.");
    }

    private static JsonColdStoreTransactionalSaveBatch CreateTransactionalSaveBatch(
        IEnumerable<IUpdateEntry> entries,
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
            JsonColdStoreEntityRecordStore.ThrowIfKeyTooLong(descriptor, recordId, entry);

            if (entry.EntityState == EntityState.Deleted)
            {
                operations.Add(new JsonColdStoreTransactionalDelete(descriptor, recordId));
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

            operations.Add(new JsonColdStoreTransactionalWrite(
                descriptor,
                recordId,
                payload,
                indexValues,
                IsInsert: entry.EntityState == EntityState.Added));
        }

        return new JsonColdStoreTransactionalSaveBatch(modelDescriptor, operations);
    }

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
            JsonColdStoreEntityRecordStore.ThrowIfKeyTooLong(descriptor, recordId, entry);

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

    // A save writes its records one by one, so an old file that this system can't open is looked for before the first.
    private static void ThrowIfOldFileCannotBeOpened(
        JsonColdStorePendingChanges pendingChanges,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore)
    {
        foreach (var write in pendingChanges.Writes)
            entityStore.ThrowIfOldFileCannotBeOpened(write.Descriptor, write.RecordId);

        foreach (var (entityName, recordIds) in pendingChanges.DeletedRecordIdsByEntity)
        {
            var descriptor = modelDescriptor.Entities.First(
                entity => string.Equals(entity.EntityName, entityName, StringComparison.Ordinal));
            foreach (var recordId in recordIds)
                entityStore.ThrowIfOldFileCannotBeOpened(descriptor, recordId);
        }
    }

    // An Added entry is an insert: a record already stored under its key, or a second Added entry with that key,
    // makes the save fail instead of replacing a record. A record this save deletes may be added back.
    private static void EnsureInsertedKeysAreNew(
        JsonColdStorePendingChanges pendingChanges,
        JsonColdStoreEntityRecordStore entityStore)
    {
        var inserted = new HashSet<(string, string)>();
        foreach (var write in pendingChanges.Writes)
        {
            if (write.Entry.EntityState != EntityState.Added)
                continue;

            if (!inserted.Add((write.Descriptor.EntityName, write.RecordId)))
                throw JsonColdStoreEntityRecordStore.DuplicateKey(write.Descriptor, write.Entry);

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
        IReadOnlyDictionary<string, HashSet<string>> DeletedRecordIdsByEntity);

    private sealed record JsonColdStorePendingWrite(
        object Entity,
        Type EntityType,
        JsonColdStoreEntityDescriptor Descriptor,
        string RecordId,
        IUpdateEntry Entry);

    private sealed record JsonColdStorePendingUniqueKey(string RecordId);
}
