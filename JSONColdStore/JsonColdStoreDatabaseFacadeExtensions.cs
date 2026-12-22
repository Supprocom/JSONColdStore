using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore;

/// <summary>
/// Database facade helpers for JSONColdStore-specific operations.
/// </summary>
public static class JsonColdStoreDatabaseFacadeExtensions
{
    /// <summary>
    /// Reads one entity by primary key directly from JSONColdStore storage.
    /// </summary>
    public static async Task<TEntity?> ReadJsonColdStoreAsync<TEntity>(
        this DatabaseFacade database,
        object keyValue,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(keyValue);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        return await ReadAsync(
            database,
            context,
            storeOptions,
            async (entityStore, token) =>
            {
                var entity = await entityStore.ReadEntityAsync<TEntity>(keyValue, token);
                if (entity is not null)
                    await LoadOwnedAsync(entityStore, [entity], typeof(TEntity), token);

                return entity;
            },
            cancellationToken);
    }

    // Owned objects belong to their owner: the direct reads load them as a query does.
    private static Task LoadOwnedAsync(
        JsonColdStoreEntityRecordStore entityStore,
        IReadOnlyList<object> owners,
        Type entityType,
        CancellationToken cancellationToken) =>
        JsonColdStoreOwnedLoader.LoadAsync(
            entityStore,
            entityStore.ModelDescriptor,
            entityStore.ModelDescriptor.FindEntity(entityType),
            owners,
            JsonColdStoreScanGate.LibraryWork,
            cancellationToken);

    // Read between saves: a save being applied is waited for, one applied during the read repeats it. A context with
    // a transaction that has saved reads through the transaction, which sees its own saves and nobody else's.
    private static async Task<TResult> ReadAsync<TResult>(
        DatabaseFacade database,
        DbContext context,
        JsonColdStoreOptions storeOptions,
        Func<JsonColdStoreEntityRecordStore, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken)
    {
        var transaction = (database.GetService<IDbContextTransactionManager>() as JsonColdStoreTransactionManager)
            ?.CurrentJsonColdStoreTransaction;
        if (transaction?.Session is { } transactionSession)
        {
            return await read(
                new JsonColdStoreEntityRecordStore(
                    transactionSession,
                    JsonColdStoreModelDescriptor.Create(context),
                    transaction.Batch.Clone()),
                cancellationToken);
        }

        return await JsonColdStoreCommitSequence.ReadConsistentAsync(
            storeOptions,
            async token =>
            {
                var modelDescriptor = JsonColdStoreModelDescriptor.Create(context);
                await using var session = await JsonColdStoreOldIndexes.OpenReaderAsync(
                    storeOptions,
                    modelDescriptor,
                    database,
                    token);
                return await read(new JsonColdStoreEntityRecordStore(session, modelDescriptor), token);
            },
            cancellationToken);
    }

    /// <summary>
    /// Explicitly scans all stored records for an entity type from JSONColdStore storage.
    /// </summary>
    public static async Task<IReadOnlyList<TEntity>> ScanJsonColdStoreAsync<TEntity>(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        return await ReadAsync<IReadOnlyList<TEntity>>(
            database,
            context,
            storeOptions,
            async (entityStore, token) =>
            {
                var results = new List<TEntity>();

                await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(
                                   JsonColdStoreScanGate.LibraryWork, null, token))
                    results.Add(entity);

                await LoadOwnedAsync(entityStore, results.Cast<object>().ToList(), typeof(TEntity), token);
                return results;
            },
            cancellationToken);
    }

    /// <summary>
    /// Reads stored entities by a declared single-property JSONColdStore index.
    /// </summary>
    public static async Task<IReadOnlyList<TEntity>> ReadJsonColdStoreIndexAsync<TEntity>(
        this DatabaseFacade database,
        string propertyName,
        object indexValue,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        ArgumentNullException.ThrowIfNull(indexValue);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        return await ReadAsync(
            database,
            context,
            storeOptions,
            async (entityStore, token) =>
            {
                if (entityStore.IndexesNeedRebuild)
                {
                    throw new InvalidOperationException(
                        "The indexes of this JSONColdStore store were written before 0.2.0 and have not been rebuilt yet, "
                        + "so they may lack records. Save once from a process that may write to the folder, "
                        + "or call RebuildJsonColdStoreIndexesAsync, then read the index again. Queries through LINQ read the records meanwhile.");
                }

                var indexed = await entityStore.ReadEntitiesByIndexAsync<TEntity>(propertyName, indexValue, token);
                await LoadOwnedAsync(entityStore, indexed.Cast<object>().ToList(), typeof(TEntity), token);
                return indexed;
            },
            cancellationToken);
    }

    /// <summary>
    /// Rebuilds declared JSONColdStore index files for one entity type from stored records.
    /// </summary>
    public static async Task<int> RebuildJsonColdStoreIndexesAsync<TEntity>(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
                JsonColdStoreModelDescriptor.Create(context)),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(database));
        JsonColdStoreWriterOpenLog.Report(session, database);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        var rebuilt = await entityStore.RebuildIndexesAsync<TEntity>(cancellationToken);
        session.Records.Journal.ThrowIfUnfinished();
        return rebuilt;
    }

    /// <summary>
    /// Rebuilds declared JSONColdStore index files for every mapped entity type.
    /// </summary>
    public static async Task<int> RebuildJsonColdStoreIndexesAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
                JsonColdStoreModelDescriptor.Create(context)),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(database));
        JsonColdStoreWriterOpenLog.Report(session, database);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        var rebuilt = await entityStore.RebuildIndexesAsync(cancellationToken);
        session.Records.Journal.ThrowIfUnfinished();
        return rebuilt;
    }

    /// <summary>
    /// Verifies JSONColdStore records and compatible legacy records without mutating storage.
    /// </summary>
    public static async Task<JsonColdStoreVerificationResult> VerifyJsonColdStoreAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        var verificationOptions = storeOptions with
        {
            Integrity = storeOptions.Integrity with
            {
                VerifyOnRead = storeOptions.Integrity.EnableChecksums,
            },
        };

        return await JsonColdStoreCommitSequence.ReadConsistentAsync(
            verificationOptions,
            async token =>
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                    verificationOptions,
                    acquireWriterLock: false,
                    token);
                var entityStore = new JsonColdStoreEntityRecordStore(
                    session,
                    JsonColdStoreModelDescriptor.Create(context));

                JsonColdStorePartialSaves.ThrowIfAny(verificationOptions);
                // Throws for a counter file that can't be read.
                _ = await JsonColdStoreCounters.ReadAsync(session.Options, token);
                var result = await entityStore.VerifyEntitiesAsync(token);
                return new JsonColdStoreVerificationResult(
                    result.VerifiedRecords,
                    result.VerifiedLegacyRecords)
                {
                    VerifiedIndexes = result.VerifiedIndexes,
                    FileNamesDifferingOnlyInCase = result.FileNamesDifferingOnlyInCase,
                };
            },
            cancellationToken);
    }

    /// <summary>
    /// Verifies JSONColdStore records and quarantines corrupt JSONColdStore record files.
    /// </summary>
    public static Task<JsonColdStoreRepairResult> RepairJsonColdStoreAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default) =>
        database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: false, cancellationToken);

    /// <summary>
    /// The same repair. With <paramref name="takeFilesAsTheyAre"/>, for a store whose files no longer agree with
    /// what was last saved, as after restoring a single file from a backup or losing <c>hashes.json</c>: the files
    /// are taken as they are when every record and the model can be read at its own place with the store's keys,
    /// and the result names what differed. Use it only when you know why they differ.
    /// </summary>
    public static async Task<JsonColdStoreRepairResult> RepairJsonColdStoreAsync(
        this DatabaseFacade database,
        bool takeFilesAsTheyAre,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        var repairOptions = storeOptions with
        {
            TakesFilesAsTheyAre = takeFilesAsTheyAre,
            Integrity = storeOptions.Integrity with
            {
                // Repair checks the checksums itself; the index rebuild after it must read records that carry none.
                VerifyOnRead = false,
            },
            // The check of every record at the start would stop on the very files to be repaired.
            StartupMode = takeFilesAsTheyAre ? JsonColdStoreStartupMode.MetadataOnly : storeOptions.StartupMode,
        };

        // With heads, a partly applied save is taken only when that is asked for. Refused before the store is
        // opened, so that nothing changes.
        if (!takeFilesAsTheyAre && JsonColdStorePartialSaves.HasHeads(repairOptions))
            JsonColdStorePartialSaves.ThrowIfAny(repairOptions);

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            repairOptions,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
                JsonColdStoreModelDescriptor.Create(context)),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(database));
        JsonColdStoreWriterOpenLog.Report(session, database);
        // Again under the writer lock: a save may have been set aside since, also by this open.
        if (!takeFilesAsTheyAre && JsonColdStorePartialSaves.HasHeads(session.Options))
            JsonColdStorePartialSaves.ThrowIfAny(session.Options);

        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));
        // First, before anything reads the files that are to be taken.
        var taken = takeFilesAsTheyAre && JsonColdStoreHeads.Applies(session.Options)
            ? await JsonColdStoreHeads.TakeAsTheyAreAsync(
                session.Options,
                session.Metadata.Policy.EncryptionEnabled,
                entityStore.RecordIdsOfDocument,
                JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(entityStore.ModelDescriptor),
                cancellationToken)
            : null;
        var numbersInNames = await JsonColdStoreKeyGeneration.CreateMissingCountersAsync(
            session.Options,
            context.Model,
            // The store's own: it knows which values the files hold converted.
            entityStore.ModelDescriptor,
            session,
            cancellationToken);
        var result = await session.Records.RepairAllRecordsAsync(cancellationToken);
        var rebuiltIndexRecordCount = await entityStore.RebuildIndexesAsync(cancellationToken);
        session.Records.Journal.ThrowIfUnfinished();
        // The counter file couldn't be read: it is written anew, each number the higher of what the record names
        // gave before the repair and what the records hold now.
        if (numbersInNames is not null)
        {
            var counters = await entityStore.ReadStoredCountersAsync(cancellationToken);
            foreach (var (name, number) in numbersInNames)
                counters[name] = Math.Max(number, counters.GetValueOrDefault(name));

            await JsonColdStoreCounters.WriteAsync(session.Options, counters, cancellationToken);
        }

        _ = JsonColdStorePartialSaves.MarkHandled(repairOptions);

        return new JsonColdStoreRepairResult(
            result.VerifiedRecords,
            result.QuarantinedRecords,
            rebuiltIndexRecordCount)
        {
            QuarantinedFiles = result.MovedFiles,
            RecordsWithoutChecksum = result.WithoutChecksum,
            ChangedFiles = taken?.Changed ?? [],
            AddedFiles = taken?.Added ?? [],
            MissingFiles = taken?.Missing ?? [],
        };
    }

    /// <summary>
    /// Creates a manual JSONColdStore snapshot while holding the writer lock.
    /// </summary>
    public static async Task<JsonColdStoreSnapshotResult> CreateJsonColdStoreSnapshotAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        var legacyFolders = JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
            JsonColdStoreModelDescriptor.Create(context));
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: legacyFolders,
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(database));
        JsonColdStoreWriterOpenLog.Report(session, database);
        var snapshots = new JsonColdStoreSnapshotStore(session.Options, legacyFolders);
        return await snapshots.CreateSnapshotAsync(cancellationToken);
    }

    /// <summary>
    /// Reads redacted JSONColdStore operational diagnostics without mutating storage.
    /// </summary>
    public static Task<JsonColdStoreDiagnosticsResult> GetJsonColdStoreDiagnosticsAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);

        var context = database.GetService<ICurrentDbContext>().Context;
        var storeOptions = database.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        var diagnostics = new JsonColdStoreDiagnosticsStore(
            storeOptions,
            JsonColdStoreModelDescriptor.Create(context));

        return diagnostics.ReadAsync(cancellationToken);
    }
}
