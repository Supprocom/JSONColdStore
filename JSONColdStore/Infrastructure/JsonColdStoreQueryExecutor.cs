using System.Diagnostics.CodeAnalysis;
using System.Collections;
using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using System.Globalization;
using System.Runtime.CompilerServices;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;

namespace JSONColdStore.Infrastructure;

internal static class JsonColdStoreQueryExecutor
{
    private static readonly MethodInfo ExecuteTypedMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(ExecuteTyped), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");
    private static readonly MethodInfo CreateSequenceListMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(CreateSequenceList), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");
    private static readonly MethodInfo ExecuteAsyncEnumerableMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(ExecuteAsyncEnumerable), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");
    private static readonly MethodInfo ExecuteTaskMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(ExecuteTask), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");
    private static readonly object RejectedByFilter = new();

    // A test lets a save happen between the two reads of a query that filters on related records. A read
    // without the writer lock is then repeated as a whole (JsonColdStoreCommitSequence.ReadConsistentAsync).
    internal static readonly AsyncLocal<Action?> BeforeSecondRead = new();
    private static readonly MethodInfo ExecuteUpdateTypedMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(ExecuteUpdateTyped), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");
    private static readonly MethodInfo ExecuteUpdateTaskMethod =
        typeof(JsonColdStoreQueryExecutor)
            .GetMethod(nameof(ExecuteUpdateTask), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query executor is misconfigured.");

    internal static TResult Execute<TResult>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        Expression query,
        bool async)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(queryContext);
        ArgumentNullException.ThrowIfNull(query);

        var plan = JsonColdStoreQueryPlan.Create(query, queryContext);
        var currentOptions = queryContext.Context.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options
            ?? options;
        plan = plan with { Gate = JsonColdStoreScanGate.ForQuery(currentOptions.FullScanPolicy, plan.ExplicitScan) };

        if (plan.UpdateAssignments.Count > 0)
        {
            if (async)
            {
                var asyncResult = CreateExecuteUpdateAsyncResult<TResult>(
                    currentOptions,
                    queryContext,
                    plan);
                return (TResult)asyncResult;
            }

            if (typeof(TResult) != typeof(int))
                throw Unsupported("The ExecuteUpdate result shape is not supported.");

            try
            {
                var updated = ExecuteUpdateTypedMethod
                    .MakeGenericMethod(plan.EntityType)
                    .Invoke(null, [currentOptions, queryContext, plan]);
                return (TResult)updated!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }

        if (async)
        {
            var asyncResult = CreateAsyncResult<TResult>(
                currentOptions,
                queryContext,
                plan);
            return (TResult)asyncResult;
        }

        try
        {
            var result = ExecuteTypedMethod
                .MakeGenericMethod(plan.EntityType, typeof(TResult))
                .Invoke(null, [currentOptions, queryContext, plan]);
            return (TResult)result!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    private static object CreateAsyncResult<TResult>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
    {
        var resultType = typeof(TResult);
        if (resultType.IsGenericType
            && resultType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            var entityType = resultType.GetGenericArguments()[0];
            return ExecuteAsyncEnumerableMethod
                .MakeGenericMethod(plan.EntityType, entityType)
                .Invoke(null, [options, queryContext, plan, CancellationToken.None])!;
        }

        if (resultType.IsGenericType
            && resultType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var terminalType = resultType.GetGenericArguments()[0];
            return ExecuteTaskMethod
                .MakeGenericMethod(plan.EntityType, terminalType)
                .Invoke(null, [options, queryContext, plan])!;
        }

        throw Unsupported("The async LINQ query result shape is not supported.");
    }

    private static object CreateExecuteUpdateAsyncResult<TResult>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
    {
        var resultType = typeof(TResult);
        if (resultType.IsGenericType
            && resultType.GetGenericTypeDefinition() == typeof(Task<>)
            && resultType.GetGenericArguments()[0] == typeof(int))
        {
            return ExecuteUpdateTaskMethod
                .MakeGenericMethod(plan.EntityType)
                .Invoke(null, [options, queryContext, plan])!;
        }

        throw Unsupported("The async ExecuteUpdate result shape is not supported.");
    }

    private static object? ExecuteTyped<TEntity, TResult>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        var results = ExecuteSequenceAsync<TEntity>(
                options,
                queryContext,
                plan,
                queryContext.CancellationToken)
            .GetAwaiter()
            .GetResult();

        return plan.Terminal == JsonColdStoreQueryTerminal.Sequence
            ? CreateSequenceResult<TEntity, TResult>(results, queryContext, plan)
            : ApplyTerminal<TEntity, TResult>(results, queryContext, plan);
    }

    private static async IAsyncEnumerable<TElement> ExecuteAsyncEnumerable<TEntity, TElement>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var effectiveCancellationToken = cancellationToken.CanBeCanceled
            ? cancellationToken
            : queryContext.CancellationToken;
        var results = await ExecuteSequenceAsync<TEntity>(
                options,
                queryContext,
                plan,
                effectiveCancellationToken)
            .ConfigureAwait(false);
        var projected = CreateSequenceList<TEntity, TElement>(results, queryContext, plan);

        foreach (var entity in projected)
        {
            effectiveCancellationToken.ThrowIfCancellationRequested();
            yield return entity;
        }
    }

    private static async Task<TTerminal> ExecuteTask<TEntity, TTerminal>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        var results = await ExecuteSequenceAsync<TEntity>(
                options,
                queryContext,
                plan,
                queryContext.CancellationToken)
            .ConfigureAwait(false);
        var terminal = ApplyTerminal<TEntity, TTerminal>(results, queryContext, plan);
        return (TTerminal)terminal!;
    }

    private static int ExecuteUpdateTyped<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class =>
        ExecuteUpdateAsync<TEntity>(
                options,
                queryContext,
                plan,
                queryContext.CancellationToken)
            .GetAwaiter()
            .GetResult();

    private static Task<int> ExecuteUpdateTask<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class =>
        ExecuteUpdateAsync<TEntity>(
            options,
            queryContext,
            plan,
            queryContext.CancellationToken);

    private static JsonColdStoreTransaction? CurrentTransaction(QueryContext queryContext) =>
        (queryContext.Context.GetService<IDbContextTransactionManager>() as JsonColdStoreTransactionManager)
            ?.CurrentJsonColdStoreTransaction;

    private static async Task<List<TEntity>> ExecuteSequenceAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        // The read is repeated when a save was applied while it ran; tracking happens once, after. A context
        // with a transaction that has saved reads through the transaction: nobody else can save meanwhile.
        var transaction = CurrentTransaction(queryContext);
        var read = transaction?.Session is not null
            ? await ReadSequenceAsync<TEntity>(options, queryContext, plan, transaction, cancellationToken)
                .ConfigureAwait(false)
            : await JsonColdStoreCommitSequence.ReadConsistentAsync(
                options,
                token => ReadSequenceAsync<TEntity>(options, queryContext, plan, null, token),
                cancellationToken)
            .ConfigureAwait(false);
        if (read.TrackEntityResults)
        {
            foreach (var includedEntity in read.IncludedEntities.Where(included => !included.IsJoinRecord))
                _ = TrackEntityResult(queryContext, includedEntity.Descriptor, includedEntity.Entity);

            var results = TrackEntityResults(queryContext, read.EntityDescriptor, read.Results);
            TrackJoinRecords(queryContext, read.IncludedEntities.Where(included => included.IsJoinRecord));
            return results;
        }

        return read.Results;
    }

    private sealed record SequenceRead<TEntity>(
        List<TEntity> Results,
        List<JsonColdStoreMaterializedEntity> IncludedEntities,
        JsonColdStoreEntityDescriptor EntityDescriptor,
        bool TrackEntityResults);

    private static async Task<SequenceRead<TEntity>> ReadSequenceAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreTransaction? transaction,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(queryContext.Context).ForRoot(plan.SharedRootName);
        await using var ownedSession = transaction?.Session is not null
            ? null
            : await JsonColdStoreOldIndexes.OpenReaderAsync(
                    options,
                    modelDescriptor,
                    queryContext.Context,
                    cancellationToken)
                .ConfigureAwait(false);
        var session = ownedSession ?? transaction!.Session!;
        // The transaction's own saves are in its batch; what this read stages (a missing index) is dropped with the copy.
        var entityStore = transaction is null
            ? new JsonColdStoreEntityRecordStore(session, modelDescriptor)
            : new JsonColdStoreEntityRecordStore(session, modelDescriptor, transaction.Batch.Clone());
        var entityDescriptor = modelDescriptor.FindEntity(typeof(TEntity));
        var candidates = await ReadCandidatesAsync<TEntity>(
                queryContext,
                entityStore,
                entityDescriptor,
                plan,
                cancellationToken)
            .ConfigureAwait(false);
        await LoadOwnedForQueryAsync(entityStore, modelDescriptor, entityDescriptor, plan, candidates, cancellationToken)
            .ConfigureAwait(false);
        var trackEntityResults = ShouldTrackEntityResults(queryContext, entityDescriptor, plan);
        var loadIncludes = ShouldLoadIncludes(entityDescriptor, plan);

        var countsOnly = plan.Terminal is JsonColdStoreQueryTerminal.Count
            or JsonColdStoreQueryTerminal.LongCount
            or JsonColdStoreQueryTerminal.Any;
        // A count sees the projected values only after a Distinct over them.
        IReadOnlyCollection<string> projectionPaths = countsOnly && plan.ProjectedSteps.Count == 0 ? [] : plan.ProjectionPaths;
        var paths = plan.FilterPaths.Union(projectionPaths, StringComparer.Ordinal).ToArray();

        List<TEntity> filtered;
        var alreadyOrdered = false;
        if (paths.Length == 0)
        {
            filtered = Filter(queryContext, plan, candidates, dropped: null);
        }
        else
        {
            // The related records are loaded into these instances, which filter and order.
            var dropped = await LoadRelatedForQueryAsync(
                    entityStore,
                    modelDescriptor,
                    queryContext,
                    plan,
                    typeof(TEntity),
                    paths,
                    candidates,
                    cancellationToken)
                .ConfigureAwait(false);
            filtered = Filter(queryContext, plan, candidates, dropped);
            ApplyOrdering(filtered, queryContext, plan);
            alreadyOrdered = true;
        }

        // A required reference is an inner join in EF: an entity whose required principal is rejected
        // by a filter (or missing) leaves the results. The drops are found by a trial include load
        // and applied before ordering and paging so Skip and Take count only the surviving rows.
        if (loadIncludes
            && new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters, plan.Gate)
                .EnableDrops(typeof(TEntity), plan.Includes))
        {
            var droppedRoots = new HashSet<object>(ReferenceEqualityComparer.Instance);
            _ = await LoadIncludesAsync(
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    queryContext,
                    plan,
                    filtered,
                    resolveTrackedEntities: false,
                    cancellationToken,
                    droppedRoots)
                .ConfigureAwait(false);
            if (droppedRoots.Count > 0)
                filtered = filtered.Where(entity => !droppedRoots.Contains(entity)).ToList();
        }

        if (!alreadyOrdered)
            ApplyOrdering(filtered, queryContext, plan);
        ApplyPaging(filtered, queryContext, plan);
        await ApplyLaterStepsAsync(
                entityStore,
                modelDescriptor,
                queryContext,
                plan,
                projectionPaths,
                filtered,
                cancellationToken)
            .ConfigureAwait(false);

        // The caller gets records without navigations it did not ask for, so those that had related records loaded
        // into them are read once more. A projection over related records reads them; it never returns the record
        // itself (guard).
        if (!countsOnly
            && projectionPaths.Count == 0
            && (paths.Length > 0 || plan.LaterSteps.Any(step => step.RelatedPaths.Count > 0)))
        {
            filtered = await ReadAgainAsync(
                    queryContext,
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    plan,
                    filtered,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (loadIncludes && trackEntityResults)
            filtered = ResolveTrackedEntityReferences(queryContext, entityDescriptor, filtered);
        var includedEntities = new List<JsonColdStoreMaterializedEntity>();
        if (loadIncludes)
        {
            includedEntities = await LoadIncludesAsync(
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    queryContext,
                    plan,
                    filtered,
                    resolveTrackedEntities: trackEntityResults,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (trackEntityResults)
        {
            await ThrowIfTrackingWouldMergeTwoTypes(
                queryContext,
                modelDescriptor,
                entityStore,
                filtered.Cast<object>().Concat(includedEntities
                    .Where(included => !included.Descriptor.IsSharedType && !included.IsJoinRecord)
                    .Select(included => included.Entity))).ConfigureAwait(false);
        }

        return new SequenceRead<TEntity>(filtered, includedEntities, entityDescriptor, trackEntityResults);
    }

    // Tracking keeps one instance per key of a hierarchy. A key stored under two types would be answered with
    // one of the two records twice and the other one not at all. The store is only asked when two types meet.
    private static async Task ThrowIfTrackingWouldMergeTwoTypes(
        QueryContext queryContext,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        IEnumerable<object> entities)
    {
        var seen = new Dictionary<(string Hierarchy, string RecordId), Type>();
        var trackedAdded = false;
        foreach (var entity in entities)
        {
            var descriptor = modelDescriptor.FindEntity(entity.GetType());
            var types = entityStore.TypesOfHierarchy(descriptor);
            if (types.Count < 2)
                continue;

            if (!trackedAdded)
            {
                trackedAdded = true;
                foreach (var entry in queryContext.Context.ChangeTracker.Entries())
                {
                    if (entry.Metadata.HasSharedClrType || entry.Metadata.IsOwned())
                        continue;

                    var other = modelDescriptor.FindEntity(entry.Metadata);
                    var otherTypes = entityStore.TypesOfHierarchy(other);
                    if (otherTypes.Count > 1)
                        seen[(otherTypes[0].EntityName, JsonColdStoreKeyNames.Identity(other, entry.Entity))] = entry.Entity.GetType();
                }
            }

            var key = (types[0].EntityName, JsonColdStoreKeyNames.Identity(descriptor, entity));
            if (seen.TryGetValue(key, out var first) && first != entity.GetType())
            {
                var holding = await entityStore
                    .TypesHoldingKeyAsync(descriptor, descriptor.Key.GetKeyValues(entity))
                    .ConfigureAwait(false);
                if (holding.Count >= 2)
                {
                    throw JsonColdStoreEntityRecordStore.KeyInTwoTypes(
                        entityStore.Options,
                        descriptor.Key.ShowKey(descriptor.Key.GetKeyValues(entity)),
                        (holding[0].Type.EntityName, holding[0].RecordId),
                        (holding[1].Type.EntityName, holding[1].RecordId));
                }
            }

            seen[key] = entity.GetType();
        }
    }

    // Owned objects are part of their owner: loaded before the filters, which may use them. A count
    // without a filter cannot see them, so it does not load them.
    private static Task LoadOwnedForQueryAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        List<TEntity> candidates,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        if (!entityDescriptor.HasOwnedNavigationsHereOrBelow || entityDescriptor.IsReadAsDictionary)
            return Task.CompletedTask;

        if (plan.Filters.Count == 0
            && plan.LaterSteps.Count == 0
            && plan.ProjectedSteps.Count == 0
            && plan.Terminal is JsonColdStoreQueryTerminal.Count or JsonColdStoreQueryTerminal.LongCount)
        {
            return Task.CompletedTask;
        }

        return JsonColdStoreOwnedLoader.LoadAsync(
            entityStore,
            modelDescriptor,
            entityDescriptor,
            candidates.Cast<object>().ToList(),
            plan.Gate,
            cancellationToken);
    }

    private static async Task<int> ExecuteUpdateAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        if (plan.UpdateAssignments.Count == 0)
            throw Unsupported("ExecuteUpdate requires at least one SetProperty assignment.");

        var modelDescriptor = JsonColdStoreModelDescriptor.Create(queryContext.Context).ForRoot(plan.SharedRootName);
        // Inside a transaction the update is staged into a copy of its batch, like a save.
        var transaction = CurrentTransaction(queryContext);
        await using var ownedSession = transaction is not null
            ? null
            : await JsonColdStoreDatabaseSession.OpenAsync(
                    options,
                    acquireWriterLock: true,
                    cancellationToken,
                    legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(modelDescriptor),
                    onEncrypting: JsonColdStoreWriterOpenLog.Encrypting(queryContext.Context))
                .ConfigureAwait(false);
        var session = ownedSession
            ?? await transaction!.GetSessionAsync(queryContext.Context.Model, modelDescriptor, cancellationToken)
                .ConfigureAwait(false);
        if (ownedSession is not null)
            JsonColdStoreWriterOpenLog.Report(session, queryContext.Context);

        var updateBatch = transaction is not null ? transaction.Batch.Clone() : new JsonColdStoreJournalBatch();
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor, updateBatch);
        var entityDescriptor = modelDescriptor.FindEntity(typeof(TEntity));
        await entityStore.ConvertStoredValuesAsync(cancellationToken).ConfigureAwait(false);
        await new JsonColdStoreEntityRecordStore(session, modelDescriptor)
            .ImportOwnersFromOldLayoutAsync(cancellationToken)
            .ConfigureAwait(false);
        await entityStore.SynchronizeModelAsync(cancellationToken).ConfigureAwait(false);
        await entityStore.AbsorbHandEditsAsync(
                [(entityDescriptor, true)],
                queryContext.Context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>(),
                cancellationToken)
            .ConfigureAwait(false);
        var candidates = await ReadCandidatesAsync<TEntity>(
                queryContext,
                entityStore,
                entityDescriptor,
                plan,
                cancellationToken)
            .ConfigureAwait(false);
        await LoadOwnedForQueryAsync(entityStore, modelDescriptor, entityDescriptor, plan, candidates, cancellationToken)
            .ConfigureAwait(false);
        List<TEntity> matched;
        if (plan.FilterPaths.Count == 0)
        {
            matched = Filter(queryContext, plan, candidates, dropped: null);
        }
        else
        {
            var dropped = await LoadRelatedForQueryAsync(
                    entityStore,
                    modelDescriptor,
                    queryContext,
                    plan,
                    typeof(TEntity),
                    plan.FilterPaths,
                    candidates,
                    cancellationToken)
                .ConfigureAwait(false);
            matched = await ReadAgainAsync(
                    queryContext,
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    plan,
                    Filter(queryContext, plan, candidates, dropped),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (matched.Count == 0)
            return 0;

        var assignmentAppliers = plan.UpdateAssignments
            .Select(assignment => CreateUpdateAssignment<TEntity>(
                queryContext,
                entityDescriptor,
                assignment))
            .ToArray();
        foreach (var entity in matched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var apply in assignmentAppliers)
                apply(entity);
        }

        await JsonColdStoreConcurrencyTokens.RenewAsync(
                entityStore.Options,
                matched
                    .Select(entity => (
                        (object)entity,
                        // A record of a derived type has the row versions of its own type.
                        modelDescriptor.FindEntity(entity.GetType())))
                    .ToList(),
                cancellationToken)
            .ConfigureAwait(false);

        // A record is named, checked and written under its own type, which may be derived from the queried one.
        var updates = new List<(TEntity Entity, JsonColdStoreEntityDescriptor Descriptor, string RecordId)>(matched.Count);
        foreach (var entity in matched)
        {
            var descriptor = modelDescriptor.FindEntity(entity.GetType());
            var recordId = await entityStore.ResolveRecordIdAsync(
                descriptor, descriptor.Key.GetKeyValues(entity), cancellationToken).ConfigureAwait(false);
            updates.Add((entity, descriptor, recordId));
        }

        var updatedRecordIds = updates
            .GroupBy(update => update.Descriptor.EntityName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(update => update.RecordId).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        // The values the updated records hold now do not count, in whichever type of the hierarchy they are.
        entityStore.PendingReplacedRecordIds = updatedRecordIds;
        await ValidateExecuteUpdateUniqueIndexesAsync(
                entityStore,
                updates,
                updatedRecordIds,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await entityStore.WriteEntityAsync(
                    update.Entity,
                    update.Descriptor,
                    updatedRecordIds[update.Descriptor.EntityName],
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (transaction is not null)
        {
            transaction.Publish(updateBatch, entityStore.Written);
            return matched.Count;
        }

        await entityStore.CommitAsync(cancellationToken).ConfigureAwait(false);
        JsonColdStoreRecoveryLog.ReportUnfinished(session, queryContext.Context);
        return matched.Count;
    }

    private static List<TEntity> Filter<TEntity>(
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        List<TEntity> candidates,
        HashSet<object>? dropped)
        where TEntity : class
    {
        var predicates = plan.Filters
            .Select(filter => CreatePredicate<TEntity>(queryContext, filter))
            .ToArray();
        return candidates
            .Where(entity => dropped?.Contains(entity) != true && predicates.All(predicate => predicate(entity)))
            .ToList();
    }

    // Loads the navigations that filters, orderings or a projection read. Returns the records that a
    // required reference to a missing or filtered-out record removes, as EF Core's inner join does.
    private static async Task<HashSet<object>> LoadRelatedForQueryAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        Type rootType,
        IReadOnlyCollection<string> paths,
        List<TEntity> records,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var split = paths.Select(path => path.Split('.')).ToArray();
        var filterResolver = new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters, plan.Gate);
        _ = filterResolver.EnableDrops(rootType, split.Select(path => new JsonColdStoreQueryInclude(path)));
        var dropped = new HashSet<object>(ReferenceEqualityComparer.Instance);
        await LoadRelatedAsync(
                entityStore,
                modelDescriptor,
                queryContext,
                filterResolver,
                records.Cast<object>().ToArray(),
                split,
                dropped,
                cancellationToken)
            .ConfigureAwait(false);
        return dropped;
    }

    // One level of every path at a time, so that two paths with a common start load it once.
    internal static async Task LoadRelatedAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        IReadOnlyList<object> sources,
        IReadOnlyList<string[]> paths,
        HashSet<object> dropped,
        CancellationToken cancellationToken)
    {
        // A source of a derived type may have navigations of its own.
        foreach (var group in sources.GroupBy(source => source.GetType()).ToList())
        {
            var descriptor = modelDescriptor.FindEntity(group.Key);
            var ofType = group.ToArray();
            foreach (var level in paths.GroupBy(path => path[0], StringComparer.Ordinal))
            {
                var reference = descriptor.FindReferenceNavigation(level.Key);
                var property = reference?.PropertyInfo
                    ?? descriptor.FindCollectionNavigation(level.Key)?.PropertyInfo
                    ?? descriptor.FindSkipCollectionNavigation(level.Key)?.PropertyInfo;
                if (property is null)
                {
                    // A navigation that is only a field is not loaded, so the query would read it empty.
                    var type = queryContext.Context.Model.FindEntityType(group.Key);
                    if (type?.FindNavigation(level.Key) is { PropertyInfo: null, ForeignKey.IsOwnership: false }
                        || type?.FindSkipNavigation(level.Key) is { PropertyInfo: null })
                    {
                        throw Unsupported(
                            $"The navigation '{level.Key}' of '{descriptor.EntityName}' is a field. Related records "
                            + "are only loaded into a property.");
                    }

                    continue;
                }

                var loaded = new List<JsonColdStoreMaterializedEntity>();
                await LoadIncludePathAsync(
                        entityStore,
                        modelDescriptor,
                        descriptor,
                        queryContext,
                        filterResolver,
                        ofType,
                        [[level.Key]],
                        depth: 0,
                        loaded,
                        resolveTrackedEntities: false,
                        dropped,
                        cancellationToken)
                    .ConfigureAwait(false);

                var deeper = level.Where(path => path.Length > 1).Select(path => path[1..]).ToArray();
                if (deeper.Length == 0)
                    continue;

                var deeperDropped = new HashSet<object>(ReferenceEqualityComparer.Instance);
                await LoadRelatedAsync(
                        entityStore,
                        modelDescriptor,
                        queryContext,
                        filterResolver,
                        loaded.Select(item => item.Entity).Distinct(ReferenceEqualityComparer.Instance).ToArray(),
                        deeper,
                        deeperDropped,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (deeperDropped.Count == 0)
                    continue;

                if (reference is null)
                {
                    RemoveDroppedFromCollections(
                        queryContext,
                        resolveTrackedEntities: false,
                        ofType,
                        property,
                        deeperDropped);
                    continue;
                }

                var required = filterResolver.IsRequiredReference(descriptor.ClrType, level.Key);
                foreach (var source in ofType)
                {
                    if (property.GetValue(source) is not { } value || !deeperDropped.Contains(value))
                        continue;

                    if (required)
                        dropped.Add(source);
                    else
                        reference.SetValue(source, null);
                }
            }
        }
    }

    // The same records as `chosen`, in its order, read once more: without the navigations.
    private static async Task<List<TEntity>> ReadAgainAsync<TEntity>(
        QueryContext queryContext,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        List<TEntity> chosen,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        if (chosen.Count == 0)
            return chosen;

        BeforeSecondRead.Value?.Invoke();
        var candidates = await ReadCandidatesAsync<TEntity>(
                queryContext,
                entityStore,
                entityDescriptor,
                plan,
                cancellationToken)
            .ConfigureAwait(false);
        await LoadOwnedForQueryAsync(entityStore, modelDescriptor, entityDescriptor, plan, candidates, cancellationToken)
            .ConfigureAwait(false);

        // Matched by the key values, as EF Core compares keys.
        object?[] KeyOf(TEntity entity) =>
            entityDescriptor.Key.Properties.Select(property => property.GetValue(entity)).ToArray();
        var byKey = candidates.ToLookup(KeyOf, new JsonColdStoreKeyValuesComparer(entityDescriptor.Key));
        return chosen
            .Select(wanted => byKey[KeyOf(wanted)].First(candidate => candidate.GetType() == wanted.GetType()))
            .ToList();
    }

    private static object? CreateSequenceResult<TEntity, TResult>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        var elementType = TryGetSequenceElementType(typeof(TResult))
            ?? throw Unsupported("The LINQ sequence result shape is not supported.");

        try
        {
            return CreateSequenceListMethod
                .MakeGenericMethod(typeof(TEntity), elementType)
                .Invoke(null, [results, queryContext, plan]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static List<TElement> CreateSequenceList<TEntity, TElement>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        if (plan.Projection is null)
        {
            if (!typeof(TElement).IsAssignableFrom(typeof(TEntity)))
                throw Unsupported("The LINQ sequence result element type does not match the entity type.");

            return results.Cast<TElement>().ToList();
        }

        var projector = CreateProjection<TEntity, TElement>(queryContext, plan.Projection, plan);
        var projected = results.Select(projector).ToList();
        foreach (var step in plan.ProjectedSteps)
        {
            if (step is JsonColdStoreQueryStep.Distinct)
                projected = projected.Distinct().ToList();
            else
                ApplyPageStep(projected, queryContext, step);
        }

        return projected;
    }

    // What Count and Any see: the records, or after a Distinct over a projection the projected values.
    private static int CountResults<TEntity>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        if (plan.ProjectedSteps.Count == 0)
            return results.Count;

        try
        {
            return ((ICollection)CreateSequenceListMethod
                .MakeGenericMethod(typeof(TEntity), plan.Projection!.ReturnType)
                .Invoke(null, [results, queryContext, plan])!).Count;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static object? ApplyTerminal<TEntity, TTerminal>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        if (plan.Terminal is JsonColdStoreQueryTerminal.Count
            or JsonColdStoreQueryTerminal.LongCount
            or JsonColdStoreQueryTerminal.Any)
        {
            var count = CountResults(results, queryContext, plan);
            return plan.Terminal switch
            {
                JsonColdStoreQueryTerminal.Count => count,
                JsonColdStoreQueryTerminal.LongCount => (long)count,
                JsonColdStoreQueryTerminal.Any => count > 0,
                _ => throw Unsupported("The LINQ query terminal is not supported."),
            };
        }

        if (plan.Projection is not null)
        {
            var projected = CreateSequenceList<TEntity, TTerminal>(results, queryContext, plan);
            return ApplyTerminal(projected, plan.Terminal);
        }

        var entities = results.Cast<TTerminal>().ToList();
        return ApplyTerminal(entities, plan.Terminal);
    }

    private static object? ApplyTerminal<TElement>(
        List<TElement> results,
        JsonColdStoreQueryTerminal terminal)
    {
        return terminal switch
        {
            JsonColdStoreQueryTerminal.Sequence => results,
            JsonColdStoreQueryTerminal.First => results.First(),
            JsonColdStoreQueryTerminal.FirstOrDefault => results.FirstOrDefault(),
            JsonColdStoreQueryTerminal.Single => results.Single(),
            JsonColdStoreQueryTerminal.SingleOrDefault => results.SingleOrDefault(),
            _ => throw Unsupported("The LINQ query terminal is not supported."),
        };
    }

    private static bool ShouldTrackEntityResults(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan)
    {
        if (plan.Projection is not null)
            return false;

        if (plan.Terminal is JsonColdStoreQueryTerminal.Count
            or JsonColdStoreQueryTerminal.LongCount
            or JsonColdStoreQueryTerminal.Any)
        {
            return false;
        }

        var trackingBehavior = plan.TrackingBehavior
            ?? queryContext.Context.ChangeTracker.QueryTrackingBehavior;
        return trackingBehavior == QueryTrackingBehavior.TrackAll;
    }

    private static bool ShouldLoadIncludes(
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan)
    {
        if (plan.Includes.Count == 0 || entityDescriptor.IsSharedType || plan.Projection is not null)
            return false;

        return plan.Terminal is not (JsonColdStoreQueryTerminal.Count
            or JsonColdStoreQueryTerminal.LongCount
            or JsonColdStoreQueryTerminal.Any);
    }

    private static async Task<List<JsonColdStoreMaterializedEntity>> LoadIncludesAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor entityDescriptor,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        IReadOnlyList<TEntity> results,
        bool resolveTrackedEntities,
        CancellationToken cancellationToken,
        HashSet<object>? droppedRoots = null)
        where TEntity : class
    {
        if (plan.SplittingBehavior is QuerySplittingBehavior.SingleQuery)
        {
            throw Unsupported(
                "AsSingleQuery is not supported for Include materialization; JSONColdStore uses split navigation reads.");
        }

        if (plan.SplittingBehavior is not null
            and not QuerySplittingBehavior.SplitQuery)
        {
            throw Unsupported("The requested query splitting behavior is not supported.");
        }

        var includedEntities = new List<JsonColdStoreMaterializedEntity>();
        if (results.Count == 0)
            return includedEntities;

        var filterResolver = new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters, plan.Gate);
        _ = filterResolver.EnableDrops(typeof(TEntity), plan.Includes);
        droppedRoots ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        // Paths that start the same way are loaded together: loading a step twice would leave the second
        // copy of its records, without what the first path had put into them.
        foreach (var branch in plan.Includes.GroupBy(include => include.NavigationPath[0], StringComparer.Ordinal))
        {
            await LoadIncludePathAsync(
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    queryContext,
                    filterResolver,
                    results.Cast<object>().ToArray(),
                    branch.Select(include => include.NavigationPath).ToArray(),
                    depth: 0,
                    includedEntities,
                    resolveTrackedEntities,
                    droppedRoots,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return includedEntities;
    }

    // Loads one navigation level, then the levels below it. Source entities that an inner join would
    // remove are added to dropped: a required reference whose principal is rejected or missing, or
    // one whose own required chain below was dropped. An entity dropped below an optional reference
    // clears that reference, and one dropped below a collection leaves the collection.
    private static async Task LoadIncludePathAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor sourceDescriptor,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        IReadOnlyList<object> sourceEntities,
        IReadOnlyList<IReadOnlyList<string>> navigationPaths,
        int depth,
        List<JsonColdStoreMaterializedEntity> includedEntities,
        bool resolveTrackedEntities,
        HashSet<object> dropped,
        CancellationToken cancellationToken)
    {
        if (sourceEntities.Count == 0)
            return;

        // Every path given has the same name at this depth.
        var navigationName = navigationPaths[0][depth];

        // An owned navigation is always loaded with its owner; including it changes nothing.
        if (modelDescriptor.TypesToRead(sourceDescriptor)
            .Any(descriptor => descriptor.FindOwnedNavigation(navigationName) is not null))
            return;

        static Type? TargetOf(JsonColdStoreEntityDescriptor descriptor, string name) =>
            descriptor.FindReferenceNavigation(name)?.TargetClrType
            ?? descriptor.FindCollectionNavigation(name)?.TargetClrType
            ?? descriptor.FindSkipCollectionNavigation(name)?.TargetClrType;

        var targetClrType = TargetOf(sourceDescriptor, navigationName);

        // A navigation of a derived type: the records of each type that has it are loaded as that type.
        if (targetClrType is null
            && modelDescriptor.TypesToRead(sourceDescriptor).Any(type => TargetOf(type, navigationName) is not null))
        {
            foreach (var group in sourceEntities.GroupBy(entity => entity.GetType()).ToArray())
            {
                var own = modelDescriptor.FindEntity(group.Key);
                if (TargetOf(own, navigationName) is null)
                    continue;

                await LoadIncludePathAsync(entityStore, modelDescriptor, own, queryContext, filterResolver,
                        group.ToArray(), navigationPaths, depth, includedEntities, resolveTrackedEntities, dropped,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        var referenceNavigation = sourceDescriptor.FindReferenceNavigation(navigationName);
        if (referenceNavigation is not null)
        {
            var targetDescriptor = modelDescriptor.FindEntity(referenceNavigation.TargetClrType);
            var required = filterResolver.IsRequiredReference(sourceDescriptor.ClrType, navigationName);
            var related = await LoadReferenceIncludeAsync(
                    entityStore,
                    modelDescriptor,
                    targetDescriptor,
                    referenceNavigation,
                    queryContext,
                    filterResolver,
                    required,
                    dropped,
                    sourceEntities,
                    resolveTrackedEntities,
                    cancellationToken)
                .ConfigureAwait(false);
            var deeperDropped = await LoadDeeperAsync(
                    entityStore,
                    modelDescriptor,
                    targetDescriptor,
                    queryContext,
                    filterResolver,
                    related,
                    navigationPaths,
                    depth,
                    includedEntities,
                    resolveTrackedEntities,
                    cancellationToken)
                .ConfigureAwait(false);
            if (deeperDropped.Count > 0)
            {
                foreach (var source in sourceEntities)
                {
                    var value = referenceNavigation.PropertyInfo.GetValue(source);
                    if (value is null || !deeperDropped.Contains(value))
                        continue;

                    if (required)
                        dropped.Add(source);
                    else if (!KeepsNavigations(queryContext, source, resolveTrackedEntities))
                        referenceNavigation.SetValue(source, null);
                }
            }

            AddMaterializedEntities(
                includedEntities,
                targetDescriptor,
                related.Where(entity => !deeperDropped.Contains(entity)));
            return;
        }

        var collectionNavigation = sourceDescriptor.FindCollectionNavigation(navigationName);
        if (collectionNavigation is not null)
        {
            var targetDescriptor = modelDescriptor.FindEntity(collectionNavigation.TargetClrType);
            var related = await LoadCollectionIncludeAsync(
                    entityStore,
                    modelDescriptor,
                    sourceDescriptor,
                    targetDescriptor,
                    collectionNavigation,
                    queryContext,
                    filterResolver,
                    sourceEntities,
                    resolveTrackedEntities,
                    cancellationToken)
                .ConfigureAwait(false);
            var deeperDropped = await LoadDeeperAsync(
                    entityStore,
                    modelDescriptor,
                    targetDescriptor,
                    queryContext,
                    filterResolver,
                    related,
                    navigationPaths,
                    depth,
                    includedEntities,
                    resolveTrackedEntities,
                    cancellationToken)
                .ConfigureAwait(false);
            RemoveDroppedFromCollections(
                queryContext,
                resolveTrackedEntities,
                sourceEntities,
                collectionNavigation.PropertyInfo,
                deeperDropped,
                collectionNavigation.IsReference);
            AddMaterializedEntities(
                includedEntities,
                targetDescriptor,
                related.Where(entity => !deeperDropped.Contains(entity)));
            return;
        }

        var skipCollectionNavigation = sourceDescriptor.FindSkipCollectionNavigation(navigationName);
        if (skipCollectionNavigation is not null)
        {
            var targetDescriptor = modelDescriptor.FindEntity(skipCollectionNavigation.TargetClrType);
            var joinRecords = new List<(object Record, object Target)>();
            var related = await LoadSkipCollectionIncludeAsync(
                    entityStore,
                    modelDescriptor,
                    sourceDescriptor,
                    targetDescriptor,
                    skipCollectionNavigation,
                    queryContext,
                    filterResolver,
                    sourceEntities,
                    resolveTrackedEntities,
                    joinRecords,
                    cancellationToken)
                .ConfigureAwait(false);
            var deeperDropped = await LoadDeeperAsync(
                    entityStore,
                    modelDescriptor,
                    targetDescriptor,
                    queryContext,
                    filterResolver,
                    related,
                    navigationPaths,
                    depth,
                    includedEntities,
                    resolveTrackedEntities,
                    cancellationToken)
                .ConfigureAwait(false);
            RemoveDroppedFromCollections(
                queryContext,
                resolveTrackedEntities,
                sourceEntities,
                skipCollectionNavigation.PropertyInfo,
                deeperDropped);
            var joinDescriptor = modelDescriptor.FindEntity(skipCollectionNavigation.JoinEntityName);
            includedEntities.AddRange(joinRecords
                .Where(join => !deeperDropped.Contains(join.Target))
                .Select(join => new JsonColdStoreMaterializedEntity(joinDescriptor, join.Record, IsJoinRecord: true)));
            AddMaterializedEntities(
                includedEntities,
                targetDescriptor,
                related.Where(entity => !deeperDropped.Contains(entity)));
            return;
        }

        throw Unsupported(
            $"Include navigation '{navigationName}' is not a supported reference, collection, or skip-collection navigation.");
    }

    private static async Task<HashSet<object>> LoadDeeperAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor targetDescriptor,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        IReadOnlyList<object> related,
        IReadOnlyList<IReadOnlyList<string>> navigationPaths,
        int depth,
        List<JsonColdStoreMaterializedEntity> includedEntities,
        bool resolveTrackedEntities,
        CancellationToken cancellationToken)
    {
        // Owned objects are navigations too: a record tracked before keeps its own.
        var owners = related
            .Where(entity => !KeepsNavigations(queryContext, entity, resolveTrackedEntities))
            .ToList();
        await JsonColdStoreOwnedLoader.LoadAsync(
                entityStore,
                modelDescriptor,
                targetDescriptor,
                owners,
                filterResolver.Gate,
                cancellationToken)
            .ConfigureAwait(false);
        var deeperDropped = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var branch in navigationPaths
                     .Where(path => path.Count > depth + 1)
                     .GroupBy(path => path[depth + 1], StringComparer.Ordinal))
        {
            await LoadIncludePathAsync(
                    entityStore,
                    modelDescriptor,
                    targetDescriptor,
                    queryContext,
                    filterResolver,
                    related,
                    branch.ToArray(),
                    depth + 1,
                    includedEntities,
                    resolveTrackedEntities,
                    deeperDropped,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        return deeperDropped;
    }

    // Loading never writes into a navigation of a record that was tracked before the query: what the app
    // changed there is not saved yet. EF's own fixup connects the records that are tracked afterwards.
    private static bool KeepsNavigations(QueryContext queryContext, object entity, bool resolveTrackedEntities) =>
        resolveTrackedEntities && queryContext.Context.Entry(entity).State != EntityState.Detached;

    private static void RemoveDroppedFromCollections(
        QueryContext queryContext,
        bool resolveTrackedEntities,
        IReadOnlyList<object> sourceEntities,
        PropertyInfo collectionProperty,
        HashSet<object> deeperDropped,
        bool isReference = false)
    {
        if (deeperDropped.Count == 0)
            return;

        foreach (var source in sourceEntities)
        {
            if (KeepsNavigations(queryContext, source, resolveTrackedEntities))
                continue;

            var collection = collectionProperty.GetValue(source);
            if (isReference)
            {
                if (collection is not null && deeperDropped.Contains(collection))
                    collectionProperty.SetValue(source, null);
            }
            else if (collection is IList list)
            {
                for (var index = list.Count - 1; index >= 0; index--)
                {
                    if (list[index] is { } item && deeperDropped.Contains(item))
                        list.RemoveAt(index);
                }
            }
            else if (collection is IEnumerable items)
            {
                var gone = items.Cast<object>().Where(deeperDropped.Contains).ToList();
                if (gone.Count == 0)
                    continue;

                // EF Core only maps a collection navigation that is an ICollection<T>.
                var remove = collection.GetType()
                    .GetInterfaces()
                    .First(face => face.IsGenericType && face.GetGenericTypeDefinition() == typeof(ICollection<>))
                    .GetMethod(nameof(ICollection<object>.Remove));
                foreach (var item in gone)
                    remove?.Invoke(collection, [item]);
            }
        }
    }

    private static async Task<IReadOnlyList<object>> LoadReferenceIncludeAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor targetDescriptor,
        JsonColdStoreReferenceNavigationDescriptor navigation,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        bool required,
        HashSet<object> dropped,
        IReadOnlyList<object> sourceEntities,
        bool resolveTrackedEntities,
        CancellationToken cancellationToken)
    {
        if (!navigation.PrincipalKeyPropertyNames.SequenceEqual(
                targetDescriptor.Key.PropertyNames,
                StringComparer.Ordinal))
        {
            throw Unsupported(
                $"Include navigation '{navigation.Name}' must target the related entity primary key.");
        }

        var relatedEntities = new List<object>();
        var relatedByRecordId = new Dictionary<string, object>(StringComparer.Ordinal);
        // The targets are read first, so that the filter is prepared for those that were read.
        var stored = new Dictionary<string, object?>(StringComparer.Ordinal);
        var wanted = new List<(object Entity, bool Keeps, string? RecordId)>();
        foreach (var entity in sourceEntities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A tracked record names its principal by the foreign key it has in the context now.
            var keeps = KeepsNavigations(queryContext, entity, resolveTrackedEntities);
            var targetKeyValue = keeps
                ? navigation.CreateTargetKeyValueFrom(
                    property => queryContext.Context.Entry(entity).Property(property.Name).CurrentValue)
                : navigation.CreateTargetKeyValue(entity);
            if (targetKeyValue is null)
            {
                wanted.Add((entity, keeps, null));
                continue;
            }

            var recordId = targetDescriptor.Key.CreateLookupKey(targetKeyValue);
            wanted.Add((entity, keeps, recordId));
            if (!stored.ContainsKey(recordId))
            {
                stored[recordId] = await entityStore.ReadEntityAsync(
                        targetDescriptor,
                        targetKeyValue,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var targetFilter = await filterResolver.PrepareAsync(
                entityStore,
                modelDescriptor,
                navigation.TargetClrType,
                stored.Values.OfType<object>().ToArray(),
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var (entity, keeps, targetRecordId) in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (targetRecordId is null)
            {
                if (!keeps)
                    navigation.SetValue(entity, null);
                continue;
            }

            if (!relatedByRecordId.TryGetValue(targetRecordId, out var related))
            {
                related = stored[targetRecordId];
                if (related is not null && targetFilter is not null && !targetFilter(related))
                    related = null;
                if (related is not null && resolveTrackedEntities)
                    related = FindTrackedEntity(queryContext, targetDescriptor, related) ?? related;
                if (related is not null)
                    relatedByRecordId[targetRecordId] = related;
            }

            if (!keeps)
                navigation.SetValue(entity, related);
            if (related is not null)
                relatedEntities.Add(related);
            else if (required)
                dropped.Add(entity);
        }

        return relatedEntities;
    }

    private static async Task<IReadOnlyList<object>> LoadCollectionIncludeAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor sourceDescriptor,
        JsonColdStoreEntityDescriptor targetDescriptor,
        JsonColdStoreCollectionNavigationDescriptor navigation,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        IReadOnlyList<object> sourceEntities,
        bool resolveTrackedEntities,
        CancellationToken cancellationToken)
    {
        if (!navigation.PrincipalKeyPropertyNames.SequenceEqual(
                sourceDescriptor.Key.PropertyNames,
                StringComparer.Ordinal))
        {
            throw Unsupported(
                $"Include navigation '{navigation.Name}' must originate from the source entity primary key.");
        }

        var sourceKeys = new List<object?[]>();
        foreach (var sourceEntity in sourceEntities)
        {
            if (navigation.CreatePrincipalKeyValue(sourceDescriptor, sourceEntity) is { } keyValue)
                sourceKeys.Add(sourceDescriptor.Key.ToKeyValues(keyValue).ToArray());
        }

        var children = await entityStore.ReadByForeignKeyAsync(
                targetDescriptor,
                navigation.ForeignKeyPropertyNames,
                sourceDescriptor.Key.Properties,
                sourceKeys,
                filterResolver.Gate,
                cancellationToken)
            .ConfigureAwait(false);
        var targetFilter = await filterResolver.PrepareAsync(
                entityStore,
                modelDescriptor,
                navigation.TargetClrType,
                children,
                cancellationToken)
            .ConfigureAwait(false);
        var relatedBySourceKey = new Dictionary<IReadOnlyList<object?>, List<object>>(
            JsonColdStoreKeyNames.Grouping(sourceDescriptor.Key));
        var namedKeys = new Dictionary<object, IReadOnlyList<object?>>(ReferenceEqualityComparer.Instance);
        // Tracked children that the context has given another principal than the stored one.
        var moved = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var targetEntity in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (targetFilter is not null && !targetFilter(targetEntity))
                continue;

            var sourceKeyValue = navigation.CreateSourceKeyValue(targetDescriptor, targetEntity);
            if (sourceKeyValue is null)
                continue;

            var related = targetEntity;
            // A record name is shared by different keys: remember which key the child names.
            var childKeyValues = sourceDescriptor.Key.ToKeyValues(sourceKeyValue);
            if (resolveTrackedEntities
                && FindTrackedEntity(queryContext, targetDescriptor, targetEntity) is { } tracked)
            {
                related = tracked;
                var currentKeyValue = navigation.CreateSourceKeyValueFrom(
                    propertyName => queryContext.Context.Entry(tracked).Property(propertyName).CurrentValue);
                if (currentKeyValue is null
                    || !sourceDescriptor.Key.KeysEqual(
                        sourceDescriptor.Key.ToKeyValues(currentKeyValue),
                        childKeyValues))
                {
                    moved.Add(tracked);
                }
            }

            if (sourceDescriptor.Key.NeedsCheck(childKeyValues))
                namedKeys[related] = childKeyValues;

            if (!relatedBySourceKey.TryGetValue(childKeyValues, out var sourceRelatedEntities))
            {
                sourceRelatedEntities = [];
                relatedBySourceKey.Add(childKeyValues, sourceRelatedEntities);
            }

            sourceRelatedEntities.Add(related);
        }

        var allRelatedEntities = new List<object>();
        foreach (var sourceEntity in sourceEntities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var keeps = KeepsNavigations(queryContext, sourceEntity, resolveTrackedEntities);
            var sourceKeyValue = navigation.CreatePrincipalKeyValue(sourceDescriptor, sourceEntity);
            if (sourceKeyValue is null)
            {
                if (!keeps)
                    navigation.SetCollection(sourceEntity, []);
                continue;
            }

            if (!relatedBySourceKey.TryGetValue(sourceDescriptor.Key.ToKeyValues(sourceKeyValue), out var sourceRelatedEntities))
                sourceRelatedEntities = [];
            else if (namedKeys.Count > 0)
            {
                var principalKeyValues = sourceDescriptor.Key.ToKeyValues(sourceKeyValue);
                sourceRelatedEntities = sourceRelatedEntities
                    .Where(child => !namedKeys.TryGetValue(child, out var named)
                        || sourceDescriptor.Key.KeysEqual(named, principalKeyValues))
                    .ToList();
            }

            // Tracking a new principal writes its key into the tracked children of its collection.
            if (!keeps)
            {
                navigation.SetCollection(
                    sourceEntity,
                    sourceRelatedEntities.Where(child => !moved.Contains(child)).ToList());
            }

            allRelatedEntities.AddRange(sourceRelatedEntities);
        }

        return allRelatedEntities;
    }

    private static async Task<IReadOnlyList<object>> LoadSkipCollectionIncludeAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityDescriptor sourceDescriptor,
        JsonColdStoreEntityDescriptor targetDescriptor,
        JsonColdStoreSkipCollectionNavigationDescriptor navigation,
        QueryContext queryContext,
        JsonColdStoreIncludeFilterResolver filterResolver,
        IReadOnlyList<object> sourceEntities,
        bool resolveTrackedEntities,
        List<(object Record, object Target)> joinRecords,
        CancellationToken cancellationToken)
    {
        var joinDescriptor = modelDescriptor.FindEntity(navigation.JoinEntityName);
        if (!navigation.SourcePrincipalKeyPropertyNames.SequenceEqual(
                sourceDescriptor.Key.PropertyNames,
                StringComparer.Ordinal))
        {
            throw Unsupported(
                $"Include navigation '{navigation.Name}' must originate from the source entity primary key.");
        }

        if (!navigation.TargetPrincipalKeyPropertyNames.SequenceEqual(
                targetDescriptor.Key.PropertyNames,
                StringComparer.Ordinal))
        {
            throw Unsupported(
                $"Include navigation '{navigation.Name}' must target the related entity primary key.");
        }

        var joinRecordsOfSources = await entityStore.ReadByForeignKeyAsync(
                joinDescriptor,
                navigation.JoinSourceForeignKeyPropertyNames,
                sourceDescriptor.Key.Properties,
                sourceEntities
                    .Select(source => navigation.CreateSourceKeyValues(sourceDescriptor, source).ToArray())
                    .Where(key => key.All(value => value is not null))
                    .ToArray(),
                filterResolver.Gate,
                cancellationToken)
            .ConfigureAwait(false);
        var joinFilter = joinDescriptor.IsSharedType
            ? filterResolver.FindJoin(joinDescriptor)
            : await filterResolver.PrepareAsync(
                    entityStore,
                    modelDescriptor,
                    joinDescriptor.ClrType,
                    joinRecordsOfSources,
                    cancellationToken)
                .ConfigureAwait(false);
        var joinEntities = joinRecordsOfSources
            .Where(joinEntity => joinFilter is null || joinFilter(joinEntity))
            .ToList();

        var allRelatedEntities = new List<object>();
        // Keys are matched as the lookups find them, an own comparer's other spellings included.
        var sameSourceKey = JsonColdStoreKeyNames.Grouping(sourceDescriptor.Key);
        var sameTargetKey = JsonColdStoreKeyNames.Grouping(targetDescriptor.Key);
        var targetEntitiesByKey = new Dictionary<IReadOnlyList<object?>, object>(sameTargetKey);
        // The join records of each source key, read through once.
        var joinsBySource = new Dictionary<IReadOnlyList<object?>, List<object>>(sameSourceKey);
        foreach (var joinEntity in joinEntities)
        {
            if (navigation.CreateJoinSourceKeyValues(joinDescriptor, joinEntity) is not { } joinSourceKey)
                continue;
            if (!joinsBySource.TryGetValue(joinSourceKey, out var joins))
                joinsBySource[joinSourceKey] = joins = [];
            joins.Add(joinEntity);
        }

        // The targets are read first, so that the filter is prepared for those that were read.
        var stored = new Dictionary<IReadOnlyList<object?>, object?>(sameTargetKey);
        foreach (var sourceEntity in sourceEntities)
        {
            var sourceKeyValues = navigation.CreateSourceKeyValues(sourceDescriptor, sourceEntity);
            foreach (var joinEntity in joinsBySource.GetValueOrDefault(sourceKeyValues) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (navigation.CreateTargetKeyValue(joinDescriptor, joinEntity) is not { } keyValue)
                    continue;

                var key = targetDescriptor.Key.ToKeyValues(keyValue);
                if (!stored.ContainsKey(key))
                {
                    stored[key] = await entityStore.ReadEntityAsync(targetDescriptor, keyValue, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        var targetFilter = await filterResolver.PrepareAsync(
                entityStore,
                modelDescriptor,
                navigation.TargetClrType,
                stored.Values.OfType<object>().ToArray(),
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var sourceEntity in sourceEntities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceKeyValues = navigation.CreateSourceKeyValues(sourceDescriptor, sourceEntity);
            var keeps = KeepsNavigations(queryContext, sourceEntity, resolveTrackedEntities);
            var sourceRelatedEntities = new List<object>();
            var seenTargetKeys = new HashSet<IReadOnlyList<object?>>(sameTargetKey);

            foreach (var joinEntity in joinsBySource.GetValueOrDefault(sourceKeyValues) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetKeyValue = navigation.CreateTargetKeyValue(joinDescriptor, joinEntity);
                if (targetKeyValue is null)
                    continue;

                var targetKey = targetDescriptor.Key.ToKeyValues(targetKeyValue);
                if (!seenTargetKeys.Add(targetKey))
                    continue;

                if (!targetEntitiesByKey.TryGetValue(targetKey, out var related))
                {
                    related = stored.GetValueOrDefault(targetKey);
                    if (related is null)
                        continue;
                    if (targetFilter is not null && !targetFilter(related))
                    {
                        // Remember the rejection so later join rows skip the re-read.
                        targetEntitiesByKey[targetKey] = RejectedByFilter;
                        continue;
                    }

                    if (resolveTrackedEntities)
                        related = FindTrackedEntity(queryContext, targetDescriptor, related) ?? related;
                    targetEntitiesByKey[targetKey] = related;
                }

                if (ReferenceEquals(related, RejectedByFilter))
                    continue;

                sourceRelatedEntities.Add(related);
                allRelatedEntities.Add(related);
                // EF connects a tracked record's skip navigation only through a tracked join record.
                if (keeps)
                    joinRecords.Add((joinEntity, related));
            }

            if (!keeps)
                navigation.SetCollection(sourceEntity, sourceRelatedEntities);
        }

        return allRelatedEntities;
    }

    private static void AddMaterializedEntities(
        List<JsonColdStoreMaterializedEntity> materializedEntities,
        JsonColdStoreEntityDescriptor descriptor,
        IEnumerable<object> entities)
    {
        foreach (var entity in entities)
            materializedEntities.Add(new JsonColdStoreMaterializedEntity(descriptor, entity));
    }

    private static List<TEntity> TrackEntityResults<TEntity>(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        List<TEntity> results)
        where TEntity : class
    {
        if (results.Count == 0)
            return results;

        var tracked = new List<TEntity>(results.Count);
        foreach (var entity in results)
        {
            // A shared type is tracked through its set: the instance does not say which type it is.
            var sharedEntry = entityDescriptor.IsSharedType
                ? queryContext.Context.Set<TEntity>(entityDescriptor.EntityType!.Name).Entry(entity)
                : null;
            tracked.Add((TEntity)TrackEntityResult(queryContext, entityDescriptor, entity, sharedEntry));
        }

        return tracked;
    }

    private static List<TEntity> ResolveTrackedEntityReferences<TEntity>(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        List<TEntity> results)
        where TEntity : class
    {
        if (results.Count == 0)
            return results;

        for (var index = 0; index < results.Count; index++)
        {
            if (FindTrackedEntity(queryContext, entityDescriptor, results[index]) is TEntity tracked)
                results[index] = tracked;
        }

        return results;
    }

    private static object TrackEntityResult(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        object entity,
        EntityEntry? sharedEntry = null)
    {
        var existing = FindTrackedEntity(queryContext, entityDescriptor, entity);
        if (existing is not null)
            return existing;

        var entry = sharedEntry ?? queryContext.Context.Entry(entity);
        entry.State = EntityState.Unchanged;
        JsonColdStoreShadowPropertyStore.ApplyTo(queryContext.Context, entity, entityDescriptor);
        entry.State = EntityState.Unchanged;
        JsonColdStoreOwnedLoader.Track(queryContext.Context, entity, entityDescriptor);
        return entity;
    }

    // Fixup of a tracked join record adds its two ends to each other's skip navigations. A join record the
    // context tracks already stays as it is, also one that it is about to delete.
    private static void TrackJoinRecords(
        QueryContext queryContext,
        IEnumerable<JsonColdStoreMaterializedEntity> joinRecords)
    {
        var context = queryContext.Context;
        List<EntityEntry>? trackedEntries = null;
        foreach (var (descriptor, record, _) in joinRecords)
        {
            EntityEntry entry = record is Dictionary<string, object> values && descriptor.IsSharedType
                ? context.Set<Dictionary<string, object>>(descriptor.EntityName).Entry(values)
                : context.Entry(record);
            foreach (var property in descriptor.Properties.Where(property => property.IsShadowProperty))
            {
                if (JsonColdStoreShadowPropertyStore.TryGet(record, property.Name, out var value))
                    entry.Property(property.Name).CurrentValue = value;
            }

            var key = entry.Metadata.FindPrimaryKey();
            if (key is null)
                continue;

            trackedEntries ??= context.ChangeTracker.Entries().ToList();
            if (trackedEntries.Any(tracked => tracked.Metadata == entry.Metadata
                    && key.Properties.All(property => property.GetKeyValueComparer().Equals(
                        tracked.Property(property.Name).CurrentValue,
                        entry.Property(property.Name).CurrentValue))))
            {
                continue;
            }

            entry.State = EntityState.Unchanged;
            trackedEntries.Add(entry);
        }
    }

    private static object? FindTrackedEntity(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        object entity)
    {
        foreach (var entry in queryContext.Context.ChangeTracker.Entries())
        {
            if (!entityDescriptor.ClrType.IsInstanceOfType(entry.Entity))
                continue;
            if (entityDescriptor.IsSharedType && entry.Metadata.Name != entityDescriptor.EntityType?.Name)
                continue;
            if (EntityKeysEqual(entityDescriptor, entry.Entity, entity))
                return entry.Entity;
        }

        return null;
    }

    private static bool EntityKeysEqual(
        JsonColdStoreEntityDescriptor entityDescriptor,
        object left,
        object right)
    {
        // As the keys are told apart everywhere else: by the key's comparer, and byte[] by its content.
        return entityDescriptor.Key.KeysEqual(
            entityDescriptor.Key.GetKeyValues(left),
            entityDescriptor.Key.GetKeyValues(right));
    }

    private static Type? TryGetSequenceElementType(Type resultType)
    {
        if (resultType.IsGenericType)
        {
            var genericDefinition = resultType.GetGenericTypeDefinition();
            if (genericDefinition == typeof(IEnumerable<>)
                || genericDefinition == typeof(List<>)
                || genericDefinition == typeof(IReadOnlyList<>))
            {
                return resultType.GetGenericArguments()[0];
            }
        }

        return resultType.GetInterfaces()
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(type => type.GetGenericArguments()[0])
            .FirstOrDefault();
    }

    private static void ApplyOrdering<TEntity>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class =>
        ApplyOrdering(results, queryContext, plan.Orderings);

    private static void ApplyOrdering<TEntity>(
        List<TEntity> results,
        QueryContext queryContext,
        IReadOnlyList<JsonColdStoreQueryOrdering> orderings)
        where TEntity : class
    {
        IOrderedEnumerable<TEntity>? ordered = null;
        foreach (var ordering in orderings)
        {
            var selector = CreateKeySelector<TEntity>(queryContext, ordering.KeySelector);
            ordered = ordered is null
                ? ordering.Descending
                    ? results.OrderByDescending(selector)
                    : results.OrderBy(selector)
                : ordering.Descending
                    ? ordered.ThenByDescending(selector)
                    : ordered.ThenBy(selector);
        }

        if (ordered is null)
            return;

        var orderedResults = ordered.ToList();
        results.Clear();
        results.AddRange(orderedResults);
    }

    private static void ApplyPaging<TEntity>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
    {
        if (plan.Skip is null && plan.Take is null)
            return;

        IEnumerable<TEntity> paged = results;
        if (plan.Skip is not null)
            paged = paged.Skip(EvaluateNonNegativeInt(queryContext, plan.Skip, "Skip"));
        if (plan.Take is not null)
            paged = paged.Take(EvaluateNonNegativeInt(queryContext, plan.Take, "Take"));

        var pagedResults = paged.ToList();
        results.Clear();
        results.AddRange(pagedResults);
    }

    // The operators written after the first Skip or Take, in the order they were written: they see that page only.
    // The related records that one of them reads are loaded for what is left then, and a required reference to a
    // missing one drops its record there. The projection comes last and needs its own paths loaded with every step's,
    // because loading a navigation again replaces what was loaded below it.
    private static async Task ApplyLaterStepsAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        IReadOnlyCollection<string> projectionPaths,
        List<TEntity> results,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        foreach (var step in plan.LaterSteps)
        {
            if (step.RelatedPaths.Count > 0)
            {
                var dropped = await LoadRelatedForQueryAsync(
                        entityStore,
                        modelDescriptor,
                        queryContext,
                        plan,
                        typeof(TEntity),
                        step.RelatedPaths.Union(projectionPaths, StringComparer.Ordinal).ToArray(),
                        results,
                        cancellationToken)
                    .ConfigureAwait(false);
                results.RemoveAll(dropped.Contains);
            }

            switch (step)
            {
                case JsonColdStoreQueryStep.Filter filter:
                    var predicate = CreatePredicate<TEntity>(queryContext, filter.Predicate);
                    results.RemoveAll(entity => !predicate(entity));
                    break;
                case JsonColdStoreQueryStep.Order order:
                    ApplyOrdering(results, queryContext, order.Orderings);
                    break;
                default:
                    ApplyPageStep(results, queryContext, step);
                    break;
            }
        }
    }

    private static void ApplyPageStep<TElement>(
        List<TElement> results,
        QueryContext queryContext,
        JsonColdStoreQueryStep step)
    {
        switch (step)
        {
            case JsonColdStoreQueryStep.Skip skip:
                results.RemoveRange(0, Math.Min(results.Count, EvaluateNonNegativeInt(queryContext, skip.Count, "Skip")));
                break;
            case JsonColdStoreQueryStep.Take take:
                var kept = Math.Min(results.Count, EvaluateNonNegativeInt(queryContext, take.Count, "Take"));
                results.RemoveRange(kept, results.Count - kept);
                break;
            default:
                throw Unsupported($"The query step '{step.GetType().Name}' is not supported here.");
        }
    }

    private static int EvaluateNonNegativeInt(
        QueryContext queryContext,
        Expression expression,
        string operatorName)
    {
        var value = Convert.ToInt32(Evaluate(queryContext, expression), CultureInfo.InvariantCulture);
        if (value < 0)
            throw new ArgumentOutOfRangeException(operatorName, $"{operatorName} cannot be negative.");

        return value;
    }

    private static Func<TEntity, object?> CreateKeySelector<TEntity>(
        QueryContext queryContext,
        LambdaExpression keySelector)
        where TEntity : class =>
        CompileLambda<TEntity, object?>(queryContext, keySelector);

    private static Func<TEntity, TElement> CreateProjection<TEntity, TElement>(
        QueryContext queryContext,
        LambdaExpression projection,
        JsonColdStoreQueryPlan? plan = null)
        where TEntity : class
    {
        // EF Core refuses a tracking query that projects an owned object without its owner.
        var tracking = (plan?.TrackingBehavior ?? queryContext.Context.ChangeTracker.QueryTrackingBehavior)
            == QueryTrackingBehavior.TrackAll;
        var elementType = TryGetSequenceElementType(typeof(TElement)) is { } sequence && typeof(TElement) != typeof(string)
            ? sequence
            : typeof(TElement);
        if (tracking
            && queryContext.Context.Model.GetEntityTypes().Any(entityType =>
                entityType.ClrType == elementType && entityType.IsOwned()))
        {
            throw new InvalidOperationException(
                "A tracking query is attempting to project an owned entity without a corresponding owner in its result, "
                + "but owned entities cannot be tracked without their owner. Either include the owner entity in the "
                + "result or make the query non-tracking using 'AsNoTracking'.");
        }

        return CompileLambda<TEntity, TElement>(queryContext, projection);
    }

    private static Func<TEntity, TResult> CompileLambda<TEntity, TResult>(
        QueryContext queryContext,
        LambdaExpression expression)
        where TEntity : class
    {
        if (expression.Parameters.Count != 1)
            throw Unsupported("Only single-input LINQ lambdas are supported.");

        var body = new QueryParameterBindingVisitor(queryContext).Visit(expression.Body)
            ?? throw Unsupported("The LINQ expression body is not supported.");
        body = JsonColdStoreByteArrayComparison.Rewrite(body);
        body = JsonColdStoreOwnedNullPropagation.Rewrite(body, queryContext.Context.Model);
        if (typeof(TResult) == typeof(bool) && body.Type == typeof(bool?))
            body = Expression.Coalesce(body, Expression.Constant(false));

        if (body.Type != typeof(TResult))
            body = Expression.Convert(body, typeof(TResult));

        var lambda = Expression.Lambda<Func<TEntity, TResult>>(
            body,
            (ParameterExpression)expression.Parameters[0]);
        return lambda.Compile();
    }

    private static Action<TEntity> CreateUpdateAssignment<TEntity>(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreUpdateAssignment assignment)
        where TEntity : class
    {
        var property = descriptor.Properties.FirstOrDefault(property =>
                string.Equals(property.Name, assignment.PropertyName, StringComparison.Ordinal))
            ?? throw Unsupported(
                $"ExecuteUpdate property '{assignment.PropertyName}' is not mapped by JSONColdStore.");
        if (descriptor.Key.PropertyNames.Contains(property.Name, StringComparer.Ordinal))
        {
            throw Unsupported(
                $"ExecuteUpdate cannot modify primary key property '{property.Name}'.");
        }

        Func<TEntity, object?> valueFactory = assignment.ValueSelector is not null
            ? CompileLambda<TEntity, object?>(queryContext, assignment.ValueSelector)
            : _ => Evaluate(
                queryContext,
                assignment.ValueExpression
                    ?? throw Unsupported("ExecuteUpdate SetProperty requires a value expression."));

        return entity =>
        {
            var value = ConvertAssignmentValue(valueFactory(entity), property.ClrType);
            // A property that needs a value would be silently set to its default.
            if (value is null && property.ClrType.IsValueType && Nullable.GetUnderlyingType(property.ClrType) is null)
            {
                throw new InvalidOperationException(
                    $"ExecuteUpdate property '{assignment.PropertyName}' needs a value, and the value is computed "
                    + "from something that is missing.");
            }

            property.SetValue(entity, value);
        };
    }

    private static object? ConvertAssignmentValue(object? value, Type targetType)
    {
        if (value is null)
            return null;

        var effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (effectiveType.IsInstanceOfType(value))
            return value;

        if (effectiveType.IsEnum)
        {
            if (value is string text)
                return Enum.Parse(effectiveType, text, ignoreCase: true);

            return Enum.ToObject(effectiveType, value);
        }

        if (effectiveType == typeof(Guid))
            return value is Guid guid ? guid : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);
        if (effectiveType == typeof(DateTimeOffset))
        {
            return value is DateTimeOffset dateTimeOffset
                ? dateTimeOffset
                : DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
        }
        if (effectiveType == typeof(DateTime))
        {
            return value is DateTime dateTime
                ? dateTime
                : DateTime.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
        }

        return Convert.ChangeType(value, effectiveType, CultureInfo.InvariantCulture);
    }

    private static async Task ValidateExecuteUpdateUniqueIndexesAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        IReadOnlyList<(TEntity Entity, JsonColdStoreEntityDescriptor Descriptor, string RecordId)> updates,
        IReadOnlyDictionary<string, HashSet<string>> updatedRecordIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var pendingUniqueKeys = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var (entity, descriptor, recordId) in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
            {
                // As in SaveChanges: an index declared on a base type holds over the types below it.
                var pendingKey = string.Join(
                    '\u001F',
                    index.DeclaringEntityName,
                    index.StorageName,
                    index.CreateIndexKeyFromEntity(entity));
                var record = (descriptor.EntityName, recordId);
                if (pendingUniqueKeys.TryGetValue(pendingKey, out var existing) && existing != record)
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore unique index '{index.StorageName}' for entity "
                        + $"'{descriptor.EntityName}' contains a duplicate value inside the current ExecuteUpdate batch.");
                }

                pendingUniqueKeys[pendingKey] = record;
            }
        }

        foreach (var (entity, descriptor, _) in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await entityStore.ValidateUniqueIndexesAsync(
                    entity,
                    descriptor,
                    updatedRecordIds[descriptor.EntityName],
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<List<TEntity>> ReadCandidatesAsync<TEntity>(
        QueryContext queryContext,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        // After a model change the indexes the live model declares may not be built yet. A reader does
        // not build them; it skips them and scans, whatever the scan policy says.
        await entityStore.LoadModelStateAsync(cancellationToken).ConfigureAwait(false);

        // Equality on every part of a composite key names one record.
        var key = entityDescriptor.Key;
        if (key.PropertyNames.Count > 1 && EqualityValues(queryContext, plan, key.PropertyNames) is { } keyValues)
        {
            var parts = keyValues
                .Select((value, position) => JsonColdStoreIndexLookup.ForKey(key.Properties[position], value))
                .ToArray();
            if (parts.Any(part => part?.Kind == JsonColdStoreLookupKind.None))
                return [];

            if (parts.All(part => part?.Kind == JsonColdStoreLookupKind.Key))
            {
                var named = await entityStore.ReadEntityAsync<TEntity>(
                        parts.Select(part => part!.Value).ToArray(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return named is null ? [] : [named];
            }
        }

        var seek = plan.Filters
            .Select(filter => TryCreateSeek(queryContext, filter))
            .FirstOrDefault(candidate => candidate is not null
                && CanUseSeek(entityDescriptor, candidate)
                && (IsSinglePropertyKeySeek(entityDescriptor, candidate)
                    || !entityStore.IsAnyIndexStale(entityDescriptor, candidate.PropertyName)));

        if (seek is not null)
        {
            if (IsSinglePropertyKeySeek(entityDescriptor, seek))
            {
                var keyLookup = JsonColdStoreIndexLookup.ForKey(entityDescriptor.FindProperty(seek.PropertyName),
                    seek.Value)!;
                if (keyLookup.Kind == JsonColdStoreLookupKind.None)
                    return [];

                var entity = await entityStore.ReadEntityAsync<TEntity>(
                        keyLookup.Value!,
                        cancellationToken)
                    .ConfigureAwait(false);
                return entity is null ? [] : [entity];
            }

            var lookup = JsonColdStoreIndexLookup.ForIndex(entityDescriptor.FindProperty(seek.PropertyName),
                seek.Value);
            var maxResults = TryCreateUnorderedPureSeekLimit(queryContext, entityDescriptor, plan, seek, lookup);
            return await ReadIndexLookupAsync<TEntity>(
                    entityStore,
                    seek.PropertyName,
                    lookup,
                    cancellationToken,
                    maxResults)
                .ConfigureAwait(false);
        }

        foreach (var index in entityDescriptor.Indexes.Where(index => index.PropertyNames.Length > 1))
        {
            if (CompositeIndexValues(queryContext, entityDescriptor, plan, index) is { } values
                && !entityStore.IsAnyIndexStale(entityDescriptor, index.PropertyNames))
            {
                return (await entityStore.ReadEntitiesByCompositeIndexAsync<TEntity>(
                        index.PropertyNames,
                        values,
                        cancellationToken)
                    .ConfigureAwait(false)).ToList();
            }
        }

        var contains = plan.Filters
            .Select(filter => TryCreateContains(queryContext, filter))
            .FirstOrDefault(candidate => candidate is not null
                && CanUseContains(entityDescriptor, candidate)
                && (IsSinglePropertyKeyContains(entityDescriptor, candidate)
                    || !entityStore.IsAnyIndexStale(entityDescriptor, candidate.PropertyName)));
        if (contains is not null)
        {
            var containsResults = await ReadContainsCandidatesAsync<TEntity>(
                    entityStore,
                    entityDescriptor,
                    contains,
                    cancellationToken)
                .ConfigureAwait(false);
            return containsResults;
        }

        var range = TryCreateRangeCandidate(queryContext, entityDescriptor, plan, entityStore);
        if (range is not null)
        {
            var indexed = await entityStore.ReadEntitiesByIndexedRangeAsync<TEntity>(
                    range.PropertyName,
                    range.Constraints,
                    cancellationToken)
                .ConfigureAwait(false);
            return indexed.ToList();
        }

        // Equality on the primary key is never refused for needing a scan: the caller named the key. Where the
        // record's name can't be built from the searched value, the names say which records to read, or all
        // of them are read; the filter decides either way.
        var keyAccess = TryCreateKeyEqualityAccess(queryContext, entityDescriptor, plan);
        if (keyAccess is not null)
        {
            if (keyAccess.Matcher is not null)
            {
                return (await entityStore.ReadEntitiesByKeyNameAsync<TEntity>(keyAccess.Matcher, cancellationToken)
                    .ConfigureAwait(false)).ToList();
            }

            var all = new List<TEntity>();
            await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(
                               JsonColdStoreScanGate.NamedKey, null, cancellationToken))
                all.Add(entity);

            return all;
        }

        var boundedScanLimit = TryCreateUnorderedPureScanLimit(queryContext, plan);
        if (boundedScanLimit is not null)
        {
            var boundedResults = new List<TEntity>();
            if (boundedScanLimit.Value <= 0)
                return boundedResults;

            await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(
                               JsonColdStoreScanGate.FirstRows, null, cancellationToken))
            {
                boundedResults.Add(entity);
                if (boundedResults.Count >= boundedScanLimit.Value)
                    break;
            }

            return boundedResults;
        }

        var results = new List<TEntity>();
        await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(
                           plan.Gate,
                           ScanReason(queryContext, entityDescriptor, plan, entityStore),
                           cancellationToken))
        {
            results.Add(entity);
        }

        return results;
    }

    // The values that equality filters give to all the named properties, in their order, or null.
    private static object[]? EqualityValues(
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        IReadOnlyList<string> propertyNames)
    {
        var seeks = plan.Filters
            .Select(filter => TryCreateSeek(queryContext, filter))
            .ToArray();
        var values = new object[propertyNames.Count];
        for (var position = 0; position < values.Length; position++)
        {
            var value = seeks.FirstOrDefault(seek => seek?.Value is not null
                && string.Equals(seek.PropertyName, propertyNames[position], StringComparison.Ordinal))?.Value;
            if (value is null)
                return null;

            values[position] = value;
        }

        return values;
    }

    // What a composite index is looked up by, or null when the filters don't give each part a text to look up.
    private static object?[]? CompositeIndexValues(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreIndexDescriptor index)
    {
        if (EqualityValues(queryContext, plan, index.PropertyNames) is not { } values)
            return null;

        var lookups = values
            .Select((value, position) => JsonColdStoreIndexLookup.ForIndex(
                entityDescriptor.FindProperty(index.PropertyNames[position]),
                value))
            .ToArray();
        return lookups.All(lookup => lookup.Kind == JsonColdStoreLookupKind.Key)
            ? lookups.Select(lookup => lookup.Value).ToArray()
            : null;
    }

    // What the gate says if the filters lead to reading every record: the property whose index is missing or
    // not built yet.
    private static JsonColdStoreScanReason ScanReason(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreEntityRecordStore entityStore)
    {
        var name = entityDescriptor.EntityName;
        var composite = entityDescriptor.Indexes.FirstOrDefault(index => index.PropertyNames.Length > 1
            && CompositeIndexValues(queryContext, entityDescriptor, plan, index) is not null
            && entityStore.IsAnyIndexStale(entityDescriptor, index.PropertyNames));
        if (composite is not null)
            return JsonColdStoreScanReason.IndexNotBuilt(name, string.Join(", ", composite.PropertyNames));

        var properties = plan.Filters
            .Select(filter => TryCreateSeek(queryContext, filter)?.PropertyName
                ?? TryCreateContains(queryContext, filter)?.PropertyName
                ?? TryCreateRange(queryContext, filter)?.PropertyName)
            .OfType<string>()
            .ToArray();
        bool Indexed(string property) => entityDescriptor.Indexes.Any(index =>
            index.PropertyNames.Length == 1
            && string.Equals(index.PropertyNames[0], property, StringComparison.Ordinal));

        var stale = properties.FirstOrDefault(property => entityStore.IsAnyIndexStale(entityDescriptor, property));
        return stale is not null
            ? JsonColdStoreScanReason.IndexNotBuilt(name, stale)
            : JsonColdStoreScanReason.NoIndex(name, properties.FirstOrDefault(property => !Indexed(property)));
    }

    private static int? TryCreateUnorderedPureSeekLimit(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreQuerySeek seek,
        JsonColdStoreLookup lookup)
    {
        // A projection over related records, and an Include of a required reference, can still drop a row, so no
        // early stop.
        if (plan.Orderings.Count > 0 || plan.Skip is not null || plan.ProjectionPaths.Count > 0
            || IncludeMayDropRoots(queryContext, plan))
            return null;

        // Stopping early is only right where every record the text finds is a record the filter accepts.
        if (lookup.Kind != JsonColdStoreLookupKind.Key || !lookup.ExactText)
            return null;

        if (!HasOnlyEquivalentSeekFilter(queryContext, entityDescriptor, plan, seek, lookup))
            return null;

        var take = plan.Take is null
            ? (int?)null
            : EvaluateNonNegativeInt(queryContext, plan.Take, "Take");

        // What follows the page needs the whole page, whatever the query ends with.
        if (plan.LaterSteps.Count > 0 || plan.ProjectedSteps.Count > 0)
            return take;

        return plan.Terminal switch
        {
            JsonColdStoreQueryTerminal.Sequence when take is not null => take.Value,
            JsonColdStoreQueryTerminal.First => take is null ? 1 : Math.Min(take.Value, 1),
            JsonColdStoreQueryTerminal.FirstOrDefault => take is null ? 1 : Math.Min(take.Value, 1),
            JsonColdStoreQueryTerminal.Any => take is null ? 1 : Math.Min(take.Value, 1),
            _ => null,
        };
    }

    private static int? TryCreateUnorderedPureScanLimit(
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
    {
        if (plan.Filters.Count > 0
            || plan.Orderings.Count > 0
            || plan.Skip is not null
            || plan.ProjectionPaths.Count > 0
            || IncludeMayDropRoots(queryContext, plan))
        {
            return null;
        }

        var take = plan.Take is null
            ? (int?)null
            : EvaluateNonNegativeInt(queryContext, plan.Take, "Take");

        // What follows the page needs the whole page, whatever the query ends with.
        if (plan.LaterSteps.Count > 0 || plan.ProjectedSteps.Count > 0)
            return take;

        return plan.Terminal switch
        {
            JsonColdStoreQueryTerminal.Sequence when take is not null => take.Value,
            JsonColdStoreQueryTerminal.First => take is null ? 1 : Math.Min(take.Value, 1),
            JsonColdStoreQueryTerminal.FirstOrDefault => take is null ? 1 : Math.Min(take.Value, 1),
            JsonColdStoreQueryTerminal.Any => take is null ? 1 : Math.Min(take.Value, 1),
            _ => null,
        };
    }

    // An Include of a required reference is an inner join: a record whose related one is missing or
    // rejected by its query filter leaves the results after it was read, so reading must not stop early.
    // Only the first step of a path can remove the record itself further down.
    private static bool IncludeMayDropRoots(QueryContext queryContext, JsonColdStoreQueryPlan plan) =>
        plan.Projection is null
        && queryContext.Context.Model.FindEntityType(plan.EntityType) is { } root
        && plan.Includes.Any(include =>
            root.FindNavigation(include.NavigationPath[0]) is { IsOnDependent: true, ForeignKey.IsRequired: true });

    private static bool HasOnlyEquivalentSeekFilter(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreQuerySeek seek,
        JsonColdStoreLookup lookup)
    {
        if (plan.Filters.Count != 1)
            return false;

        var filterSeek = TryCreateSeek(queryContext, plan.Filters[0]);
        if (filterSeek is null
            || !string.Equals(filterSeek.PropertyName, seek.PropertyName, StringComparison.Ordinal))
        {
            return false;
        }

        var filterLookup = JsonColdStoreIndexLookup.ForIndex(entityDescriptor.FindProperty(seek.PropertyName),
            filterSeek.Value);
        return filterLookup.Kind == JsonColdStoreLookupKind.Key
            && filterLookup.ExactText
            && Equals(filterLookup.Value, lookup.Value);
    }

    private static JsonColdStoreQueryRangeCandidate? TryCreateRangeCandidate(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreEntityRecordStore entityStore)
    {
        var indexedRanges = plan.Filters
            .Select(filter => TryCreateRange(queryContext, filter))
            .Where(range => range is not null
                && CanUseIndexedRange(entityDescriptor, range)
                && !entityStore.IsAnyIndexStale(entityDescriptor, range.PropertyName))
            .Cast<JsonColdStoreQueryRange>()
            .GroupBy(range => range.PropertyName, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .FirstOrDefault();

        if (indexedRanges is null)
            return null;

        var constraints = indexedRanges
            .Select(range => new JsonColdStoreRangeConstraint(range.Value!, range.OperatorType))
            .ToArray();

        return new JsonColdStoreQueryRangeCandidate(indexedRanges.Key, constraints);
    }

    private static Func<TEntity, bool> CreatePredicate<TEntity>(
        QueryContext queryContext,
        LambdaExpression filter)
        where TEntity : class
    {
        // A property of a type of one's own is compared the way EF Core compares it (the property's value
        // comparer: the type's Equals), not by reference and not by text.
        if (TryCreateSeek(queryContext, filter) is { Value: { } value } seek
            && !JsonColdStoreKeyDescriptor.ReadsBackExactly(value.GetType())
            && typeof(TEntity).GetProperty(seek.PropertyName) is { } clrProperty
            && queryContext.Context.Model.FindEntityType(typeof(TEntity))?.FindProperty(seek.PropertyName) is { } property)
        {
            // the provider's change comparer is not how a filter compares: without it, EF Core's default
            var comparer = property.GetValueComparer() is IJsonColdStoreChangeComparer
                ? ValueComparer.CreateDefault(property.ClrType, favorStructuralComparisons: false)
                : property.GetValueComparer();
            // A converted value comes back through its converter, not through JSON.
            var back = JsonColdStorePropertyConversion.For(property) is { } conversion
                ? conversion.Converter.ConvertFromProvider(conversion.ToProvider(value))
                : JsonColdStoreEntityRecordStore.ReadBack(value);
            if (!comparer.Equals(value, back))
            {
                throw Unsupported(
                    $"A record can't be found by a value of type {value.GetType().Name}: stored, it is not read back as a value "
                    + "that equals the one given. The type needs Equals (value equality, as EF Core compares keys) "
                    + "and a public constructor or settable properties that restore its value from JSON.");
            }

            return entity => comparer.Equals(clrProperty.GetValue(entity), value);
        }

        return CompileLambda<TEntity, bool>(queryContext, filter);
    }

    private sealed record JsonColdStoreKeyEqualityAccess(Func<string, bool>? Matcher);

    private static JsonColdStoreKeyEqualityAccess? TryCreateKeyEqualityAccess(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQueryPlan plan)
    {
        if (descriptor.Key.PropertyNames.Count != 1)
            return null;

        var keyName = descriptor.Key.PropertyNames[0];
        var keyProperty = descriptor.FindProperty(keyName);
        foreach (var filter in plan.Filters)
        {
            var seek = TryCreateSeek(queryContext, filter);
            if (seek is not null && string.Equals(seek.PropertyName, keyName, StringComparison.Ordinal) && seek.Value is not null)
                return new JsonColdStoreKeyEqualityAccess(JsonColdStoreIndexLookup.KeyNameMatcher(keyProperty, seek.Value));

            var contains = TryCreateContains(queryContext, filter);
            if (contains is not null && string.Equals(contains.PropertyName, keyName, StringComparison.Ordinal))
            {
                if (contains.OwnEquality)
                    return new JsonColdStoreKeyEqualityAccess(null);

                var matchers = new List<Func<string, bool>>();
                var unjudged = false;
                foreach (var value in contains.Values.Where(value => value is not null))
                {
                    if (JsonColdStoreIndexLookup.ForKey(keyProperty, value) is { Kind: JsonColdStoreLookupKind.None })
                        continue;

                    var matcher = JsonColdStoreIndexLookup.KeyNameMatcher(keyProperty, value!);
                    if (matcher is null)
                        unjudged = true;
                    else
                        matchers.Add(matcher);
                }

                return new JsonColdStoreKeyEqualityAccess(
                    unjudged ? null : name => matchers.Any(matcher => matcher(name)));
            }

            // A comparison of the key with something that couldn't be turned into a lookup (long == double).
            if (IsEqualityOnMember(filter, keyName))
                return new JsonColdStoreKeyEqualityAccess(null);
        }

        return null;
    }

    private static bool IsEqualityOnMember(LambdaExpression filter, string propertyName)
    {
        if (filter.Body is not BinaryExpression { NodeType: ExpressionType.Equal } binary)
            return false;

        static bool IsMember(Expression expression, ParameterExpression parameter, string name)
        {
            while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
                expression = ((UnaryExpression)expression).Operand;

            return expression is MemberExpression { Expression: ParameterExpression memberParameter, Member: PropertyInfo property }
                && memberParameter == parameter
                && string.Equals(property.Name, name, StringComparison.Ordinal);
        }

        var parameter = filter.Parameters[0];
        return IsMember(binary.Left, parameter, propertyName) && !Reads(binary.Right, parameter)
            || IsMember(binary.Right, parameter, propertyName) && !Reads(binary.Left, parameter);
    }

    // A value that reads the record itself can't be looked up: the filter answers.
    private static bool Reads(Expression expression, ParameterExpression parameter)
    {
        var search = new ParameterSearch(parameter);
        search.Visit(expression);
        return search.Found;
    }

    private sealed class ParameterSearch(ParameterExpression parameter) : ExpressionVisitor
    {
        internal bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == parameter;
            return node;
        }
    }

    private static async Task<List<TEntity>> ReadIndexLookupAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        string propertyName,
        JsonColdStoreLookup lookup,
        CancellationToken cancellationToken,
        int? maxResults = null)
        where TEntity : class
    {
        switch (lookup.Kind)
        {
            case JsonColdStoreLookupKind.None:
                return [];
            case JsonColdStoreLookupKind.Key:
                return (await entityStore.ReadEntitiesByIndexAsync<TEntity>(
                        propertyName,
                        lookup.Value!,
                        cancellationToken,
                        maxResults)
                    .ConfigureAwait(false)).ToList();
            case JsonColdStoreLookupKind.Range:
                return (await entityStore.ReadEntitiesByIndexedRangeAsync<TEntity>(
                        propertyName,
                        JsonColdStoreIndexLookup.EqualityRange(lookup.Value!),
                        cancellationToken)
                    .ConfigureAwait(false)).ToList();
            default:
                return (await entityStore.ReadEntitiesByIndexedPropertyAsync<TEntity>(
                        propertyName,
                        cancellationToken)
                    .ConfigureAwait(false)).ToList();
        }
    }

    private static async Task<List<TEntity>> ReadContainsCandidatesAsync<TEntity>(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryContains contains,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var results = new List<TEntity>();
        if (contains.Values.Count == 0 && !contains.OwnEquality)
            return results;

        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        var property = entityDescriptor.FindProperty(contains.PropertyName);
        if (IsSinglePropertyKeyContains(entityDescriptor, contains))
        {
            foreach (var value in contains.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (value is null)
                    continue;

                var keyLookup = JsonColdStoreIndexLookup.ForKey(property, value)!;
                if (keyLookup.Kind == JsonColdStoreLookupKind.None)
                    continue;

                var entity = await entityStore.ReadEntityAsync<TEntity>(
                        keyLookup.Value!,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (entity is null)
                    continue;

                var recordId = JsonColdStoreKeyNames.Identity(entityDescriptor, entity);
                if (seenRecordIds.Add(recordId))
                    results.Add(entity);
            }

            return results;
        }

        var lookups = contains.Values
            .Select(value => JsonColdStoreIndexLookup.ForIndex(property, value))
            .ToArray();
        if (contains.OwnEquality || lookups.Any(lookup => lookup.Kind == JsonColdStoreLookupKind.All))
        {
            return await ReadIndexLookupAsync<TEntity>(
                    entityStore,
                    contains.PropertyName,
                    new JsonColdStoreLookup(JsonColdStoreLookupKind.All, null, ExactText: false),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var lookup in lookups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var indexed = await ReadIndexLookupAsync<TEntity>(
                    entityStore,
                    contains.PropertyName,
                    lookup,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var entity in indexed)
            {
                var recordId = JsonColdStoreKeyNames.Identity(entityDescriptor, entity);
                if (seenRecordIds.Add(recordId))
                    results.Add(entity);
            }
        }

        return results;
    }

    private static bool CanUseSeek(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQuerySeek? seek)
    {
        if (seek is null || seek.Value is null)
            return false;

        if (IsSinglePropertyKeySeek(descriptor, seek))
            return JsonColdStoreIndexLookup.ForKey(descriptor.FindProperty(seek.PropertyName), seek.Value) is not null;

        return descriptor.Indexes.Any(index =>
            index.PropertyNames.Length == 1
            && string.Equals(index.PropertyNames[0], seek.PropertyName, StringComparison.Ordinal));
    }

    private static bool CanUseContains(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQueryContains? contains)
    {
        if (contains is null)
            return false;

        if (IsSinglePropertyKeyContains(descriptor, contains))
        {
            var keyProperty = descriptor.FindProperty(contains.PropertyName);
            return !contains.OwnEquality && contains.Values.All(value =>
                value is null || JsonColdStoreIndexLookup.ForKey(keyProperty, value) is not null);
        }

        return descriptor.Indexes.Any(index =>
            index.PropertyNames.Length == 1
            && string.Equals(index.PropertyNames[0], contains.PropertyName, StringComparison.Ordinal));
    }

    private static bool CanUseIndexedRange(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQueryRange? range)
    {
        if (range is null || range.Value is null)
            return false;

        return descriptor.Indexes.Any(index =>
            index.PropertyNames.Length == 1
            && string.Equals(index.PropertyNames[0], range.PropertyName, StringComparison.Ordinal));
    }

    private static bool IsSinglePropertyKeySeek(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQuerySeek seek) =>
        descriptor.Key.PropertyNames.Count == 1
        && string.Equals(descriptor.Key.PropertyNames[0], seek.PropertyName, StringComparison.Ordinal);

    private static bool IsSinglePropertyKeyContains(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreQueryContains contains) =>
        descriptor.Key.PropertyNames.Count == 1
        && string.Equals(descriptor.Key.PropertyNames[0], contains.PropertyName, StringComparison.Ordinal);

    private static JsonColdStoreQuerySeek? TryCreateSeek(
        QueryContext queryContext,
        LambdaExpression filter)
    {
        // DbSet.Find compares a value-type key as object.Equals((object)e.Key, value).
        if (filter.Body is MethodCallExpression { Object: null, Arguments.Count: 2 } call
            && call.Method.DeclaringType == typeof(object)
            && call.Method.Name == nameof(object.Equals))
        {
            return TryCreateSeek(queryContext, filter.Parameters[0], call.Arguments[0], call.Arguments[1])
                ?? TryCreateSeek(queryContext, filter.Parameters[0], call.Arguments[1], call.Arguments[0]);
        }

        if (filter.Body is not BinaryExpression binary || binary.NodeType != ExpressionType.Equal)
            return null;

        return TryCreateSeek(queryContext, filter.Parameters[0], binary.Left, binary.Right)
            ?? TryCreateSeek(queryContext, filter.Parameters[0], binary.Right, binary.Left);
    }

    private static JsonColdStoreQuerySeek? TryCreateSeek(
        QueryContext queryContext,
        ParameterExpression parameter,
        Expression memberExpression,
        Expression valueExpression)
    {
        var unwrappedMember = UnwrapLosslessConvert(memberExpression);
        if (unwrappedMember is not MemberExpression member
            || member.Expression != parameter
            || member.Member is not PropertyInfo property
            || Reads(valueExpression, parameter))
        {
            return null;
        }

        return new JsonColdStoreQuerySeek(property.Name, Evaluate(queryContext, valueExpression));
    }

    private static JsonColdStoreQueryContains? TryCreateContains(
        QueryContext queryContext,
        LambdaExpression filter)
    {
        var body = UnwrapConvert(filter.Body);
        if (body is not MethodCallExpression call
            || !string.Equals(call.Method.Name, nameof(Enumerable.Contains), StringComparison.Ordinal))
        {
            return null;
        }

        Expression collectionExpression;
        Expression valueExpression;
        if (call.Object is not null && call.Arguments.Count == 1)
        {
            collectionExpression = call.Object;
            valueExpression = call.Arguments[0];
        }
        else if (call.Object is null && call.Arguments.Count == 2)
        {
            collectionExpression = call.Arguments[0];
            valueExpression = call.Arguments[1];
        }
        else
        {
            return null;
        }

        var propertyName = TryGetFilterPropertyName(filter.Parameters[0], valueExpression);
        if (propertyName is null || Reads(collectionExpression, filter.Parameters[0]))
            return null;

        // EF Core asks a collection's own Contains through AsQueryable: what is searched is the collection itself.
        var collection = Evaluate(
            queryContext,
            collectionExpression is MethodCallExpression { Arguments.Count: 1 } wrapper
                && wrapper.Method.DeclaringType == typeof(Queryable)
                && wrapper.Method.Name == nameof(Queryable.AsQueryable)
                    ? wrapper.Arguments[0]
                    : collectionExpression);
        var values = EnumerateContainsValues(collection)
            .Distinct()
            .ToArray();
        var ownEquality = collection is not null && HasOwnEquality(collection, call.Object is not null);
        return new JsonColdStoreQueryContains(propertyName, values, ownEquality);
    }

    // Whether the collection's Contains may match a value that the type's own equality tells apart, as a set with a
    // case-insensitive comparer does. A lookup finds equal values only.
    private static bool HasOwnEquality(object collection, bool ownMethod)
    {
        var type = collection.GetType();
        // LINQ's sequences and the lists the compiler makes for collection expressions compare as the type does.
        if (type.IsArray
            || type.Namespace == "System.Linq"
            || type.Name.StartsWith("<>z__", StringComparison.Ordinal))
        {
            return false;
        }

        // A sequence that is no collection is compared item by item, unless it has a Contains of its own.
        if (!ownMethod
            && !type.GetInterfaces().Any(face => face.IsGenericType
                && face.GetGenericTypeDefinition() == typeof(ICollection<>)))
        {
            return false;
        }

        if (!type.IsGenericType)
            return true;

        var definition = type.GetGenericTypeDefinition();
        if (definition == typeof(List<>)
            || definition == typeof(ImmutableArray<>)
            || definition == typeof(ImmutableList<>))
        {
            return false;
        }

        if (definition != typeof(HashSet<>))
            return true;

        var comparer = type.GetProperty(nameof(HashSet<object>.Comparer))?.GetValue(collection);
        var standard = typeof(EqualityComparer<>)
            .MakeGenericType(type.GetGenericArguments())
            .GetProperty(nameof(EqualityComparer<object>.Default))?
            .GetValue(null);
        return !ReferenceEquals(comparer, standard) && !ReferenceEquals(comparer, StringComparer.Ordinal);
    }

    private static IEnumerable<object?> EnumerateContainsValues(object? value)
    {
        if (value is null)
            throw Unsupported("Contains filters require a non-null value collection.");
        if (value is string)
            throw Unsupported("String Contains filters are not supported.");
        if (value is not IEnumerable values)
            throw Unsupported("Contains filters require an enumerable value collection.");

        foreach (var item in values)
            yield return item;
    }

    private static JsonColdStoreQueryRange? TryCreateRange(
        QueryContext queryContext,
        LambdaExpression filter)
    {
        if (filter.Body is not BinaryExpression binary
            || binary.NodeType is not (ExpressionType.GreaterThan
                or ExpressionType.GreaterThanOrEqual
                or ExpressionType.LessThan
                or ExpressionType.LessThanOrEqual))
        {
            return null;
        }

        return TryCreateRange(
                queryContext,
                filter.Parameters[0],
                binary.Left,
                binary.Right,
                binary.NodeType)
            ?? TryCreateRange(
                queryContext,
                filter.Parameters[0],
                binary.Right,
                binary.Left,
                InvertRangeOperator(binary.NodeType));
    }

    private static JsonColdStoreQueryRange? TryCreateRange(
        QueryContext queryContext,
        ParameterExpression parameter,
        Expression memberExpression,
        Expression valueExpression,
        ExpressionType operatorType)
    {
        var unwrappedMember = UnwrapLosslessConvert(memberExpression);
        if (unwrappedMember is not MemberExpression member
            || member.Expression != parameter
            || member.Member is not PropertyInfo property
            || Reads(valueExpression, parameter))
        {
            return null;
        }

        return new JsonColdStoreQueryRange(
            property.Name,
            Evaluate(queryContext, valueExpression),
            operatorType);
    }

    private static ExpressionType InvertRangeOperator(ExpressionType operatorType) =>
        operatorType switch
        {
            ExpressionType.GreaterThan => ExpressionType.LessThan,
            ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
            ExpressionType.LessThan => ExpressionType.GreaterThan,
            ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
            _ => operatorType,
        };

    private static string? TryGetFilterPropertyName(
        ParameterExpression parameter,
        Expression expression)
    {
        var unwrapped = UnwrapLosslessConvert(expression);
        return unwrapped is MemberExpression
            {
                Expression: ParameterExpression memberParameter,
                Member: PropertyInfo property,
            }
            && memberParameter == parameter
                ? property.Name
                : null;
    }

    // A conversion around the property may be dropped for a lookup only if every stored value reaches the
    // same value on the other side: (int)x.Long == 5 is also true for 4294967301, so it is not looked up.
    private static Expression UnwrapLosslessConvert(Expression expression)
    {
        while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
        {
            var unary = (UnaryExpression)expression;
            if (!IsLosslessConversion(unary.Operand.Type, unary.Type))
                return expression;

            expression = unary.Operand;
        }

        return expression;
    }

    private static bool IsLosslessConversion(Type from, Type to)
    {
        if (from == to || to == typeof(object))
            return true;

        var fromNullable = Nullable.GetUnderlyingType(from);
        var toNullable = Nullable.GetUnderlyingType(to);
        if (fromNullable is not null && toNullable is null)
            return false;

        var source = fromNullable ?? from;
        var target = toNullable ?? to;
        if (source == target)
            return true;

        if (source.IsEnum)
            source = Enum.GetUnderlyingType(source);
        if (target.IsEnum)
            return false;
        if (source == target)
            return true;

        return LosslessNumericConversions.TryGetValue(source, out var targets) && targets.Contains(target);
    }

    private static readonly Dictionary<Type, HashSet<Type>> LosslessNumericConversions = new()
    {
        [typeof(sbyte)] = [typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal)],
        [typeof(byte)] = [typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(short)] = [typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal)],
        [typeof(ushort)] = [typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(char)] = [typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(int)] = [typeof(long), typeof(double), typeof(decimal)],
        [typeof(uint)] = [typeof(long), typeof(ulong), typeof(double), typeof(decimal)],
        [typeof(long)] = [typeof(decimal)],
        [typeof(ulong)] = [typeof(decimal)],
        [typeof(float)] = [typeof(double)],
    };

    // The value of an expression with every conversion in it applied: (int)d is 5 for d = 5.7, and (byte)i wraps.
    // Only a conversion that changes no value is dropped: to object (boxing), or to the nullable form of the same type.
    internal static object? Evaluate(QueryContext queryContext, Expression expression)
    {
        var current = expression;
        while (current.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
            && ((UnaryExpression)current).Method is null
            && IsBoxingOrNullableLift(((UnaryExpression)current).Operand.Type, current.Type))
        {
            current = ((UnaryExpression)current).Operand;
        }

        if (current is ConstantExpression constant)
            return constant.Value;
        if (current is QueryParameterExpression parameter)
            return queryContext.Parameters[parameter.Name];

        var bound = new QueryParameterBindingVisitor(queryContext).Visit(current)!;
        var boxed = Expression.Convert(bound, typeof(object));
        return Expression.Lambda<Func<object?>>(boxed).Compile().Invoke();
    }

    private static bool IsBoxingOrNullableLift(Type from, Type to) =>
        to == typeof(object) || Nullable.GetUnderlyingType(to) == from;

    private static Expression UnwrapConvert(Expression expression)
    {
        while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
            expression = ((UnaryExpression)expression).Operand;

        return expression;
    }

    internal sealed class QueryParameterBindingVisitor(QueryContext queryContext) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            if (node is QueryParameterExpression parameter)
            {
                var value = queryContext.Parameters[parameter.Name];
                return Expression.Constant(value, node.Type);
            }

            return base.VisitExtension(node);
        }
    }

    private static NotSupportedException Unsupported(string message) =>
        new("JSONColdStore EF provider support is incomplete: " + message);
}

internal sealed record JsonColdStoreQueryPlan(
    Type EntityType,
    IReadOnlyList<LambdaExpression> Filters,
    IReadOnlyList<JsonColdStoreQueryOrdering> Orderings,
    Expression? Skip,
    Expression? Take,
    LambdaExpression? Projection,
    IReadOnlyList<JsonColdStoreQueryInclude> Includes,
    IReadOnlyList<JsonColdStoreUpdateAssignment> UpdateAssignments,
    JsonColdStoreQueryTerminal Terminal,
    QueryTrackingBehavior? TrackingBehavior,
    QuerySplittingBehavior? SplittingBehavior,
    bool ExplicitScan,
    JsonColdStoreIgnoredFilters IgnoredFilters)
{
    // Set when the query starts from a shared-type entity.
    internal string? SharedRootName { get; init; }

    // The one gate of the query. Set where it is run, which knows the policy.
    internal JsonColdStoreScanGate Gate { get; init; } =
        JsonColdStoreScanGate.ForQuery(JsonColdStoreScanPolicy.FailUnlessExplicit, explicitScan: false);

    // Navigation paths ("Orders", "Orders.Lines") that the filters and orderings read.
    internal IReadOnlyCollection<string> FilterPaths { get; init; } = [];

    // Navigation paths that the projection reads.
    internal IReadOnlyCollection<string> ProjectionPaths { get; init; } = [];

    // Filters, Orderings, Skip and Take are the first page of the query. The operators written after it, in their
    // order; and those written after a Distinct over the projection, which see the projected values.
    internal IReadOnlyList<JsonColdStoreQueryStep> LaterSteps { get; init; } = [];

    internal IReadOnlyList<JsonColdStoreQueryStep> ProjectedSteps { get; init; } = [];

    private static readonly MethodInfo ExplicitScanMethod =
        typeof(JsonColdStoreQueryableExtensions)
            .GetMethod(nameof(JsonColdStoreQueryableExtensions.AsJsonColdStoreExplicitScan))
        ?? throw new InvalidOperationException("The JSONColdStore query planner is misconfigured.");

    internal static JsonColdStoreQueryPlan Create(Expression query, QueryContext queryContext)
    {
        var builder = Parse(query);
        var model = queryContext.Context.Model;
        if (builder.Projection is not null)
            builder.Projection = (LambdaExpression)new EfPropertyRewriter(model)
                .Visit(OverEntity(builder.Projection, builder.EntityType));
        var filterPaths = new HashSet<string>(StringComparer.Ordinal);
        var projectionPaths = new HashSet<string>(StringComparer.Ordinal);
        CheckUserExpressions(builder, model, filterPaths, projectionPaths);
        var ignoredFilters = ResolveIgnoredFilters(queryContext, builder);
        var userFilterCount = builder.Filters.Count;
        AddModelQueryFilters(builder, queryContext, ignoredFilters);
        foreach (var modelFilter in builder.Filters.Skip(userFilterCount))
        {
            JsonColdStoreQueryGuard.CheckLambda(
                model,
                $"The query filter of '{builder.EntityType.Name}'",
                modelFilter,
                RelatedTarget(builder, model, filterPaths),
                JsonColdStoreQueryGuard.ModeFor(builder.Metadata(model)));
        }

        // A projection returns no records of the queried type, and ExecuteUpdate returns none at all.
        IReadOnlyList<JsonColdStoreQueryInclude> includes = builder.Includes;
        if (!builder.IgnoreAutoIncludes
            && builder.Projection is null
            && builder.UpdateAssignments.Count == 0
            && model.FindEntityType(builder.EntityType) is { } queried)
        {
            includes = JsonColdStoreAutoIncludes.Expand(queried, builder.Includes);
        }

        return new JsonColdStoreQueryPlan(
            builder.EntityType,
            builder.Filters,
            builder.Orderings,
            builder.Skip,
            builder.Take,
            builder.Projection,
            includes,
            builder.UpdateAssignments,
            builder.Terminal,
            builder.TrackingBehavior,
            builder.SplittingBehavior,
            builder.ExplicitScan,
            ignoredFilters)
        {
            SharedRootName = builder.SharedRoot?.Name,
            FilterPaths = filterPaths,
            ProjectionPaths = projectionPaths,
            LaterSteps = builder.LaterSteps,
            ProjectedSteps = builder.ProjectedSteps,
        };
    }

    // Where the guard notes the navigations to load; null (they are refused) for a shared-type root,
    // whose records are not loaded by type.
    private static HashSet<string>? RelatedTarget(
        JsonColdStoreQueryPlanBuilder builder,
        IModel model,
        HashSet<string> paths) =>
        model.FindEntityType(builder.EntityType) is { HasSharedClrType: false } ? paths : null;

    // The one check every query passes before anything is read (see JsonColdStoreQueryGuard).
    private static void CheckUserExpressions(
        JsonColdStoreQueryPlanBuilder builder,
        IModel model,
        HashSet<string> filterPaths,
        HashSet<string> projectionPaths)
    {
        var mode = JsonColdStoreQueryGuard.ModeFor(builder.Metadata(model));
        var related = RelatedTarget(builder, model, filterPaths);
        foreach (var filter in builder.Filters)
            JsonColdStoreQueryGuard.CheckLambda(model, "The filter", filter, related, mode);
        foreach (var ordering in builder.Orderings)
            JsonColdStoreQueryGuard.CheckLambda(model, "The ordering", ordering.KeySelector, related, mode);
        foreach (var step in builder.LaterSteps)
        {
            var relatedToStep = RelatedTarget(builder, model, step.RelatedPaths);
            if (step is JsonColdStoreQueryStep.Filter later)
                JsonColdStoreQueryGuard.CheckLambda(model, "The filter", later.Predicate, relatedToStep, mode);
            else if (step is JsonColdStoreQueryStep.Order order)
            {
                foreach (var ordering in order.Orderings)
                    JsonColdStoreQueryGuard.CheckLambda(model, "The ordering", ordering.KeySelector, relatedToStep, mode);
            }
        }

        if (builder.Projection is not null)
        {
            JsonColdStoreQueryGuard.CheckProjection(
                model,
                builder.Projection,
                RelatedTarget(builder, model, projectionPaths));
        }
        foreach (var assignment in builder.UpdateAssignments)
        {
            if (assignment.ValueSelector is not null)
                JsonColdStoreQueryGuard.CheckLambda(model, "The ExecuteUpdate value", assignment.ValueSelector);
            else if (assignment.ValueExpression is not null)
                JsonColdStoreQueryGuard.Check(model, "The ExecuteUpdate value", assignment.ValueExpression, null);
        }
    }

    private static JsonColdStoreIgnoredFilters ResolveIgnoredFilters(
        QueryContext queryContext,
        JsonColdStoreQueryPlanBuilder builder)
    {
        if (builder.IgnoreAllQueryFilters)
            return JsonColdStoreIgnoredFilters.All;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var keyExpression in builder.IgnoredFilterKeyExpressions)
        {
            if (JsonColdStoreQueryExecutor.Evaluate(queryContext, keyExpression) is IEnumerable<string> values)
                keys.UnionWith(values);
        }

        return keys.Count == 0 ? JsonColdStoreIgnoredFilters.None : new JsonColdStoreIgnoredFilters(false, keys);
    }

    // Model query filters join the plan through AddFilters like a user Where, so the access-path
    // chooser sees them. Their bodies are rebound to the plan's entity parameter and to the
    // current context before that.
    private static void AddModelQueryFilters(
        JsonColdStoreQueryPlanBuilder builder,
        QueryContext queryContext,
        JsonColdStoreIgnoredFilters ignoredFilters)
    {
        var parameter = Expression.Parameter(builder.EntityType, "e");
        foreach (var body in JsonColdStoreQueryFilterBinder.CreateBodies(
                     queryContext,
                     builder.Metadata(queryContext.Context.Model),
                     ignoredFilters,
                     parameter))
        {
            AddFilters(builder, Expression.Lambda(body, parameter));
        }
    }

    private static JsonColdStoreQueryPlanBuilder Parse(Expression expression)
    {
        // FromSql, table functions and temporal queries derive from the root; only the plain root is a table read.
        if (expression is EntityQueryRootExpression root && root.GetType() == typeof(EntityQueryRootExpression))
            return new JsonColdStoreQueryPlanBuilder(root.EntityType.ClrType)
            {
                SharedRoot = root.EntityType.HasSharedClrType ? root.EntityType : null,
            };

        if (expression is EntityQueryRootExpression)
        {
            throw Unsupported(
                "SQL queries, table functions and temporal queries are not supported; "
                + "use LINQ over the DbSet.");
        }

        if (expression is not MethodCallExpression call)
            throw Unsupported("The LINQ query expression is not supported.");

        if (IsExplicitScanCall(call))
        {
            var builder = Parse(call.Arguments[0]);
            builder.ExplicitScan = true;
            return builder;
        }

        var methodName = call.Method.Name;
        switch (methodName)
        {
            case nameof(EntityFrameworkQueryableExtensions.AsNoTracking):
            case nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution):
            {
                var builder = Parse(call.Arguments[0]);
                builder.TrackingBehavior = QueryTrackingBehavior.NoTracking;
                return builder;
            }

            case nameof(EntityFrameworkQueryableExtensions.AsTracking):
            {
                var builder = Parse(call.Arguments[0]);
                builder.TrackingBehavior = call.Arguments.Count == 2
                    ? ParseTrackingBehavior(call.Arguments[1])
                    : QueryTrackingBehavior.TrackAll;
                return builder;
            }

            case nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters):
            {
                var builder = Parse(call.Arguments[0]);
                if (call.Arguments.Count == 1)
                    builder.IgnoreAllQueryFilters = true;
                else
                    builder.IgnoredFilterKeyExpressions.Add(call.Arguments[1]);

                return builder;
            }

            case nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes):
            {
                var builder = Parse(call.Arguments[0]);
                builder.IgnoreAutoIncludes = true;
                return builder;
            }

            case nameof(RelationalQueryableExtensions.AsSplitQuery):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.SplittingBehavior == QuerySplittingBehavior.SingleQuery)
                {
                    throw Unsupported(
                        "AsSplitQuery cannot be combined with AsSingleQuery.");
                }

                builder.SplittingBehavior = QuerySplittingBehavior.SplitQuery;
                return builder;
            }

            case nameof(RelationalQueryableExtensions.AsSingleQuery):
                throw Unsupported(
                    "AsSingleQuery is not supported for JSONColdStore Include materialization; use AsSplitQuery.");

            case nameof(Queryable.OfType):
            {
                var builder = Parse(call.Arguments[0]);
                var type = call.Method.GetGenericArguments()[0];
                if (builder.Projection is not null || builder.Skip is not null || builder.Take is not null)
                    throw Unsupported("OfType after projection or paging is not supported.");
                if (type.IsAssignableFrom(builder.EntityType))
                    return builder;
                if (!builder.EntityType.IsAssignableFrom(type))
                    throw Unsupported("OfType is only supported with a type derived from the queried one.");

                // From here on the query is one over that type: only its folder and those below it are read.
                builder.NarrowTo(type);
                return builder;
            }

            case nameof(Queryable.Where):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("Filtering after projection is not supported.");

                AddUserFilters(builder, call.Arguments[1]);
                return builder;
            }

            case nameof(Queryable.OrderBy):
            case nameof(Queryable.OrderByDescending):
            case nameof(Queryable.ThenBy):
            case nameof(Queryable.ThenByDescending):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("Ordering after projection is not supported.");

                var ordering = new JsonColdStoreQueryOrdering(
                    UnquoteLambda(call.Arguments[1]),
                    methodName is nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenByDescending));
                if (methodName is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                    builder.AddOrderBy(ordering);
                else if (!builder.TryAddThenBy(ordering))
                    throw Unsupported("ThenBy requires an OrderBy directly before it.");

                return builder;
            }

            case nameof(Queryable.Skip):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.ProjectedSteps.Count > 0)
                    builder.ProjectedSteps.Add(new JsonColdStoreQueryStep.Skip(call.Arguments[1]));
                else if (builder.IsPaged)
                    builder.LaterSteps.Add(new JsonColdStoreQueryStep.Skip(call.Arguments[1]));
                else
                    builder.Skip = call.Arguments[1];

                return builder;
            }

            case nameof(Queryable.Take):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.ProjectedSteps.Count > 0)
                    builder.ProjectedSteps.Add(new JsonColdStoreQueryStep.Take(call.Arguments[1]));
                else if (builder.Take is not null || builder.LaterSteps.Count > 0)
                    builder.LaterSteps.Add(new JsonColdStoreQueryStep.Take(call.Arguments[1]));
                else
                    builder.Take = call.Arguments[1];

                return builder;
            }

            case nameof(Queryable.Select):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("Only one projection operator is supported.");

                builder.Projection = UnquoteLambda(call.Arguments[1]);
                return builder;
            }

            case nameof(EntityFrameworkQueryableExtensions.Include):
            {
                if (call.Arguments.Count != 2)
                    throw Unsupported("Include requires one navigation selector.");

                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("Include after projection is not supported.");

                var navigationPath = ParseIncludeNavigationPath(call.Arguments[1]);
                if (!builder.Includes.Any(include => include.NavigationPath.SequenceEqual(navigationPath, StringComparer.Ordinal)))
                {
                    var newInclude = JsonColdStoreQueryInclude.Create(navigationPath[0]);
                    foreach (var name in navigationPath.Skip(1))
                        newInclude = newInclude.Append(name);

                    builder.Includes.Add(newInclude);
                }

                return builder;
            }

            case nameof(EntityFrameworkQueryableExtensions.ThenInclude):
            {
                if (call.Arguments.Count != 2)
                    throw Unsupported("ThenInclude requires one navigation selector.");

                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("ThenInclude after projection is not supported.");
                if (builder.Includes.Count == 0)
                    throw Unsupported("ThenInclude requires a preceding Include.");

                var previous = builder.Includes[^1];
                foreach (var name in ParseIncludeNavigationPath(call.Arguments[1]))
                    previous = previous.Append(name);

                builder.Includes[^1] = previous;
                return builder;
            }

            case nameof(Queryable.Distinct):
            {
                if (call.Arguments.Count != 1)
                    throw Unsupported("Distinct with a custom comparer is not supported.");

                var builder = Parse(call.Arguments[0]);

                // Records differ by their keys, so without a projection there is nothing to remove.
                if (builder.Projection is not null)
                    builder.ProjectedSteps.Add(new JsonColdStoreQueryStep.Distinct());

                return builder;
            }

            case nameof(Queryable.First):
            case nameof(Queryable.FirstOrDefault):
            case nameof(Queryable.Single):
            case nameof(Queryable.SingleOrDefault):
            case nameof(Queryable.Count):
            case nameof(Queryable.LongCount):
            case nameof(Queryable.Any):
            {
                var builder = Parse(call.Arguments[0]);
                if (call.Arguments.Count == 2)
                {
                    if (builder.Projection is not null)
                        throw Unsupported("Predicate terminals after projection are not supported.");

                    AddUserFilters(builder, call.Arguments[1]);
                }

                builder.Terminal = methodName switch
                {
                    nameof(Queryable.First) => JsonColdStoreQueryTerminal.First,
                    nameof(Queryable.FirstOrDefault) => JsonColdStoreQueryTerminal.FirstOrDefault,
                    nameof(Queryable.Single) => JsonColdStoreQueryTerminal.Single,
                    nameof(Queryable.SingleOrDefault) => JsonColdStoreQueryTerminal.SingleOrDefault,
                    nameof(Queryable.Count) => JsonColdStoreQueryTerminal.Count,
                    nameof(Queryable.LongCount) => JsonColdStoreQueryTerminal.LongCount,
                    nameof(Queryable.Any) => JsonColdStoreQueryTerminal.Any,
                    _ => JsonColdStoreQueryTerminal.Sequence,
                };
                return builder;
            }

            case "ExecuteUpdate":
            case "ExecuteUpdateAsync":
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("ExecuteUpdate after projection is not supported.");
                if (builder.Orderings.Count > 0)
                    throw Unsupported("ExecuteUpdate after ordering is not supported.");
                if (builder.IsPaged)
                    throw Unsupported("ExecuteUpdate after paging is not supported.");
                if (builder.Filters.Count == 0)
                    throw Unsupported("ExecuteUpdate without a filter is not supported.");
                if (call.Arguments.Count < 2)
                    throw Unsupported("ExecuteUpdate requires SetProperty assignments.");

                builder.UpdateAssignments.AddRange(ParseUpdateAssignments(call.Arguments[1]));
                return builder;
            }

            default:
                throw Unsupported(
                    $"The LINQ query method '{methodName}' is not supported by JSONColdStore yet.");
        }
    }

    private static bool IsExplicitScanCall(MethodCallExpression call) =>
        call.Method.IsGenericMethod
        && call.Method.GetGenericMethodDefinition() == ExplicitScanMethod;

    private static QueryTrackingBehavior ParseTrackingBehavior(Expression expression)
    {
        var unwrapped = UnwrapConvert(expression);
        if (unwrapped is ConstantExpression { Value: QueryTrackingBehavior behavior })
            return behavior;

        return QueryTrackingBehavior.TrackAll;
    }

    private static IReadOnlyList<JsonColdStoreUpdateAssignment> ParseUpdateAssignments(Expression expression)
    {
        if (expression is NewArrayExpression array)
        {
            var arrayAssignments = array.Expressions
                .Select(ParseUpdateAssignmentTuple)
                .ToArray();
            if (arrayAssignments.Length == 0)
                throw Unsupported("ExecuteUpdate requires at least one SetProperty assignment.");

            return arrayAssignments;
        }

        var lambda = UnquoteLambda(expression);
        if (lambda.Parameters.Count != 1)
            throw Unsupported("ExecuteUpdate SetProperty calls must use one setter parameter.");

        var assignments = new List<JsonColdStoreUpdateAssignment>();
        ParseSetPropertyCalls(lambda.Body, lambda.Parameters[0], assignments);
        if (assignments.Count == 0)
            throw Unsupported("ExecuteUpdate requires at least one SetProperty assignment.");

        return assignments;
    }

    private static JsonColdStoreUpdateAssignment ParseUpdateAssignmentTuple(Expression expression)
    {
        if (expression is not NewExpression { Arguments.Count: >= 2 } create)
            throw Unsupported("ExecuteUpdate SetProperty assignment shape is not supported.");

        var propertyLambda = UnquoteLambda(create.Arguments[0]);
        if (propertyLambda.Parameters.Count != 1)
            throw Unsupported("ExecuteUpdate property selectors must use one entity parameter.");

        var propertyName = TryGetPropertyName(
                propertyLambda.Parameters[0],
                propertyLambda.Body)
            ?? throw Unsupported("ExecuteUpdate only supports direct property selectors.");

        var valueExpression = create.Arguments[1];
        var valueSelector = valueExpression as LambdaExpression;
        return new JsonColdStoreUpdateAssignment(
            propertyName,
            valueSelector,
            valueSelector is null ? valueExpression : null);
    }

    private static void ParseSetPropertyCalls(
        Expression expression,
        ParameterExpression settersParameter,
        List<JsonColdStoreUpdateAssignment> assignments)
    {
        if (expression is not MethodCallExpression call
            || !string.Equals(call.Method.Name, "SetProperty", StringComparison.Ordinal))
        {
            throw Unsupported("ExecuteUpdate only supports SetProperty assignment calls.");
        }

        var target = call.Object;
        var argumentOffset = 0;
        if (target is null)
        {
            if (call.Arguments.Count < 3)
                throw Unsupported("ExecuteUpdate SetProperty call shape is not supported.");

            target = call.Arguments[0];
            argumentOffset = 1;
        }

        if (target == settersParameter)
        {
            // First assignment in the chain.
        }
        else
        {
            ParseSetPropertyCalls(target, settersParameter, assignments);
        }

        if (call.Arguments.Count <= argumentOffset + 1)
            throw Unsupported("ExecuteUpdate SetProperty call shape is not supported.");

        var propertyLambda = UnquoteLambda(call.Arguments[argumentOffset]);
        if (propertyLambda.Parameters.Count != 1)
            throw Unsupported("ExecuteUpdate property selectors must use one entity parameter.");

        var propertyName = TryGetPropertyName(
                propertyLambda.Parameters[0],
                propertyLambda.Body)
            ?? throw Unsupported("ExecuteUpdate only supports direct property selectors.");

        var valueExpression = call.Arguments[argumentOffset + 1];
        var unquotedValue = valueExpression is UnaryExpression { NodeType: ExpressionType.Quote } quoted
            ? quoted.Operand
            : valueExpression;
        var valueSelector = unquotedValue as LambdaExpression;
        assignments.Add(new JsonColdStoreUpdateAssignment(
            propertyName,
            valueSelector,
            valueSelector is null ? valueExpression : null));
    }

    // A Where after Skip or Take sees that page only. A query filter of the model always comes before it (AddFilters).
    private static void AddUserFilters(JsonColdStoreQueryPlanBuilder builder, Expression expression)
    {
        if (!builder.IsPaged)
        {
            AddFilters(builder, expression);
            return;
        }

        var lambda = UnquoteLambda(expression);
        builder.LaterSteps.Add(new JsonColdStoreQueryStep.Filter(
            Expression.Lambda(new EfPropertyRewriter(null).Visit(lambda.Body)!, lambda.Parameters)));
    }

    private static void AddFilters(JsonColdStoreQueryPlanBuilder builder, Expression expression)
    {
        var lambda = OverEntity(UnquoteLambda(expression), builder.EntityType);
        var body = new EfPropertyRewriter(null).Visit(lambda.Body)!;
        foreach (var filterBody in SplitConjunction(body))
            builder.Filters.Add(Expression.Lambda(filterBody, lambda.Parameters));
    }

    // GetDatabaseValues and Reload type the entity as object in their filter and projection.
    private static LambdaExpression OverEntity(LambdaExpression lambda, Type entityType)
    {
        if (lambda.Parameters is not [var parameter] || parameter.Type != typeof(object))
            return lambda;

        var entity = Expression.Parameter(entityType, parameter.Name);
        return Expression.Lambda(ReplacingExpressionVisitor.Replace(parameter, entity, lambda.Body), entity);
    }

    // DbSet.Find builds its key predicate with EF.Property<T>(entity, "Key"). A mapped CLR property
    // is read directly so the access-path chooser sees a plain member comparison. With a model (projections,
    // where GetDatabaseValues asks for every property), a shadow property is read too.
    private sealed class EfPropertyRewriter(IModel? model) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.IsGenericMethod
                && node.Method.GetGenericMethodDefinition() == EfPropertyMethod
                && node.Arguments[1] is ConstantExpression { Value: string name })
            {
                var instance = Visit(node.Arguments[0])!;
                if (typeof(IDictionary<string, object>).IsAssignableFrom(instance.Type))
                {
                    Expression value = Expression.Property(instance, "Item", Expression.Constant(name));
                    return value.Type == node.Type ? value : Expression.Convert(value, node.Type);
                }

                var property = instance.Type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (property is not null)
                {
                    Expression member = Expression.Property(instance, property);
                    return member.Type == node.Type ? member : Expression.Convert(member, node.Type);
                }

                if (model?.FindEntityType(instance.Type)?.FindProperty(name) is { } mapped && mapped.IsShadowProperty())
                {
                    return Expression.Call(
                        typeof(JsonColdStoreShadowPropertyStore),
                        nameof(JsonColdStoreShadowPropertyStore.Read),
                        [node.Type],
                        instance,
                        Expression.Constant(name));
                }
            }

            return base.VisitMethodCall(node);
        }
    }

    private static readonly MethodInfo EfPropertyMethod =
        typeof(EF).GetMethod(nameof(EF.Property))
        ?? throw new InvalidOperationException("The JSONColdStore query planner is misconfigured.");

    private static IEnumerable<Expression> SplitConjunction(Expression expression)
    {
        if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso } binary)
        {
            foreach (var left in SplitConjunction(binary.Left))
                yield return left;
            foreach (var right in SplitConjunction(binary.Right))
                yield return right;
            yield break;
        }

        yield return expression;
    }

    private static LambdaExpression UnquoteLambda(Expression expression)
    {
        if (expression is UnaryExpression { NodeType: ExpressionType.Quote } quoted)
            expression = quoted.Operand;

        return expression as LambdaExpression
            ?? throw Unsupported("The LINQ query predicate is not supported.");
    }

    // Include(x => x.Nested.Inner) names a path of navigations (an owned object and the one inside it).
    private static IReadOnlyList<string> ParseIncludeNavigationPath(Expression expression)
    {
        if (expression is not ConstantExpression)
        {
            var lambda = UnquoteLambda(expression);
            if (lambda.Parameters.Count == 1)
            {
                var names = new List<string>();
                var current = UnwrapConvert(lambda.Body);
                while (current is MemberExpression { Member: PropertyInfo property, Expression: { } inner })
                {
                    names.Insert(0, property.Name);
                    current = UnwrapConvert(inner);
                }

                if (names.Count > 0 && current == lambda.Parameters[0])
                    return names;
            }
        }

        return [ParseIncludeNavigationName(expression)];
    }

    private static string ParseIncludeNavigationName(Expression expression)
    {
        if (expression is ConstantExpression { Value: string navigationPath })
        {
            if (string.IsNullOrWhiteSpace(navigationPath) || navigationPath.Contains('.'))
                throw Unsupported("Include only supports a direct navigation path.");

            return navigationPath;
        }

        var lambda = UnquoteLambda(expression);
        if (lambda.Parameters.Count != 1)
            throw Unsupported("Include navigation selectors must use one entity parameter.");

        return TryGetPropertyName(lambda.Parameters[0], lambda.Body)
            ?? throw Unsupported("Include only supports direct navigation property selectors.");
    }

    private static string? TryGetPropertyName(
        ParameterExpression parameter,
        Expression expression)
    {
        var unwrapped = UnwrapConvert(expression);
        return unwrapped is MemberExpression
            {
                Expression: ParameterExpression memberParameter,
                Member: PropertyInfo property,
            }
            && memberParameter == parameter
                ? property.Name
                : null;
    }

    private static Expression UnwrapConvert(Expression expression)
    {
        while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
            expression = ((UnaryExpression)expression).Operand;

        return expression;
    }

    private static NotSupportedException Unsupported(string message) =>
        new("JSONColdStore EF provider support is incomplete: " + message);
}

internal sealed class JsonColdStoreQueryPlanBuilder(Type entityType)
{
    internal Type EntityType { get; private set; } = entityType;

    internal IEntityType? SharedRoot { get; init; }

    internal IEntityType? Metadata(IModel model) => SharedRoot ?? model.FindEntityType(EntityType);

    // OfType: the filters and orderings written before it now run over the derived type.
    internal void NarrowTo(Type derivedType)
    {
        EntityType = derivedType;
        for (var index = 0; index < Filters.Count; index++)
            Filters[index] = Rebind(Filters[index], derivedType);
        for (var index = 0; index < Orderings.Count; index++)
            Orderings[index] = Orderings[index] with { KeySelector = Rebind(Orderings[index].KeySelector, derivedType) };
    }

    private static LambdaExpression Rebind(LambdaExpression lambda, Type type)
    {
        var parameter = Expression.Parameter(type, lambda.Parameters[0].Name);
        return Expression.Lambda(new Replacer(lambda.Parameters[0], parameter).Visit(lambda.Body), parameter);
    }

    private sealed class Replacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    internal List<LambdaExpression> Filters { get; } = [];

    internal List<JsonColdStoreQueryOrdering> Orderings { get; } = [];

    internal Expression? Skip { get; set; }

    internal Expression? Take { get; set; }

    internal bool IsPaged => Skip is not null || Take is not null;

    internal List<JsonColdStoreQueryStep> LaterSteps { get; } = [];

    internal List<JsonColdStoreQueryStep> ProjectedSteps { get; } = [];

    // Before any Skip or Take, another OrderBy replaces the one before it, as in EF Core.
    internal void AddOrderBy(JsonColdStoreQueryOrdering ordering)
    {
        if (!IsPaged)
        {
            Orderings.Clear();
            Orderings.Add(ordering);
            return;
        }

        // Each sort is stable, so rows equal in this one keep the order of the one before, as in memory.
        LaterSteps.Add(new JsonColdStoreQueryStep.Order([ordering]));
    }

    internal bool TryAddThenBy(JsonColdStoreQueryOrdering ordering)
    {
        var orderings = !IsPaged ? Orderings
            : LaterSteps is [.., JsonColdStoreQueryStep.Order last] ? last.Orderings
            : [];
        if (orderings.Count == 0)
            return false;

        orderings.Add(ordering);
        return true;
    }

    internal LambdaExpression? Projection { get; set; }

    internal List<JsonColdStoreQueryInclude> Includes { get; } = [];

    internal List<JsonColdStoreUpdateAssignment> UpdateAssignments { get; } = [];

    internal JsonColdStoreQueryTerminal Terminal { get; set; } = JsonColdStoreQueryTerminal.Sequence;

    internal QueryTrackingBehavior? TrackingBehavior { get; set; }

    internal QuerySplittingBehavior? SplittingBehavior { get; set; }

    internal bool ExplicitScan { get; set; }

    internal bool IgnoreAllQueryFilters { get; set; }

    internal bool IgnoreAutoIncludes { get; set; }

    internal List<Expression> IgnoredFilterKeyExpressions { get; } = [];
}

internal sealed record JsonColdStoreIgnoredFilters(bool IgnoreAll, IReadOnlySet<string> Keys)
{
    internal static readonly JsonColdStoreIgnoredFilters All = new(true, new HashSet<string>());

    internal static readonly JsonColdStoreIgnoredFilters None = new(false, new HashSet<string>());
}

internal static class JsonColdStoreQueryFilterBinder
{
    // Collects the filters declared on the entity type and its base types (EF stores them on the
    // hierarchy root), drops the ignored ones and returns each body with the entity parameter
    // replaced by the given expression and every DbContext constant replaced by the current context.
    internal static IEnumerable<Expression> CreateBodies(
        QueryContext queryContext,
        Type entityClrType,
        JsonColdStoreIgnoredFilters ignoredFilters,
        Expression entity) =>
        CreateBodies(queryContext, queryContext.Context.Model.FindEntityType(entityClrType), ignoredFilters, entity);

    internal static IEnumerable<Expression> CreateBodies(
        QueryContext queryContext,
        IEntityType? entityType,
        JsonColdStoreIgnoredFilters ignoredFilters,
        Expression entity)
    {
        if (ignoredFilters.IgnoreAll)
            yield break;

        for (var type = entityType;
             type is not null;
             type = type.BaseType)
        {
            foreach (var filter in type.GetDeclaredQueryFilters())
            {
                if (filter.Key is not null && ignoredFilters.Keys.Contains(filter.Key))
                    continue;

                var lambda = filter.Expression
                    ?? throw new InvalidOperationException("The query filter has no expression.");
                yield return new Binder(lambda.Parameters[0], entity, queryContext.Context).Visit(lambda.Body)!;
            }
        }
    }

    private sealed class Binder(ParameterExpression parameter, Expression entity, DbContext context)
        : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? entity : base.VisitParameter(node);

        // EF builds the filter against the context that created the model. A read such as
        // this.TenantId, or ctx.TenantId through a captured local, is a member access whose root is a
        // DbContext-typed constant or a member chain over closure constants. Any such subexpression
        // that does not involve the entity parameter is swapped for the executing context.
        [return: NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node) =>
            node is ConstantExpression or MemberExpression
            && typeof(DbContext).IsAssignableFrom(node.Type)
            && node.Type.IsInstanceOfType(context)
            && IsParameterFree(node)
                ? Expression.Constant(context, node.Type)
                : base.Visit(node);

        private static bool IsParameterFree(Expression node)
        {
            while (node is MemberExpression { Expression: { } inner })
                node = inner;

            return node is ConstantExpression or MemberExpression { Expression: null };
        }
    }
}

internal sealed class JsonColdStoreIncludeFilterResolver(
    QueryContext queryContext,
    JsonColdStoreIgnoredFilters ignoredFilters,
    JsonColdStoreScanGate gate)
{
    private readonly Dictionary<Type, Func<object, bool>?> cache = [];

    // Of the targets whose query filter reads related records: the paths; which are being or were answered.
    private readonly Dictionary<Type, IReadOnlyList<string[]>> relatedPaths = [];
    private readonly Dictionary<Type, (HashSet<object?[]> Asked, HashSet<object?[]> Passed)> answers = [];
    private readonly HashSet<Type> preparing = [];
    private readonly HashSet<Type> readsOwned = [];

    private bool dropsEnabled;

    // The gate of the query, for what loading related records reads.
    internal JsonColdStoreScanGate Gate => gate;

    // Turns on inner-join drops when an include path crosses a required reference whose target has a
    // query filter; without such a path nothing is ever dropped and includes behave as before.
    internal bool EnableDrops(Type rootClrType, IEnumerable<JsonColdStoreQueryInclude> includes)
    {
        foreach (var include in includes)
        {
            var type = queryContext.Context.Model.FindEntityType(rootClrType);
            foreach (var name in include.NavigationPath)
            {
                if (type is null)
                    break;

                var navigation = type.FindNavigation(name);
                if (navigation is not null)
                {
                    if (navigation.IsOnDependent
                        && navigation.ForeignKey.IsRequired
                        && Find(navigation.TargetEntityType.ClrType) is not null)
                    {
                        dropsEnabled = true;
                        return true;
                    }

                    type = navigation.TargetEntityType;
                    continue;
                }

                type = type.FindSkipNavigation(name)?.TargetEntityType;
            }
        }

        return false;
    }

    internal bool IsRequiredReference(Type sourceClrType, string navigationName) =>
        dropsEnabled
        && queryContext.Context.Model.FindEntityType(sourceClrType)?.FindNavigation(navigationName)
            is { IsOnDependent: true, ForeignKey.IsRequired: true };

    // Returns the combined query filter of an include target as a predicate, or null when it has none.
    internal Func<object, bool>? Find(Type entityClrType)
    {
        if (cache.TryGetValue(entityClrType, out var cached))
            return cached;

        var paths = new HashSet<string>(StringComparer.Ordinal);
        var predicate = Build(
            queryContext.Context.Model.FindEntityType(entityClrType),
            entityClrType,
            entityClrType.Name,
            JsonColdStoreQueryGuard.ModeFor(queryContext.Context.Model, entityClrType),
            paths);
        if (paths.Count > 0)
            relatedPaths[entityClrType] = paths.Select(path => path.Split('.')).ToArray();

        cache[entityClrType] = predicate;
        return predicate;
    }

    // The query filter of a skip navigation's join record. A shared-type join is known by its name, not by
    // its CLR type, and has no navigations: everything it holds is there for the filter.
    internal Func<object, bool>? FindJoin(JsonColdStoreEntityDescriptor join) =>
        join.IsSharedType
            ? Build(
                queryContext.Context.Model.FindEntityType(join.EntityName),
                join.ClrType,
                join.EntityName,
                JsonColdStoreQueryGuard.WalkMode.Lenient,
                new HashSet<string>(StringComparer.Ordinal))
            : Find(join.ClrType);

    private Func<object, bool>? Build(
        IEntityType? entityType,
        Type entityClrType,
        string name,
        JsonColdStoreQueryGuard.WalkMode mode,
        HashSet<string> paths)
    {
        var input = Expression.Parameter(typeof(object), "o");
        var typed = Expression.Convert(input, entityClrType);
        Expression? combined = null;
        foreach (var body in JsonColdStoreQueryFilterBinder.CreateBodies(
                     queryContext,
                     entityType,
                     ignoredFilters,
                     typed))
        {
            JsonColdStoreQueryGuard.Check(
                queryContext.Context.Model,
                $"The query filter of '{name}'",
                body,
                typed,
                paths,
                mode);
            combined = combined is null ? body : Expression.AndAlso(combined, body);
        }

        if (combined is not null && entityType is not null && OwnedMemberSearch.Finds(combined, entityType))
            readsOwned.Add(entityClrType);

        Func<object, bool>? predicate = null;
        if (combined is not null)
        {
            var bound = new JsonColdStoreQueryExecutor.QueryParameterBindingVisitor(queryContext)
                .Visit(combined);
            bound = JsonColdStoreByteArrayComparison.Rewrite(bound);
            bound = JsonColdStoreOwnedNullPropagation.Rewrite(bound, queryContext.Context.Model);
            if (bound.Type == typeof(bool?))
                bound = Expression.Coalesce(bound, Expression.Constant(false));
            predicate = Expression.Lambda<Func<object, bool>>(bound, input).Compile();
        }

        return predicate;
    }

    // The filter to ask about these records of a target type, or null when it has none. A query filter that reads
    // related records can't be asked about a record that was just read: the records are read once more, their
    // related records are loaded, and the keys that pass are kept.
    internal async Task<Func<object, bool>?> PrepareAsync(
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreModelDescriptor modelDescriptor,
        Type entityClrType,
        IReadOnlyList<object> read,
        CancellationToken cancellationToken)
    {
        var filter = Find(entityClrType);
        if (filter is null)
            return null;

        // Owned objects are loaded after a record is read, so a filter on one can't be asked before that either.
        if (!relatedPaths.TryGetValue(entityClrType, out var paths))
        {
            if (!readsOwned.Contains(entityClrType))
                return filter;

            paths = [];
        }

        var descriptor = modelDescriptor.FindEntity(entityClrType);
        object?[] KeyOf(object record) =>
            descriptor.Key.Properties.Select(property => property.GetValue(record)).ToArray();
        if (!answers.TryGetValue(entityClrType, out var answer))
        {
            var comparer = new JsonColdStoreKeyValuesComparer(descriptor.Key);
            answers[entityClrType] = answer = (new(comparer), new(comparer));
        }

        if (!preparing.Add(entityClrType))
        {
            throw new NotSupportedException(
                "JSONColdStore EF provider support is incomplete: the query filter of "
                + $"'{entityClrType.Name}' reads related records whose query filter reads it again.");
        }

        // Copies of their own: the related records are loaded into what the filter is asked about, not into what
        // the query returns.
        var records = new List<object>();
        foreach (var key in read.Select(KeyOf))
        {
            if (!answer.Asked.Add(key))
                continue;

            var record = await entityStore.ReadEntityAsync(
                    descriptor,
                    key.Length == 1 ? key[0]! : key,
                    cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
                records.Add(record);
        }

        await JsonColdStoreOwnedLoader.LoadAsync(entityStore, modelDescriptor, descriptor, records, gate, cancellationToken)
            .ConfigureAwait(false);
        _ = EnableDrops(entityClrType, paths.Select(path => new JsonColdStoreQueryInclude(path)));
        var dropped = new HashSet<object>(ReferenceEqualityComparer.Instance);
        await JsonColdStoreQueryExecutor.LoadRelatedAsync(
                entityStore,
                modelDescriptor,
                queryContext,
                this,
                records,
                paths,
                dropped,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var record in records.Where(record => !dropped.Contains(record) && filter(record)))
            answer.Passed.Add(KeyOf(record));
        preparing.Remove(entityClrType);
        return related => answer.Passed.Contains(KeyOf(related));
    }

    // Whether a filter reads a member with the name of an owned navigation of its type.
    private sealed class OwnedMemberSearch(HashSet<string> owned) : ExpressionVisitor
    {
        private bool found;

        internal static bool Finds(Expression filter, IEntityType entityType)
        {
            var search = new OwnedMemberSearch(entityType.GetDerivedTypesInclusive()
                .SelectMany(type => type.GetNavigations())
                .Where(navigation => navigation.TargetEntityType.IsOwned())
                .Select(navigation => navigation.Name)
                .ToHashSet(StringComparer.Ordinal));
            search.Visit(filter);
            return search.found;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            found |= owned.Contains(node.Member.Name);
            return base.VisitMember(node);
        }
    }
}

internal sealed class JsonColdStoreKeyValuesComparer(JsonColdStoreKeyDescriptor key) : IEqualityComparer<object?[]>
{
    public bool Equals(object?[]? left, object?[]? right) =>
        left is not null && right is not null && key.KeysEqual(left, right);

    public int GetHashCode(object?[] values) => key.KeyHash(values);
}

internal sealed record JsonColdStoreQueryOrdering(LambdaExpression KeySelector, bool Descending);

/// <summary>One operator of a query that works on what the operators before it leave.</summary>
internal abstract record JsonColdStoreQueryStep
{
    // Navigation paths that a filter or ordering reads.
    internal HashSet<string> RelatedPaths { get; } = new(StringComparer.Ordinal);

    internal sealed record Filter(LambdaExpression Predicate) : JsonColdStoreQueryStep;

    internal sealed record Order(List<JsonColdStoreQueryOrdering> Orderings) : JsonColdStoreQueryStep;

    internal sealed record Skip(Expression Count) : JsonColdStoreQueryStep;

    internal sealed record Take(Expression Count) : JsonColdStoreQueryStep;

    internal sealed record Distinct : JsonColdStoreQueryStep;
}

internal sealed record JsonColdStoreQueryInclude(IReadOnlyList<string> NavigationPath)
{
    internal static JsonColdStoreQueryInclude Create(string navigationName) =>
        new([navigationName]);

    internal JsonColdStoreQueryInclude Append(string navigationName) =>
        new([.. NavigationPath, navigationName]);
}

internal sealed record JsonColdStoreMaterializedEntity(
    JsonColdStoreEntityDescriptor Descriptor,
    object Entity,
    bool IsJoinRecord = false);

internal sealed record JsonColdStoreQuerySeek(string PropertyName, object? Value);

internal sealed record JsonColdStoreQueryRange(
    string PropertyName,
    object? Value,
    ExpressionType OperatorType);

internal sealed record JsonColdStoreQueryRangeCandidate(
    string PropertyName,
    IReadOnlyList<JsonColdStoreRangeConstraint> Constraints);

internal sealed record JsonColdStoreQueryContains(
    string PropertyName,
    IReadOnlyList<object?> Values,
    bool OwnEquality = false);

internal sealed record JsonColdStoreUpdateAssignment(
    string PropertyName,
    LambdaExpression? ValueSelector,
    Expression? ValueExpression);

internal enum JsonColdStoreQueryTerminal
{
    Sequence,
    First,
    FirstOrDefault,
    Single,
    SingleOrDefault,
    Count,
    LongCount,
    Any,
}
