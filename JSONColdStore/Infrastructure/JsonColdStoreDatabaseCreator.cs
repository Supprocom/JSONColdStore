using System.Security.Cryptography;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreDatabaseCreator : IDatabaseCreator
{
    private readonly JsonColdStoreOptions _options;
    private readonly ICurrentDbContext _currentDbContext;
    private readonly IDatabase _database;
    private readonly IUpdateAdapterFactory _updateAdapterFactory;

    // Written before the store's files when the model has seed rows, and removed by the save that writes
    // them. While it exists the store was created but its seed rows were not written (a kill in between).
    private static readonly string[] SeedMarkerPath = ["_seed-pending.json"];

    /// <summary>For tests: called after the creator decided whether the store is new, before it writes the marker.</summary>
    internal static readonly AsyncLocal<Action?> AfterTheLookForTests = new();

    /// <summary>For tests: called when EnsureDeleted has deleted the store's files and still holds the writer lock.</summary>
    internal static readonly AsyncLocal<Action?> BeforeTheLockIsReleasedForTests = new();

    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;

    public JsonColdStoreDatabaseCreator(
        IDbContextOptions contextOptions,
        ICurrentDbContext currentDbContext,
        IDatabase database,
        IUpdateAdapterFactory updateAdapterFactory,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(contextOptions);
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        _currentDbContext = currentDbContext ?? throw new ArgumentNullException(nameof(currentDbContext));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _updateAdapterFactory = updateAdapterFactory ?? throw new ArgumentNullException(nameof(updateAdapterFactory));

        // CanConnect and EnsureDeleted never read the model, so the model's checks run here, at first use.
        JsonColdStoreConverterCheck.CheckOnce(_currentDbContext.Context.Model);
    }

    public bool EnsureDeleted()
    {
        return EnsureDeletedAsync()
            .GetAwaiter()
            .GetResult();
    }

    public Task<bool> EnsureDeletedAsync(CancellationToken cancellationToken = default) =>
        EnsureDeletedInternalAsync(cancellationToken);

    private async Task<bool> EnsureDeletedInternalAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var databaseDirectory = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
        if (!JsonColdStoreFileSystem.DirectoryExists(databaseDirectory))
            return false;
        if (JsonColdStoreFileSystem.IsReparsePoint(databaseDirectory))
        {
            throw new UnauthorizedAccessException(
                "Refusing to delete the configured JSONColdStore directory because it is a reparse point.");
        }

        var storeFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreCatalog.StoreFileName);
        if (!JsonColdStoreCatalog.StoreFileExists(storeFilePath))
        {
            // Without a store file nothing is deleted but what a creation that was stopped before it leaves.
            var entries = Directory.GetFileSystemEntries(databaseDirectory);
            if (!entries.All(IsLeftOfAStoppedCreation) && !JsonColdStoreCatalog.StoreFileExists(storeFilePath))
                throw NoStoreToDelete();
            if (entries.Length == 0)
                return false;
        }

        var deleted = false;
        var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(
                _options,
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (JsonColdStoreCatalog.StoreFileExists(storeFilePath))
            {
                var catalog = new JsonColdStoreCatalog(_options);
                await catalog.LoadAndValidateAsync(cancellationToken).ConfigureAwait(false);
                deleted = true;
            }
            else if (!Directory.GetFileSystemEntries(databaseDirectory).All(IsLeftOfAStoppedCreation))
            {
                throw NoStoreToDelete();
            }

            cancellationToken.ThrowIfCancellationRequested();
            JsonColdStoreDirectoryGuard.ThrowIfContainsReparsePoint(
                databaseDirectory,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            JsonColdStoreRecordWatch.Forget(databaseDirectory);
            DeleteStoreFiles(databaseDirectory, storeFilePath);
            BeforeTheLockIsReleasedForTests.Value?.Invoke();
        }
        finally
        {
            writerLock.Dispose();
        }

        RemoveIfEmpty(databaseDirectory, Path.Combine(databaseDirectory, JsonColdStoreDatabaseLock.LockDirectoryName));
        if (deleted)
            RemoveIfEmpty(databaseDirectory, databaseDirectory);

        return deleted;
    }

    private static InvalidOperationException NoStoreToDelete() => new(
        "Refusing to delete the configured directory because it does not contain JSONColdStore metadata.");

    // The lock folder, the seed marker and temporary files: all that is written before the store file.
    private static bool IsLeftOfAStoppedCreation(string path)
    {
        var name = Path.GetFileName(path);
        return JsonColdStoreFileSystem.DirectoryExists(path)
            ? string.Equals(name, JsonColdStoreDatabaseLock.LockDirectoryName, StringComparison.Ordinal)
            : string.Equals(name, SeedMarkerPath[0], StringComparison.Ordinal)
                || JsonColdStoreTemporaryFileCleaner.IsTemporaryFile(path);
    }

    // The store file goes last: while it is there, a deletion that was stopped can be done again, and nobody takes
    // what is left for a store without one. The lock folder stays, because the lock in it is still held.
    private static void DeleteStoreFiles(string databaseDirectory, string storeFilePath)
    {
        foreach (var entry in Directory.GetFileSystemEntries(databaseDirectory).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, JsonColdStoreDatabaseLock.LockDirectoryName, StringComparison.Ordinal)
                || string.Equals(name, JsonColdStoreCatalog.StoreFileName, StringComparison.Ordinal))
            {
                continue;
            }

            if (JsonColdStoreFileSystem.DirectoryExists(entry))
                JsonColdStoreSafeFiles.DeleteFolder(databaseDirectory, entry, recursive: true);
            else
                JsonColdStoreSafeFiles.DeleteFile(databaseDirectory, entry);
        }

        JsonColdStoreSafeFiles.DeleteFile(databaseDirectory, storeFilePath);
    }

    // Another process may have started a new store here since the lock was released: its files stay.
    private static void RemoveIfEmpty(string root, string directory)
    {
        try
        {
            JsonColdStoreSafeFiles.DeleteFolder(root, directory, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public bool EnsureCreated()
    {
        var seeder = _currentDbContext.Context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
        if (seeder?.Seeder is null && seeder?.AsyncSeeder is not null)
        {
            throw new InvalidOperationException(
                "A synchronous store management operation was performed and no synchronous seed delegate "
                + "has been provided, however an asynchronous seed delegate was. Set 'UseSeeding' option with "
                + "a delegate equivalent to the one supplied in 'UseAsyncSeeding'.");
        }

        var (existed, created) = CreateAsync(CancellationToken.None).GetAwaiter().GetResult();
        seeder?.Seeder?.Invoke(_currentDbContext.Context, created);
        return !existed;
    }

    public async Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        var seeder = _currentDbContext.Context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
        if (seeder?.AsyncSeeder is null && seeder?.Seeder is not null)
        {
            throw new InvalidOperationException(
                "An asynchronous store management operation was performed and no asynchronous seed delegate "
                + "has been provided, however a synchronous seed delegate was. Set 'UseAsyncSeeding' option with "
                + "a delegate equivalent to the one supplied in 'UseSeeding'.");
        }

        var (existed, created) = await CreateAsync(cancellationToken).ConfigureAwait(false);
        if (seeder?.AsyncSeeder is not null)
            await seeder.AsyncSeeder(_currentDbContext.Context, created, cancellationToken).ConfigureAwait(false);

        return !existed;
    }

    /// <summary>
    /// Creates the store's files and, when this call is the one that creates the store, writes the model's
    /// <c>HasData</c> rows in one save. Everything happens under one writer lock, so a second process either
    /// finds the store complete or waits. <c>Created</c> is true for a store that was new to this call, and
    /// for one whose creation was stopped before the seed save (the marker is still there).
    /// </summary>
    private async Task<(bool Existed, bool Created)> CreateAsync(CancellationToken cancellationToken)
    {
        var storeFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreCatalog.StoreFileName);
        var modelFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreModelCatalog.ModelFileName);
        var existed = JsonColdStoreCatalog.StoreFileExists(storeFilePath)
            && JsonColdStoreModelCatalog.ModelFileExists(modelFilePath);

        var designModel = _currentDbContext.Context.GetService<IDesignTimeModel>().Model;
        var hasSeedData = designModel.GetEntityTypes().Any(entityType => entityType.GetSeedData().Any());
        var markerFilePath = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. SeedMarkerPath]);

        using var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(_options, cancellationToken).ConfigureAwait(false);

        // Before anything is written: records of the old layout that can't all be brought over.
        await ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(cancellationToken).ConfigureAwait(false);

        // New means the folder held no store at all: no store or model file, no record in either layout.
        var brandNew = !JsonColdStoreFileSystem.FileExists(markerFilePath) && HoldsNoStore();
        AfterTheLookForTests.Value?.Invoke();
        if (brandNew && hasSeedData)
        {
            await JsonColdStoreAtomicFileWriter.WriteAsync(
                _options,
                SeedMarkerPath,
                "{}"u8.ToArray(),
                cancellationToken).ConfigureAwait(false);
        }

        // Opening the session finishes a seed save that was committed but not yet published, so the marker is
        // looked at afterwards.
        await EnsureStoreFilesAsync(writerLock, cancellationToken).ConfigureAwait(false);

        var markerPending = JsonColdStoreFileSystem.FileExists(markerFilePath);
        if (markerPending && hasSeedData)
            await SaveSeedDataAsync(designModel, writerLock, cancellationToken).ConfigureAwait(false);
        else if (markerPending)
            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, markerFilePath);

        return (existed, brandNew || markerPending);
    }

    // Read as a reader reads, which writes nothing. A store whose old-layout files are compared with what was
    // saved, or must be encrypted, is only read rightly by the writer: it is checked there, before the import.
    private async Task ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(CancellationToken cancellationToken)
    {
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context);
        if (_options.Encryption?.RequireEncryptedStore == true
            || !modelDescriptor.Entities.Any(new JsonColdStoreLegacyRecordStore(_options).HasAnyRecordFile))
        {
            return;
        }

        await using var reader = await JsonColdStoreDatabaseSession.OpenAsync(
            _options,
            acquireWriterLock: false,
            cancellationToken).ConfigureAwait(false);
        if (JsonColdStoreHeads.Applies(reader.Options))
            return;

        await new JsonColdStoreEntityRecordStore(reader, modelDescriptor)
            .ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private bool HoldsNoStore()
    {
        var root = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
        if (!JsonColdStoreFileSystem.DirectoryExists(root))
            return true;

        foreach (var name in new[] { JsonColdStoreCatalog.StoreFileName, JsonColdStoreModelCatalog.ModelFileName })
        {
            if (JsonColdStoreFileSystem.FileExists(JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, name)))
                return false;
        }

        foreach (var name in new[] { "entities", "_transactions", "_snapshots", "_quarantine" })
        {
            var directory = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, name);
            if (JsonColdStoreFileSystem.DirectoryExists(directory) && Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any())
                return false;
        }

        var legacyRecords = new JsonColdStoreLegacyRecordStore(_options);
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context);
        return !modelDescriptor.Entities.Any(legacyRecords.HasAnyRecordFile);
    }

    private async Task EnsureStoreFilesAsync(JsonColdStoreDatabaseLock writerLock, CancellationToken cancellationToken)
    {
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context);
        await using var session = await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(
            _options,
            writerLock,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger)).ConfigureAwait(false);
        JsonColdStoreWriterOpenLog.Report(session, _logger);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        await entityStore.ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(cancellationToken).ConfigureAwait(false);
        // Records of the old layout come over first, as they are: the values of a type that has some are converted
        // by a save after that. The import brings _model.json in line itself.
        if (!entityStore.ConversionWaitsForImport)
            await entityStore.SynchronizeModelAsync(cancellationToken).ConfigureAwait(false);
        await entityStore.ImportLegacyRecordsAsync(cancellationToken).ConfigureAwait(false);
        JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);
    }

    // As EF's in-memory provider does it: the rows come from the design-time model, go through a standalone
    // update adapter, and are saved by the provider's own save. That save also removes the marker.
    private async Task SaveSeedDataAsync(
        IModel designModel,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken)
    {
        var adapter = _updateAdapterFactory.CreateStandalone(designModel);
        var entries = new List<IUpdateEntry>();
        foreach (var entityType in designModel.GetEntityTypes())
        {
            foreach (var seed in entityType.GetSeedData())
            {
                var entry = adapter.CreateEntry(seed, entityType);
                entry.EntityState = EntityState.Added;
                entries.Add(entry);
            }
        }

        await ((JsonColdStoreDatabase)_database)
            .SaveSeedAsync(entries, designModel, SeedMarkerPath, writerLock, cancellationToken)
            .ConfigureAwait(false);
    }

    public bool CanConnect()
    {
        return CanConnectAsync()
            .GetAwaiter()
            .GetResult();
    }

    public Task<bool> CanConnectAsync(CancellationToken cancellationToken = default) =>
        CanConnectInternalAsync(cancellationToken);

    private async Task<bool> CanConnectInternalAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var databaseDirectory = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory);
        try
        {
            if (!JsonColdStoreDirectoryGuard.ExistingDatabaseRootIsSafe(databaseDirectory))
                return false;
        }
        catch (Exception ex) when (IsConnectionProbeFailure(ex))
        {
            return false;
        }

        var storeFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreCatalog.StoreFileName);
        try
        {
            if (JsonColdStoreCatalog.StoreFileExists(storeFilePath))
                return await CanLoadCurrentStoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionProbeFailure(ex))
        {
            return false;
        }

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context);
        var legacyRecords = new JsonColdStoreLegacyRecordStore(_options);
        foreach (var descriptor in modelDescriptor.Entities)
        {
            if (await HasReadableLegacyRecordAsync(
                    legacyRecords,
                    descriptor,
                    cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> CanLoadCurrentStoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var catalog = new JsonColdStoreCatalog(_options);
            var metadata = await catalog.LoadAndValidateAsync(cancellationToken).ConfigureAwait(false);
            var modelFilePath = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                JsonColdStoreModelCatalog.ModelFileName);
            if (!JsonColdStoreModelCatalog.ModelFileExists(modelFilePath))
                return true;

            var files = new JsonColdStoreFileBinding();
            files.Take(metadata);
            var modelCatalog = new JsonColdStoreModelCatalog(
                _options with { Files = files },
                metadata.Policy.EncryptionEnabled);
            return await modelCatalog.EnsureCompatibleAsync(
                JsonColdStoreModelDescriptor.Create(_currentDbContext.Context),
                createIfMissing: false,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionProbeFailure(ex))
        {
            return false;
        }
    }

    private static async Task<bool> HasReadableLegacyRecordAsync(
        JsonColdStoreLegacyRecordStore legacyRecords,
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in legacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken))
                return true;
        }
        catch (Exception ex) when (IsConnectionProbeFailure(ex))
        {
            return false;
        }

        return false;
    }

    // CanConnect is a health check: whatever goes wrong in looking at the store (no permission, disk error, damaged content)
    // is "false", never an exception. What keeps "false" from becoming "there is no store here" is EnsureCreated: it can't look
    // either, so it throws and writes nothing.
    private static bool IsConnectionProbeFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidDataException
            or NotSupportedException
            or InvalidOperationException
            or CryptographicException;
}
