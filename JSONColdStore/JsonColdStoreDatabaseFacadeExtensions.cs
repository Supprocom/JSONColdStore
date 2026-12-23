using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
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

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: false,
            cancellationToken);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        return await entityStore.ReadEntityAsync<TEntity>(keyValue, cancellationToken);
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

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: false,
            cancellationToken);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));
        var results = new List<TEntity>();

        await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(cancellationToken))
            results.Add(entity);

        return results;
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

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            storeOptions,
            acquireWriterLock: false,
            cancellationToken);
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        return await entityStore.ReadEntitiesByIndexAsync<TEntity>(
            propertyName,
            indexValue,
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
            model: JsonColdStoreModelDescriptor.Create(context));
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        return await entityStore.RebuildIndexesAsync<TEntity>(cancellationToken);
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
            model: JsonColdStoreModelDescriptor.Create(context));
        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));

        return await entityStore.RebuildIndexesAsync(cancellationToken);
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

        var result = await JsonColdStoreDatabaseSession.ReadBesideWritersAsync(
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

                // Fails as long as a save lies partly applied.
                JsonColdStorePartialSaves.ThrowIfAny(session.Options);
                // Throws for a counter file that can't be read or isn't the one saved.
                _ = await JsonColdStoreCounters.ReadAsync(session.Options, token);
                return await entityStore.VerifyEntitiesAsync(token);
            },
            cancellationToken,
            JsonColdStoreModelDescriptor.Create(context));
        return new JsonColdStoreVerificationResult(
            result.VerifiedRecords,
            result.VerifiedLegacyRecords)
        {
            VerifiedIndexes = result.VerifiedIndexes,
        };
    }

    /// <summary>
    /// Verifies JSONColdStore records and quarantines corrupt JSONColdStore record files.
    /// </summary>
    public static Task<JsonColdStoreRepairResult> RepairJsonColdStoreAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default) =>
        database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: false, cancellationToken);

    /// <summary>
    /// The same repair. With <paramref name="takeFilesAsTheyAre"/>, for a store with a key whose files no longer
    /// agree with what was last saved, as after restoring a single file from a backup or losing <c>hashes.json</c>:
    /// the files are taken as they are when every record and the model can be read at its own place with the store's
    /// keys. Use it only when you know why they differ.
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
            Integrity = storeOptions.Integrity with
            {
                VerifyOnRead = storeOptions.Integrity.EnableChecksums,
            },
            TakesFilesAsTheyAre = takeFilesAsTheyAre,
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
            model: JsonColdStoreModelDescriptor.Create(context));
        var heads = JsonColdStoreHeads.Applies(session.Options);
        // Again under the writer lock: a save may have been set aside since, also by this open.
        if (!takeFilesAsTheyAre && heads)
            JsonColdStorePartialSaves.ThrowIfAny(session.Options);

        var entityStore = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context));
        // First, before anything reads the files that are to be taken.
        if (takeFilesAsTheyAre && heads)
        {
            _ = await JsonColdStoreHeads.TakeAsTheyAreAsync(
                session.Options,
                session.Metadata.Policy.EncryptionEnabled,
                entityStore.RecordIdsOfDocument,
                JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(JsonColdStoreModelDescriptor.Create(context)),
                cancellationToken);
        }

        var result = await session.Records.RepairAllRecordsAsync(cancellationToken);
        // With heads the rebuild also reads every record against what was saved.
        var rebuiltIndexRecordCount = heads || result.QuarantinedRecords > 0
            ? await entityStore.RebuildIndexesAsync(cancellationToken)
            : 0;
        session.Records.Journal.ThrowIfUnfinished();
        try
        {
            _ = await JsonColdStoreCounters.ReadAsync(session.Options, cancellationToken);
        }
        catch (InvalidDataException)
        {
            await JsonColdStoreCounters.WriteAsync(
                session.Options,
                await entityStore.ReadStoredCountersAsync(cancellationToken),
                cancellationToken);
        }

        _ = JsonColdStorePartialSaves.MarkHandled(session.Options);

        return new JsonColdStoreRepairResult(
            result.VerifiedRecords,
            result.QuarantinedRecords,
            rebuiltIndexRecordCount);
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
            model: JsonColdStoreModelDescriptor.Create(context));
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
