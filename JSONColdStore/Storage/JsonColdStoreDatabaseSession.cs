using JSONColdStore.Infrastructure;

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
        JsonColdStoreEncryptionConversionSettings? conversionSettings = null,
        JsonColdStoreModelDescriptor? model = null)
    {
        return await OpenCoreAsync(
            options,
            acquireWriterLock,
            existingWriterLock: null,
            ownsWriterLock: acquireWriterLock,
            legacyFolders,
            conversionSettings,
            model,
            cancellationToken);
    }

    internal static async Task<JsonColdStoreDatabaseSession> OpenWithExistingWriterLockAsync(
        JsonColdStoreOptions options,
        JsonColdStoreDatabaseLock writerLock,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? legacyFolders = null,
        JsonColdStoreModelDescriptor? model = null)
    {
        ArgumentNullException.ThrowIfNull(writerLock);

        return await OpenCoreAsync(
            options,
            acquireWriterLock: true,
            existingWriterLock: writerLock,
            ownsWriterLock: false,
            legacyFolders,
            conversionSettings: null,
            model,
            cancellationToken);
    }

    private static async Task<JsonColdStoreDatabaseSession> OpenCoreAsync(
        JsonColdStoreOptions options,
        bool acquireWriterLock,
        JsonColdStoreDatabaseLock? existingWriterLock,
        bool ownsWriterLock,
        IReadOnlyCollection<string>? legacyFolders,
        JsonColdStoreEncryptionConversionSettings? conversionSettings,
        JsonColdStoreModelDescriptor? model,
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
                await catalog.ThrowIfRefusedAsync(cancellationToken);

            var deletedTemporaryFiles = acquireWriterLock
                ? JsonColdStoreTemporaryFileCleaner.DeleteOrphanedAtomicTempFiles(options.DatabaseDirectory, options.RootDirectory)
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
                ? await records.RecoverPendingManifestsAsync(
                    cancellationToken,
                    model is null
                        ? null
                        : (entityName, recordId, token) =>
                        {
                            // The entity store works on a session: this one has the parts recovery has opened.
                            var recovering = new JsonColdStoreDatabaseSession(
                                options,
                                metadata,
                                new JsonColdStoreRecoveryResult(0, 0),
                                new JsonColdStoreStartupValidationResult(0),
                                records,
                                legacyRecords,
                                writerLock,
                                ownsWriterLock: false);
                            return new JsonColdStoreEntityRecordStore(recovering, model)
                                .FinishRecoveredSaveAsync(entityName, recordId, token);
                        })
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
                    model,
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

    /// <summary>
    /// Runs a read without the writer lock. In a store with a key it is repeated when a save was applied while it
    /// ran; a store without one has no saves of the journal and is read as before.
    /// </summary>
    internal static Task<TResult> ReadBesideWritersAsync<TResult>(
        JsonColdStoreOptions options,
        Func<CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken,
        JsonColdStoreModelDescriptor? model = null) =>
        options.Encryption is null && options.Integrity.Key is null
            ? read(cancellationToken)
            : JsonColdStoreCommitSequence.ReadConsistentAsync(options, read, cancellationToken, model);

    /// <summary>
    /// For a reader that meets a pending save: takes the writer lock once, without waiting. Got it, the writer
    /// is gone, so the save is finished here and Finished is true. Taken, a writer is at work. When this
    /// process may not write to the folder it can't take the lock either; that is returned as NoPermission,
    /// and the caller waits like for a writer at work. When the save can't be finished, it throws at once.
    /// </summary>
    internal static async Task<(bool Finished, Exception? NoPermission)> TryFinishPendingSaveAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken,
        JsonColdStoreModelDescriptor? model = null)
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

        // Opening for writing finishes it.
        using (writerLock)
        {
            await using var session = await OpenWithExistingWriterLockAsync(
                options,
                writerLock,
                cancellationToken,
                // Finishing also converts a store that is due: its old-layout folders are converted with it.
                model is null ? null : JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(model),
                model);
        }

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
