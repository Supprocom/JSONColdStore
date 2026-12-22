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
        JsonColdStoreEncryptionConversionResult? encryptionConversion,
        JsonColdStoreDatabaseLock? writerLock,
        bool ownsWriterLock)
    {
        Options = options;
        Metadata = metadata;
        RecoveryResult = recoveryResult;
        StartupValidationResult = startupValidationResult;
        Records = records;
        LegacyRecords = legacyRecords;
        EncryptionConversion = encryptionConversion;
        _writerLock = writerLock;
        _ownsWriterLock = ownsWriterLock;
    }

    internal JsonColdStoreOptions Options { get; }

    internal JsonColdStoreStoreMetadata Metadata { get; }

    internal JsonColdStoreRecoveryResult RecoveryResult { get; }

    internal JsonColdStoreStartupValidationResult StartupValidationResult { get; }

    internal JsonColdStoreRecordStore Records { get; }

    internal JsonColdStoreLegacyRecordStore LegacyRecords { get; }

    /// <summary>
    /// What this open did to encrypt a plain store, or null when it did nothing. A caller that has
    /// EF's logger reports it through JsonColdStoreEncryptionLog.
    /// </summary>
    internal JsonColdStoreEncryptionConversionResult? EncryptionConversion { get; }

    internal static async Task<JsonColdStoreDatabaseSession> OpenAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock = true,
        CancellationToken cancellationToken = default,
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null,
        IReadOnlyCollection<string>? legacyFolders = null)
    {
        return await OpenCoreAsync(
            options,
            acquireWriterLock,
            existingWriterLock: null,
            ownsWriterLock: acquireWriterLock,
            conversionSettings,
            legacyFolders,
            cancellationToken);
    }

    internal static async Task<JsonColdStoreDatabaseSession> OpenWithExistingWriterLockAsync(
        JsonColdStoreOptions options,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken = default,
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null,
        IReadOnlyCollection<string>? legacyFolders = null)
    {
        ArgumentNullException.ThrowIfNull(writerLock);

        return await OpenCoreAsync(
            options,
            acquireWriterLock: true,
            existingWriterLock: writerLock,
            ownsWriterLock: false,
            conversionSettings,
            legacyFolders,
            cancellationToken);
    }

    private static async Task<JsonColdStoreDatabaseSession> OpenCoreAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock,
        JsonColdStoreDatabaseLock? existingWriterLock,
        bool ownsWriterLock,
        JsonColdStoreEncryptionConversionSettings? conversionSettings,
        IReadOnlyCollection<string>? legacyFolders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        JsonColdStoreDatabaseLock? writerLock = existingWriterLock;
        try
        {
            if (acquireWriterLock && writerLock is null)
                writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options, cancellationToken);

            // A wrong integrity key is refused before the first file of a plain store is touched.
            if (acquireWriterLock)
                await JsonColdStoreEncryptionConversion.RefuseWrongIntegrityKeyAsync(options, cancellationToken);

            var deletedTemporaryFiles = acquireWriterLock
                ? JsonColdStoreTemporaryFileCleaner.DeleteOrphanedAtomicTempFiles(options.DatabaseDirectory)
                : 0;
            var catalog = new JsonColdStoreCatalog(options);
            var metadata = acquireWriterLock
                ? await catalog.EnsureInitializedAsync(cancellationToken)
                : await catalog.LoadIfExistsOrCreateTransientAsync(cancellationToken);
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
            JsonColdStoreEncryptionConversionResult? conversion = null;
            if (acquireWriterLock)
            {
                var encrypted = await JsonColdStoreEncryptionConversion.EnsureEncryptedAsync(
                    options,
                    catalog,
                    metadata,
                    records,
                    conversionSettings,
                    legacyFolders,
                    cancellationToken);
                metadata = encrypted.Metadata;
                records = encrypted.Records;
                conversion = encrypted.Conversion;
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
                conversion,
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
