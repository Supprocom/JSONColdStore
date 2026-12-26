using System.Data;
using System.Data.Common;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreTransactionManager :
    IDbContextTransactionManager,
    IRelationalTransactionManager
{
    private readonly JsonColdStoreOptions _options;
    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;
    private JsonColdStoreTransaction? _currentTransaction;

    public JsonColdStoreTransactionManager(
        IDbContextOptions contextOptions,
        ICurrentDbContext currentDbContext,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(contextOptions);
        ArgumentNullException.ThrowIfNull(currentDbContext);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");

        // BeginTransaction never reads the model, so the model's checks run here, at first use.
        JsonColdStoreConverterCheck.CheckOnce(currentDbContext.Context.Model);
    }

    public IDbContextTransaction? CurrentTransaction => _currentTransaction;

    internal JsonColdStoreTransaction? CurrentJsonColdStoreTransaction => _currentTransaction;

    public IDbContextTransaction BeginTransaction() =>
        BeginTransaction(IsolationLevel.Unspecified);

    public IDbContextTransaction BeginTransaction(IsolationLevel isolationLevel) =>
        BeginTransactionAsync(isolationLevel).GetAwaiter().GetResult();

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        BeginTransactionAsync(IsolationLevel.Unspecified, cancellationToken);

    public async Task<IDbContextTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_currentTransaction is not null)
            throw new InvalidOperationException("JSONColdStore already has an active transaction for this context.");

        var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(_options, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var transaction = new JsonColdStoreTransaction(
                this,
                _options,
                writerLock,
                isolationLevel,
                _logger);
            _currentTransaction = transaction;
            return transaction;
        }
        catch
        {
            writerLock.Dispose();
            throw;
        }
    }

    public void CommitTransaction()
    {
        var transaction = RequireCurrentTransaction();
        transaction.Commit();
    }

    public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        var transaction = RequireCurrentTransaction();
        return transaction.CommitAsync(cancellationToken);
    }

    public void RollbackTransaction()
    {
        var transaction = RequireCurrentTransaction();
        transaction.Rollback();
    }

    public Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        var transaction = RequireCurrentTransaction();
        return transaction.RollbackAsync(cancellationToken);
    }

    public IDbContextTransaction? UseTransaction(DbTransaction? transaction) =>
        throw Unsupported("External DbTransaction instances are not supported by JSONColdStore.");

    public IDbContextTransaction? UseTransaction(DbTransaction? transaction, Guid transactionId) =>
        throw Unsupported("External DbTransaction instances are not supported by JSONColdStore.");

    public Task<IDbContextTransaction?> UseTransactionAsync(
        DbTransaction? transaction,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<IDbContextTransaction?>(
            Unsupported("External DbTransaction instances are not supported by JSONColdStore."));
    }

    public Task<IDbContextTransaction?> UseTransactionAsync(
        DbTransaction? transaction,
        Guid transactionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<IDbContextTransaction?>(
            Unsupported("External DbTransaction instances are not supported by JSONColdStore."));
    }

    internal void Clear(JsonColdStoreTransaction transaction)
    {
        if (ReferenceEquals(_currentTransaction, transaction))
            _currentTransaction = null;
    }

    public void ResetState()
    {
        _currentTransaction?.Rollback();
        _currentTransaction = null;
    }

    public async Task ResetStateAsync(CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is not null)
            await _currentTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        _currentTransaction = null;
    }

    private JsonColdStoreTransaction RequireCurrentTransaction() =>
        _currentTransaction
        ?? throw new InvalidOperationException("JSONColdStore does not have an active transaction.");

    private static NotSupportedException Unsupported(string message) =>
        new("JSONColdStore EF provider support is incomplete: " + message);
}

internal sealed class JsonColdStoreTransaction : IDbContextTransaction
{
    private readonly JsonColdStoreTransactionManager _manager;
    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreDatabaseLock _writerLock;
    private readonly IDiagnosticsLogger<DbLoggerCategory.Infrastructure> _logger;
    private JsonColdStoreDatabaseSession? _session;
    private readonly List<(object Instance, string Hash)> _written = [];
    // Plain stores: what each record file the commit will change held when the transaction first staged it.
    private readonly Dictionary<string, (string[] Target, string? Hash)> _filesAsStaged = new(StringComparer.Ordinal);
    private JsonColdStoreModelDescriptor? _modelDescriptor;
    private IModel? _model;
    private bool _completed;
    private bool _disposed;

    internal JsonColdStoreTransaction(
        JsonColdStoreTransactionManager manager,
        JsonColdStoreOptions options,
        JsonColdStoreDatabaseLock writerLock,
        IsolationLevel isolationLevel,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writerLock = writerLock ?? throw new ArgumentNullException(nameof(writerLock));
        IsolationLevel = isolationLevel;
        TransactionId = Guid.NewGuid();
    }

    public Guid TransactionId { get; }

    public bool SupportsSavepoints => false;

    internal IsolationLevel IsolationLevel { get; }

    /// <summary>
    /// What the saves of this transaction have changed, staged as one journal batch that Commit writes. A save
    /// stages into a copy and <see cref="Publish"/>es it only when the whole save is accepted.
    /// </summary>
    internal JsonColdStoreJournalBatch Batch { get; private set; } = new(keepsDocuments: true);

    /// <summary>The session of the transaction, or null while nothing was saved in it.</summary>
    internal JsonColdStoreDatabaseSession? Session => _session;

    /// <summary>
    /// The one session of the transaction, opened with its writer lock at the first use and closed at its end.
    /// Its record store reads through <see cref="Batch"/>, so every read of this context sees its own saves.
    /// </summary>
    internal async Task<JsonColdStoreDatabaseSession> GetSessionAsync(
        IModel model,
        JsonColdStoreModelDescriptor modelDescriptor,
        CancellationToken cancellationToken)
    {
        ThrowIfCompleted();
        if (_model is not null && !ReferenceEquals(_model, model))
        {
            throw new InvalidOperationException(
                "JSONColdStore transactions cannot mix multiple EF models.");
        }

        if (_session is null)
        {
            _session = await OpenSessionAsync(modelDescriptor, cancellationToken).ConfigureAwait(false);
            JsonColdStoreWriterOpenLog.Report(_session, _logger);
            _session.Records.Overlay = Batch;
            _session.LegacyRecords.Overlay = Batch;
            _modelDescriptor = modelDescriptor;
            _model = model;
        }

        return _session;
    }

    /// <summary>
    /// Tests: this transaction writes its hash and index documents at every save, as 0.2.1 did. Before its first save.
    /// </summary>
    internal void WriteDocumentsAtEverySave()
    {
        if (!Batch.IsEmpty)
            throw new InvalidOperationException("The transaction has already saved.");

        Batch = new JsonColdStoreJournalBatch();
    }

    internal void Publish(JsonColdStoreJournalBatch batch, IEnumerable<(object Instance, string Hash)> written)
    {
        ThrowIfCompleted();
        _written.AddRange(written);
        if (_session is not null && JsonColdStoreEntityRecordStore.TracksHandEditsOf(_session))
        {
            foreach (var file in batch.Files.Where(file => JsonColdStoreRecordFiles.IsRecordPathSegments(file.Target)))
            {
                var key = string.Join('/', file.Target);
                if (!_filesAsStaged.ContainsKey(key))
                    _filesAsStaged[key] = (file.Target, HashOnDisk(file.Target));
            }
        }

        Batch = batch;
        if (_session is not null)
        {
            _session.Records.Overlay = batch;
            _session.LegacyRecords.Overlay = batch;
        }
    }

    private string? HashOnDisk(string[] target)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. target]);
        return JsonColdStoreFileSystem.FileOrLinkExists(path)
            ? JsonColdStoreHashStore.ComputeHash(JsonColdStoreSafeFiles.ReadAllBytes(_options.RootDirectory, path))
            : null;
    }

    // The writer lock doesn't stop a hand edit while the transaction is open: the commit must not erase one.
    private void ThrowIfEditedSinceStaged()
    {
        var edited = _filesAsStaged.Values
            .Where(file => HashOnDisk(file.Target) != file.Hash)
            .Select(file => $"'{string.Join('/', file.Target)}'")
            .ToArray();
        if (edited.Length > 0)
        {
            throw new DbUpdateConcurrencyException(
                "JSONColdStore record files were changed by hand while the transaction was open: "
                + string.Join(", ", edited) + ". Nothing of the transaction was saved.");
        }
    }

    private Task<JsonColdStoreDatabaseSession> OpenSessionAsync(
        JsonColdStoreModelDescriptor modelDescriptor,
        CancellationToken cancellationToken) =>
        JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(
            _options,
            _writerLock,
            cancellationToken,
            legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
            onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(_logger));

    public void Commit() => CommitAsync().GetAwaiter().GetResult();

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (_session is not null && !Batch.IsEmpty)
            {
                ThrowIfEditedSinceStaged();
                var entityStore = new JsonColdStoreEntityRecordStore(_session, _modelDescriptor!, Batch);
                await entityStore.CommitAsync(cancellationToken).ConfigureAwait(false);
                foreach (var (instance, hash) in _written)
                    JsonColdStoreReadState.Remember(instance, hash);

                JsonColdStoreRecoveryLog.ReportUnfinished(_session, _logger);
            }

            await CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
            await CompleteAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Rollback()
    {
        if (_completed)
            return;

        CompleteAsync().GetAwaiter().GetResult();
    }

    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Rollback();
        return Task.CompletedTask;
    }

    public void CreateSavepoint(string name) =>
        throw UnsupportedSavepoints();

    public Task CreateSavepointAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(UnsupportedSavepoints());
    }

    public void RollbackToSavepoint(string name) =>
        throw UnsupportedSavepoints();

    public Task RollbackToSavepointAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(UnsupportedSavepoints());
    }

    public void ReleaseSavepoint(string name) =>
        throw UnsupportedSavepoints();

    public Task ReleaseSavepointAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(UnsupportedSavepoints());
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!_completed)
            Rollback();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await ValueTask.CompletedTask;
    }

    // Ends the transaction: the session is closed first, then the writer lock is released.
    private async Task CompleteAsync()
    {
        if (_completed)
            return;

        _completed = true;
        Batch = new JsonColdStoreJournalBatch();
        _manager.Clear(this);
        try
        {
            if (_session is not null)
                await _session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _session = null;
            _writerLock.Dispose();
        }
    }

    private void ThrowIfCompleted()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed)
            throw new InvalidOperationException("The JSONColdStore transaction has already completed.");
    }

    private static NotSupportedException UnsupportedSavepoints() =>
        new("JSONColdStore EF provider support is incomplete: Savepoints are not implemented yet.");
}
