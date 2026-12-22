using System.Collections.Concurrent;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>What the one-time rebuild of the indexes of a store written before 0.2.0 met. It holds no value of any record.</summary>
internal sealed class JsonColdStoreIndexRebuildReport
{
    internal UnreadableRecords Unreadable { get; } = new();

    /// <summary>A unique index whose value more than one record holds: type, index and the record names. Both stay in the index.</summary>
    internal List<string> Duplicates { get; } = [];

    /// <summary>Types that have records and not one can be read: their index files were deleted instead of rebuilt.</summary>
    internal List<string> TypesWithoutReadableRecords { get; } = [];

    /// <summary>Folders of types the model doesn't know: their index files were deleted.</summary>
    internal List<string> UnknownTypesCleared { get; } = [];

    internal sealed class UnreadableRecords
    {
        private readonly List<string> _items = [];

        internal int Count => _items.Count;

        internal IReadOnlyList<string> Items => _items;

        // The kind of problem only: a reader's message can quote a value of the record, and values stay out of the log.
        internal void Add(string record, Exception reason) =>
            _items.Add(
                $"{record} ({reason.GetType().Name}"
                + (reason is System.Text.Json.JsonException { Path: { Length: > 0 } path } ? " at " + path : string.Empty)
                + ")");
    }
}

/// <summary>
/// The indexes of a store created before 0.2.0 (no journal) may lack a record after a crash. The first writer
/// rebuilds all of them once and sets <c>indexesRebuiltAt</c> in <c>_store.json</c>, in the same journal entry.
/// A reader never answers from them before that: it takes the writer lock if it can and rebuilds, otherwise
/// queries read the records.
/// </summary>
internal static class JsonColdStoreOldIndexes
{
    internal static readonly EventId Rebuilding = new(63031, "JsonColdStore.RebuildingOldIndexes");
    internal static readonly EventId Rebuilt = new(63032, "JsonColdStore.RebuiltOldIndexes");
    internal static readonly EventId ReadingRecords = new(63033, "JsonColdStore.OldIndexesNotTrusted");

    private static readonly ConcurrentDictionary<string, byte> ReaderWarned = new(StringComparer.Ordinal);

    internal static void ReportStarting(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        string directory,
        string providerVersion) =>
        JsonColdStoreWarnings.Warn(
            logger,
            Rebuilding,
            "Rebuilding the indexes of {Directory} once. The store was written by {Version}, before 0.2.0, "
            + "and a crash of such a version can leave an index without a record. This happens once for this store.",
            directory,
            directory,
            providerVersion);

    internal static void ReportDone(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        string directory,
        int records,
        int indexes,
        JsonColdStoreIndexRebuildReport report)
    {
        var detail = $"Rebuilt the indexes of {directory}: {records} records, {indexes} indexes. This happened once and won't again for this store.";
        if (report.Duplicates.Count > 0)
        {
            detail += " Unique indexes with a value held by more than one record (nothing was deleted, both stay in the index, "
                + "new duplicates are refused): " + string.Join("; ", report.Duplicates) + ".";
        }

        if (report.Unreadable.Count > 0)
        {
            detail += " Records that could not be read (an index holds such a record only under the values its old index file had it under): "
                + string.Join("; ", report.Unreadable.Items) + ".";
        }

        if (report.TypesWithoutReadableRecords.Count > 0)
        {
            detail += " Types with records of which none could be read, so their index files were deleted (the next save or index read of such a type says the index is missing, or builds it once its records can be read): "
                + string.Join("; ", report.TypesWithoutReadableRecords) + ".";
        }

        if (report.UnknownTypesCleared.Count > 0)
        {
            detail += " Index files of folders that are not in this model were deleted: "
                + string.Join(", ", report.UnknownTypesCleared) + ".";
        }

        JsonColdStoreWarnings.Warn(logger, Rebuilt, "{Detail}", directory, detail);
    }

    /// <summary>
    /// Opens a reader session. When the store's indexes still wait for their rebuild and this process may take
    /// the writer lock, it rebuilds them first, as a pending save is finished first, and opens again.
    /// </summary>
    internal static async Task<JsonColdStoreDatabaseSession> OpenReaderAsync(
        JsonColdStoreOptions options,
        JsonColdStoreModelDescriptor modelDescriptor,
        IInfrastructure<IServiceProvider> services,
        CancellationToken cancellationToken)
    {
        var session = await JsonColdStoreDatabaseSession.OpenAsync(options, acquireWriterLock: false, cancellationToken)
            .ConfigureAwait(false);
        if (!session.Metadata.IndexesNeedRebuild)
            return session;

        var logger = services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>();
        var metadata = session.Metadata;

        // A key that isn't in the store yet is added by a writer's open; a reader doesn't start that.
        var plainStoreWithKey = (options.Encryption is not null) != metadata.Policy.EncryptionEnabled || metadata.EncryptionPending;
        if (!plainStoreWithKey && await TryRebuildAsWriterAsync(options, modelDescriptor, logger, cancellationToken).ConfigureAwait(false))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return await JsonColdStoreDatabaseSession.OpenAsync(options, acquireWriterLock: false, cancellationToken)
                .ConfigureAwait(false);
        }

        if (ReaderWarned.TryAdd(options.DatabaseDirectory, 0))
        {
            JsonColdStoreWarnings.Warn(
                logger,
                ReadingRecords,
                "{Detail}",
                options.DatabaseDirectory,
                $"The indexes of {options.DatabaseDirectory} were written by {metadata.ProviderVersion}, before 0.2.0, and have not been rebuilt yet, "
                + "so a query that filters on them would read every record, which needs an allowed scan. The first save, or a process that may write to the folder, rebuilds them once.");
        }

        return session;
    }

    private static async Task<bool> TryRebuildAsWriterAsync(
        JsonColdStoreOptions options,
        JsonColdStoreModelDescriptor modelDescriptor,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure>? logger,
        CancellationToken cancellationToken)
    {
        JsonColdStoreDatabaseLock writerLock;
        try
        {
            writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(
                options with { WriterLockTimeout = TimeSpan.Zero },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        using (writerLock)
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(
                options,
                writerLock,
                cancellationToken).ConfigureAwait(false);
            session.Logger = logger;
            var store = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
            await store.RebuildIndexesOfOldStoreAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }
}
