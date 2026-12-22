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
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(contextOptions);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = contextOptions.FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? throw new InvalidOperationException("JSONColdStore options are not configured.");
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

    internal Task EnqueueSaveBatchAsync(
        JsonColdStoreTransactionalSaveBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return RequireCurrentTransaction().EnqueueAsync(batch, cancellationToken);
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
    private readonly List<JsonColdStoreTransactionalSaveBatch> _batches = [];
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

    // The same checks as outside a transaction, now, against the store plus what earlier saves of this transaction
    // queued. A save that is refused leaves the queue as it was.
    internal async Task EnqueueAsync(
        JsonColdStoreTransactionalSaveBatch batch,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        if (batch.Operations.Count == 0)
            return;

        // A descriptor is built per save, so the EF model itself is what must stay the same.
        if (_model is not null && !ReferenceEquals(_model, batch.Model))
        {
            throw new InvalidOperationException(
                "JSONColdStore transactions cannot mix multiple EF models.");
        }

        // Different keys with one record name in this transaction: refused now, nothing is written.
        var keyed = _batches.SelectMany(saved => saved.Operations)
            .Concat(batch.Operations)
            .Select(JsonColdStoreKeyCheck.FromOperation)
            .OfType<JsonColdStoreKeyedOperation>()
            .ToList();
        JsonColdStoreKeyCheck.ThrowIfNameIsShared(
            keyed,
            keyed.Count - batch.Operations.Count(operation => operation.KeyValues is not null));

        await using (var session = await OpenSessionAsync(batch.ModelDescriptor, cancellationToken).ConfigureAwait(false))
        {
            JsonColdStoreWriterOpenLog.Report(session, _logger);
            var entityStore = new JsonColdStoreEntityRecordStore(
                session,
                batch.ModelDescriptor,
                new JsonColdStoreJournalBatch());
            await JsonColdStoreTransactionChecks.CheckAsync(
                entityStore,
                _batches.SelectMany(saved => saved.Operations).ToArray(),
                batch.Operations,
                cancellationToken).ConfigureAwait(false);
        }

        _modelDescriptor ??= batch.ModelDescriptor;
        _model ??= batch.Model;
        _batches.Add(batch);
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
            if (_modelDescriptor is not null)
            {
                var operations = BuildFinalOperations();
                await using var session = await OpenSessionAsync(_modelDescriptor, cancellationToken)
                    .ConfigureAwait(false);
                JsonColdStoreWriterOpenLog.Report(session, _logger);
                var entityStore = new JsonColdStoreEntityRecordStore(
                    session,
                    _modelDescriptor,
                    new JsonColdStoreJournalBatch());
                await CommitOperationsAsync(entityStore, operations, cancellationToken)
                    .ConfigureAwait(false);
                JsonColdStoreRecoveryLog.ReportUnfinished(session, _logger);
            }

            Complete();
        }
        catch
        {
            Complete();
            throw;
        }
    }

    public void Rollback()
    {
        if (_completed)
            return;

        _batches.Clear();
        Complete();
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

    private IReadOnlyList<JsonColdStoreTransactionalOperation> BuildFinalOperations()
    {
        var operationsByRecord = new Dictionary<string, JsonColdStoreTransactionalOperation>(
            StringComparer.Ordinal);
        // A record whose first operation in this transaction is an insert must not exist in the store at
        // commit, whatever later saves in the transaction do to it. A record the transaction first deletes
        // may be added back.
        var insertedFirst = new HashSet<string>(StringComparer.Ordinal);

        foreach (var batch in _batches)
        {
            foreach (var operation in batch.Operations)
            {
                var key = operation.Descriptor.EntityName + "\u001F" + operation.RecordId;
                if (!operationsByRecord.ContainsKey(key)
                    && operation is JsonColdStoreTransactionalWrite { IsInsert: true })
                {
                    insertedFirst.Add(key);
                }

                operationsByRecord[key] = operation;
            }
        }

        foreach (var key in operationsByRecord.Keys.ToArray())
        {
            if (operationsByRecord[key] is JsonColdStoreTransactionalWrite write)
                operationsByRecord[key] = write with { IsInsert = insertedFirst.Contains(key) };
        }

        return operationsByRecord.Values
            .OrderBy(operation => operation.Descriptor.EntityName, StringComparer.Ordinal)
            .ThenBy(operation => operation.RecordId, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task CommitOperationsAsync(
        JsonColdStoreEntityRecordStore entityStore,
        IReadOnlyList<JsonColdStoreTransactionalOperation> operations,
        CancellationToken cancellationToken)
    {
        var orphanKeys = new HashSet<string>(StringComparer.Ordinal);
        var orphanDeletes = new List<JsonColdStoreTransactionalOperation>();
        foreach (var owner in operations.Where(operation => operation.OwnerKeyValues is not null).ToArray())
        {
            foreach (var record in await JsonColdStoreOwnedCleanup.FindAsync(
                         entityStore, entityStore.ModelDescriptor, owner.Descriptor, owner.OwnerKeyValues!, cancellationToken)
                     .ConfigureAwait(false))
            {
                var key = record.Descriptor.EntityName + "\u001F" + record.RecordId;
                if (!orphanKeys.Add(key)
                    || operations.Any(operation => operation.Descriptor.EntityName == record.Descriptor.EntityName
                        && operation.RecordId == record.RecordId && operation is JsonColdStoreTransactionalDelete))
                {
                    continue;
                }

                orphanDeletes.Add(new JsonColdStoreTransactionalDelete(record.Descriptor, record.RecordId));
            }
        }

        operations = orphanDeletes.Concat(operations).ToList();
        var writes = operations.OfType<JsonColdStoreTransactionalWrite>().ToArray();
        var deletedRecordIdsByEntity = operations
            .OfType<JsonColdStoreTransactionalDelete>()
            .GroupBy(operation => operation.Descriptor.EntityName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(operation => operation.RecordId).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

        await JsonColdStoreTransactionChecks.CheckAsync(entityStore, [], operations, cancellationToken)
            .ConfigureAwait(false);

        foreach (var delete in operations.OfType<JsonColdStoreTransactionalDelete>())
        {
            await entityStore.DeleteEntityAsync(delete, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var write in writes)
        {
            deletedRecordIdsByEntity.TryGetValue(
                write.Descriptor.EntityName,
                out var ignoredRecordIds);
            await entityStore.WriteEntityAsync(
                write,
                ignoredRecordIds,
                cancellationToken).ConfigureAwait(false);
        }

        await entityStore.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Complete()
    {
        _completed = true;
        _batches.Clear();
        _manager.Clear(this);
        _writerLock.Dispose();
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

internal sealed record JsonColdStoreTransactionalSaveBatch(
    IModel Model,
    JsonColdStoreModelDescriptor ModelDescriptor,
    IReadOnlyList<JsonColdStoreTransactionalOperation> Operations);

internal abstract record JsonColdStoreTransactionalOperation(
    JsonColdStoreEntityDescriptor Descriptor,
    string RecordId)
{
    // Set only for a key that may share its record name with another key (JsonColdStoreKeyCheck).
    internal IReadOnlyList<object?>? KeyValues { get; init; }

    internal Microsoft.EntityFrameworkCore.Update.IUpdateEntry? Entry { get; init; }

    // Set for an owner that is inserted or removed: the owned records stored under its key go with it.
    internal object?[]? OwnerKeyValues { get; init; }
}

internal sealed record JsonColdStoreTransactionalWrite(
    JsonColdStoreEntityDescriptor Descriptor,
    string RecordId,
    byte[] Payload,
    IReadOnlyList<JsonColdStoreTransactionalIndexValue> IndexValues,
    bool IsInsert)
    : JsonColdStoreTransactionalOperation(Descriptor, RecordId);

internal sealed record JsonColdStoreTransactionalDelete(
    JsonColdStoreEntityDescriptor Descriptor,
    string RecordId)
    : JsonColdStoreTransactionalOperation(Descriptor, RecordId);

internal sealed record JsonColdStoreTransactionalIndexValue(
    JsonColdStoreIndexDescriptor Index,
    string IndexKey,
    IReadOnlyList<object?> Values);
