using System.Security.Cryptography;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreDatabaseCreator : IDatabaseCreator
{
    private readonly JsonColdStoreOptions _options;
    private readonly ICurrentDbContext _currentDbContext;

    /// <summary>For tests: called when EnsureDeleted has deleted the store's files and still holds the writer lock.</summary>
    internal static readonly AsyncLocal<Action?> BeforeTheLockIsReleasedForTests = new();

    public JsonColdStoreDatabaseCreator(
        IDbContextOptions contextOptions,
        ICurrentDbContext currentDbContext)
    {
        ArgumentNullException.ThrowIfNull(contextOptions);
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        _currentDbContext = currentDbContext ?? throw new ArgumentNullException(nameof(currentDbContext));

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
        if (!Directory.Exists(databaseDirectory))
            return false;
        if (JsonColdStoreDirectoryWalker.IsReparsePoint(databaseDirectory))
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
            DeleteStoreFiles(databaseDirectory, storeFilePath);
            BeforeTheLockIsReleasedForTests.Value?.Invoke();
        }
        finally
        {
            writerLock.Dispose();
        }

        RemoveIfEmpty(() => JsonColdStoreSafeFiles.DeleteFolder(
            databaseDirectory,
            Path.Combine(databaseDirectory, JsonColdStoreDatabaseLock.LockDirectoryName),
            recursive: false));
        if (deleted)
            RemoveIfEmpty(() => JsonColdStoreSafeFiles.DeleteFolder(databaseDirectory, databaseDirectory, recursive: false));

        return deleted;
    }

    private static InvalidOperationException NoStoreToDelete() => new(
        "Refusing to delete the configured directory because it does not contain JSONColdStore metadata.");

    // The lock folder and temporary files: all that is written before the store file.
    private static bool IsLeftOfAStoppedCreation(string path)
    {
        var name = Path.GetFileName(path);
        return JsonColdStoreFileSystem.DirectoryExists(path)
            ? string.Equals(name, JsonColdStoreDatabaseLock.LockDirectoryName, StringComparison.Ordinal)
            : JsonColdStoreTemporaryFileCleaner.IsTemporaryFile(path);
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
    private static void RemoveIfEmpty(Action remove)
    {
        try
        {
            remove();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public bool EnsureCreated()
    {
        return EnsureCreatedAsync()
            .GetAwaiter()
            .GetResult();
    }

    public Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        return EnsureCreatedInternalAsync(cancellationToken);
    }

    private async Task<bool> EnsureCreatedInternalAsync(CancellationToken cancellationToken)
    {
        var storeFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreCatalog.StoreFileName);
        var modelFilePath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            JsonColdStoreModelCatalog.ModelFileName);
        var existed = JsonColdStoreCatalog.StoreFileExists(storeFilePath)
            && JsonColdStoreModelCatalog.ModelFileExists(modelFilePath);

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context);
        using var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(_options, cancellationToken).ConfigureAwait(false);

        // Before anything is written: records of the old layout that can't all be brought over. A store that must
        // be encrypted has its plain files encrypted first, so it is looked at once the session is open.
        var encryptedOnly = _options.Encryption?.RequireEncryptedStore == true;
        if (!encryptedOnly)
        {
            await JsonColdStoreEntityRecordStore.ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(
                new JsonColdStoreLegacyRecordStore(_options),
                modelDescriptor,
                _options.DatabaseDirectory,
                cancellationToken).ConfigureAwait(false);
        }

        await using var session = await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(
            _options,
            writerLock,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
            model: modelDescriptor).ConfigureAwait(false);
        var modelCatalog = new JsonColdStoreModelCatalog(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled);
        if (encryptedOnly)
        {
            await JsonColdStoreEntityRecordStore.ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(
                session.LegacyRecords,
                modelDescriptor,
                session.Options.DatabaseDirectory,
                cancellationToken).ConfigureAwait(false);
        }

        await modelCatalog.EnsureCompatibleAsync(
            modelDescriptor,
            createIfMissing: true,
            cancellationToken).ConfigureAwait(false);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        await entityStore.ImportLegacyRecordsAsync(cancellationToken).ConfigureAwait(false);
        JsonColdStoreRecoveryLog.ReportUnfinished(
            session,
            _currentDbContext.Context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());

        return !existed;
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
        if (!JsonColdStoreDirectoryGuard.ExistingDatabaseRootIsSafe(databaseDirectory))
            return false;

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

    private static bool IsConnectionProbeFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidDataException
            or NotSupportedException
            or InvalidOperationException
            or CryptographicException;
}
