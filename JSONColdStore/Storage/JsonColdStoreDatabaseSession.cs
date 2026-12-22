namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreDatabaseSession : IAsyncDisposable, IDisposable
{
    private readonly JsonColdStoreDatabaseLock? _writerLock;
    private readonly bool _ownsWriterLock;
    private bool _disposed;

    private JsonColdStoreDatabaseSession(
        JsonColdStoreOptions options,
        JsonColdStoreStoreMetadata metadata,
        JsonColdStoreRecoveryResult recoveryResult,
        JsonColdStoreStartupValidationResult startupValidationResult,
        JsonColdStoreRecordStore records,
        JsonColdStoreLegacyRecordStore legacyRecords,
        JsonColdStoreDatabaseLock? writerLock,
        bool ownsWriterLock)
    {
        Options = options;
        Metadata = metadata;
        RecoveryResult = recoveryResult;
        StartupValidationResult = startupValidationResult;
        Records = records;
        LegacyRecords = legacyRecords;
        _writerLock = writerLock;
        _ownsWriterLock = ownsWriterLock;
    }

    internal JsonColdStoreOptions Options { get; }

    internal JsonColdStoreStoreMetadata Metadata { get; }

    internal JsonColdStoreRecoveryResult RecoveryResult { get; }

    internal JsonColdStoreStartupValidationResult StartupValidationResult { get; }

    internal JsonColdStoreRecordStore Records { get; }

    internal JsonColdStoreLegacyRecordStore LegacyRecords { get; }

    internal static async Task<JsonColdStoreDatabaseSession> OpenAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock = true,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? legacyFolders = null,
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null)
    {
        return await OpenCoreAsync(
            options,
            acquireWriterLock,
            existingWriterLock: null,
            ownsWriterLock: acquireWriterLock,
            legacyFolders,
            conversionSettings,
            cancellationToken);
    }

    internal static async Task<JsonColdStoreDatabaseSession> OpenWithExistingWriterLockAsync(
        JsonColdStoreOptions options,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? legacyFolders = null)
    {
        ArgumentNullException.ThrowIfNull(writerLock);

        return await OpenCoreAsync(
            options,
            acquireWriterLock: true,
            existingWriterLock: writerLock,
            ownsWriterLock: false,
            legacyFolders,
            conversionSettings: null,
            cancellationToken);
    }

    private static async Task<JsonColdStoreDatabaseSession> OpenCoreAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock,
        JsonColdStoreDatabaseLock? existingWriterLock,
        bool ownsWriterLock,
        IReadOnlyCollection<string>? legacyFolders,
        JsonColdStoreEncryptionConversionSettings? conversionSettings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        // What the store file says about the files, for everything this session reads and writes.
        var files = new JsonColdStoreFileBinding();
        options = options with { Files = files };
        JsonColdStoreDatabaseLock? writerLock = existingWriterLock;
        try
        {
            if (acquireWriterLock && writerLock is null)
                writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options, cancellationToken);

            // A wrong integrity key is refused before the first file of a plain store is touched.
            if (acquireWriterLock)
                await JsonColdStoreEncryptionConversion.RefuseWrongIntegrityKeyAsync(options, cancellationToken);

            // A store file that is refused (a later format, a missing key) is refused before anything changes.
            var catalog = new JsonColdStoreCatalog(options);
            if (acquireWriterLock)
                _ = await catalog.LoadIfExistsOrCreateTransientAsync(cancellationToken);

            var deletedTemporaryFiles = acquireWriterLock
                ? JsonColdStoreTemporaryFileCleaner.DeleteOrphanedAtomicTempFiles(options.DatabaseDirectory)
                : 0;
            var metadata = acquireWriterLock
                ? await catalog.EnsureInitializedAsync(cancellationToken)
                : await catalog.LoadIfExistsOrCreateTransientAsync(cancellationToken);
            files.Take(metadata);
            var records = new JsonColdStoreRecordStore(
                options,
                metadata.Policy.EncryptionEnabled,
                allowStorageMutations: acquireWriterLock,
                protectRecordPayloads: metadata.Policy.EncryptionEnabled);
            var legacyRecords = new JsonColdStoreLegacyRecordStore(options);
            var recoveryResult = acquireWriterLock
                ? await records.RecoverPendingManifestsAsync(cancellationToken)
                : new JsonColdStoreRecoveryResult(0, 0);
            recoveryResult = recoveryResult with
            {
                DeletedTemporaryFiles = deletedTemporaryFiles,
            };
            // A key on a plain store (or a conversion a crash left half done) is finished by a writer, never a reader.
            // Recovery comes first: a pending save of a plain store is described by a plain file.
            if (acquireWriterLock)
            {
                (metadata, records) = await JsonColdStoreEncryptionConversion.EnsureEncryptedAsync(
                    options,
                    catalog,
                    metadata,
                    records,
                    conversionSettings,
                    legacyFolders,
                    cancellationToken);
            }

            var startupValidationResult = options.StartupMode == JsonColdStoreStartupMode.FullHydration
                ? await records.VerifyAllRecordsAsync(cancellationToken)
                : new JsonColdStoreStartupValidationResult(0);

            return new JsonColdStoreDatabaseSession(
                options,
                metadata,
                recoveryResult,
                startupValidationResult,
                records,
                legacyRecords,
                writerLock,
                ownsWriterLock);
        }
        catch
        {
            if (ownsWriterLock)
                writerLock?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownsWriterLock)
            _writerLock?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
