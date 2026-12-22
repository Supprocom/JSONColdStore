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

    internal JsonColdStoreStoreMetadata Metadata { get; set; }

    /// <summary>EF's logger of the caller that opened the session, for warnings made deep inside; null when it has none.</summary>
    internal Microsoft.EntityFrameworkCore.Diagnostics.IDiagnosticsLogger<Microsoft.EntityFrameworkCore.DbLoggerCategory.Infrastructure>? Logger { get; set; }

    internal JsonColdStoreRecoveryResult RecoveryResult { get; }

    internal JsonColdStoreStartupValidationResult StartupValidationResult { get; }

    internal JsonColdStoreRecordStore Records { get; }

    internal JsonColdStoreLegacyRecordStore LegacyRecords { get; }

    /// <summary>
    /// What this open did to encrypt a plain store, or null when it did nothing. A caller that has
    /// EF's logger reports it through JsonColdStoreWriterOpenLog.
    /// </summary>
    internal JsonColdStoreEncryptionConversionResult? EncryptionConversion { get; }

    internal static async Task<JsonColdStoreDatabaseSession> OpenAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock = true,
        CancellationToken cancellationToken = default,
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null,
        IReadOnlyCollection<string>? legacyFolders = null,
        Action<string>? onEncrypting = null)
    {
        return await OpenCoreAsync(
            options,
            acquireWriterLock,
            existingWriterLock: null,
            ownsWriterLock: acquireWriterLock,
            conversionSettings,
            legacyFolders,
            onEncrypting,
            cancellationToken);
    }

    internal static async Task<JsonColdStoreDatabaseSession> OpenWithExistingWriterLockAsync(
        JsonColdStoreOptions options,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken = default,
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null,
        IReadOnlyCollection<string>? legacyFolders = null,
        Action<string>? onEncrypting = null)
    {
        ArgumentNullException.ThrowIfNull(writerLock);

        return await OpenCoreAsync(
            options,
            acquireWriterLock: true,
            existingWriterLock: writerLock,
            ownsWriterLock: false,
            conversionSettings,
            legacyFolders,
            onEncrypting,
            cancellationToken);
    }

    private static async Task<JsonColdStoreDatabaseSession> OpenCoreAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock,
        JsonColdStoreDatabaseLock? existingWriterLock,
        bool ownsWriterLock,
        JsonColdStoreEncryptionConversionSettings? conversionSettings,
        IReadOnlyCollection<string>? legacyFolders,
        Action<string>? onEncrypting,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        options = options with { Files = new JsonColdStoreFileBinding() };
        JsonColdStoreDatabaseLock? writerLock = existingWriterLock;
        try
        {
            if (acquireWriterLock && writerLock is null)
                writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options, cancellationToken);

            // A wrong integrity key is refused before the first file of a plain store is touched.
            if (acquireWriterLock)
                await JsonColdStoreEncryptionConversion.RefuseWrongIntegrityKeyAsync(options, cancellationToken);

            JsonColdStoreStoreMetadata metadata;
            JsonColdStoreRecordStore records;
            JsonColdStoreRecoveryResult recoveryResult;
            JsonColdStoreEncryptionConversionResult? conversion = null;
            if (acquireWriterLock)
            {
                (metadata, records, recoveryResult) = await RecoverAsync(options, cancellationToken);

                // A key on a plain store (or a conversion a crash left half done) is finished by a writer, never a reader.
                var encrypted = await JsonColdStoreEncryptionConversion.EnsureEncryptedAsync(
                    options,
                    new JsonColdStoreCatalog(options),
                    metadata,
                    records,
                    conversionSettings,
                    legacyFolders,
                    onEncrypting,
                    cancellationToken);
                metadata = encrypted.Metadata;
                records = encrypted.Records;
                conversion = encrypted.Conversion;
            }
            else
            {
                metadata = await new JsonColdStoreCatalog(options).LoadIfExistsOrCreateTransientAsync(cancellationToken);
                options.Files!.Take(metadata);
                records = new JsonColdStoreRecordStore(
                    options,
                    metadata.Policy.EncryptionEnabled,
                    allowStorageMutations: false,
                    protectRecordPayloads: metadata.Policy.EncryptionEnabled);
                recoveryResult = new JsonColdStoreRecoveryResult(0, 0);
            }

            var legacyRecords = new JsonColdStoreLegacyRecordStore(options);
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

    /// <summary>
    /// The steps that finish what an earlier writer left: its temporary files, the store's metadata and its
    /// pending saves. The caller holds the writer lock.
    /// </summary>
    private static async Task<(JsonColdStoreStoreMetadata Metadata, JsonColdStoreRecordStore Records, JsonColdStoreRecoveryResult Result)> RecoverAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        // A store file that is refused (a later format, a missing key) is refused before anything changes.
        _ = await new JsonColdStoreCatalog(options).LoadIfExistsOrCreateTransientAsync(cancellationToken);
        var deletedTemporaryFiles = JsonColdStoreTemporaryFileCleaner.DeleteOrphanedAtomicTempFiles(
            options.DatabaseDirectory,
            options.RootDirectory);
        var metadata = await new JsonColdStoreCatalog(options).EnsureInitializedAsync(cancellationToken);
        if (options.Files is null)
            options = options with { Files = new JsonColdStoreFileBinding() };
        options.Files!.Take(metadata);
        var records = new JsonColdStoreRecordStore(
            options,
            metadata.Policy.EncryptionEnabled,
            allowStorageMutations: true,
            protectRecordPayloads: metadata.Policy.EncryptionEnabled);
        JsonColdStoreRecoveryResult result;
        try
        {
            result = await records.RecoverPendingManifestsAsync(cancellationToken);
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsTransientReplayException(exception))
        {
            throw CannotFinish(exception);
        }

        // A save that was finished here can have brought a new store file with it.
        if (result.CompletedManifests > 0)
        {
            metadata = await new JsonColdStoreCatalog(options).LoadAndValidateAsync(cancellationToken);
            options.Files!.Take(metadata);
        }

        return (metadata, records, result with { DeletedTemporaryFiles = deletedTemporaryFiles });
    }

    /// <summary>
    /// For a reader that meets a pending save: takes the writer lock once, without waiting. Got it, the writer
    /// is gone, so the save is finished here and Finished is true. Taken, a writer is at work. When this
    /// process may not write to the folder it can't take the lock either; that is returned as NoPermission,
    /// and the caller waits like for a writer at work. When the save can't be finished, it throws at once.
    /// </summary>
    internal static async Task<(bool Finished, Exception? NoPermission)> TryFinishPendingSaveAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        JsonColdStoreDatabaseLock writerLock;
        try
        {
            writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(
                options with { WriterLockTimeout = TimeSpan.Zero },
                cancellationToken);
        }
        catch (InvalidOperationException exception) when (exception.InnerException is not UnauthorizedAccessException)
        {
            return (false, null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return (false, exception);
        }

        using (writerLock)
            _ = await RecoverAsync(options, cancellationToken);

        return (true, null);
    }

    internal static IOException CannotFinish(Exception reason, string detail = "") =>
        new(
            "A save that already counted can't be finished, so reading would show old values. "
            + (reason.InnerException ?? reason).Message
            + detail
            + " Once that's gone, read again.",
            reason);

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
