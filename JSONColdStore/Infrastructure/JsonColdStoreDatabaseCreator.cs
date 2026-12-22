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
    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;

    public JsonColdStoreDatabaseCreator(
        IDbContextOptions contextOptions,
        ICurrentDbContext currentDbContext,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(contextOptions);
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
        _currentDbContext = currentDbContext ?? throw new ArgumentNullException(nameof(currentDbContext));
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
            if (Directory.EnumerateFileSystemEntries(databaseDirectory).Any())
            {
                throw new InvalidOperationException(
                    "Refusing to delete the configured directory because it does not contain JSONColdStore metadata.");
            }

            return false;
        }

        var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(
                _options,
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!JsonColdStoreCatalog.StoreFileExists(storeFilePath))
                return false;

            var catalog = new JsonColdStoreCatalog(_options);
            await catalog.LoadAndValidateAsync(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            JsonColdStoreDirectoryGuard.ThrowIfContainsReparsePoint(
                databaseDirectory,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Delete(databaseDirectory, recursive: true);
        }
        finally
        {
            writerLock.Dispose();
        }

        return true;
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

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context.Model);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            _options,
            acquireWriterLock: true,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger)).ConfigureAwait(false);
        JsonColdStoreWriterOpenLog.Report(session, _logger);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        await entityStore.SynchronizeModelAsync(cancellationToken).ConfigureAwait(false);
        await entityStore.ImportLegacyRecordsAsync(cancellationToken).ConfigureAwait(false);
        JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);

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

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(_currentDbContext.Context.Model);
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

            var modelCatalog = new JsonColdStoreModelCatalog(
                _options,
                metadata.Policy.EncryptionEnabled);
            return await modelCatalog.EnsureCompatibleAsync(
                JsonColdStoreModelDescriptor.Create(_currentDbContext.Context.Model),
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

    // A store that is there but can't be looked at or read (no permission, disk error) is an error naming the file,
    // not "can't connect": false would read as "no store here", and EnsureCreated after it would build a new one.
    // Content that is not a usable store, and links, still answer false.
    private static bool IsConnectionProbeFailure(Exception exception) =>
        exception is JsonColdStoreUnsafePathException { InnerException: null }
            or JsonException
            or InvalidDataException
            or NotSupportedException
            or InvalidOperationException
            or CryptographicException;
}
