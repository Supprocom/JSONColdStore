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

    // Tracking comes after the read, so that a read repeated because a save ran beside it leaves nothing tracked.
    private static async Task<List<TEntity>> ExecuteSequenceAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var read = await JsonColdStoreDatabaseSession.ReadBesideWritersAsync(
                options,
                token => ReadSequenceAsync<TEntity>(options, queryContext, plan, token),
                cancellationToken,
                JsonColdStoreModelDescriptor.Create(queryContext.Context))
            .ConfigureAwait(false);
        var filtered = read.Results;
        if (read.TrackedDescriptor is { } trackedDescriptor)
        {
            foreach (var includedEntity in read.IncludedEntities.Where(included => !included.IsJoinRecord))
                _ = TrackEntityResult(queryContext, includedEntity.Descriptor, includedEntity.Entity);

            filtered = TrackEntityResults(queryContext, trackedDescriptor, filtered);
            TrackJoinRecords(queryContext, read.IncludedEntities.Where(included => included.IsJoinRecord));
        }

        return filtered;
    }

    private static async Task<(
            List<TEntity> Results,
            List<JsonColdStoreMaterializedEntity> IncludedEntities,
            JsonColdStoreEntityDescriptor? TrackedDescriptor)> ReadSequenceAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                options,
                acquireWriterLock: false,
                cancellationToken)
            .ConfigureAwait(false);
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(queryContext.Context);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        var entityDescriptor = modelDescriptor.FindEntity(typeof(TEntity));
        if (ShouldLoadIncludes(entityDescriptor, plan))
        {
            new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters)
                .CheckJoinFilters(typeof(TEntity), plan.Includes);
        }

        var candidates = await ReadCandidatesAsync<TEntity>(
                options,
                queryContext,
                entityStore,
                entityDescriptor,
                plan,
                cancellationToken)
            .ConfigureAwait(false);
        var trackEntityResults = ShouldTrackEntityResults(queryContext, entityDescriptor, plan);
        var loadIncludes = ShouldLoadIncludes(entityDescriptor, plan);
        if (loadIncludes && plan.Filters.Any(ContainsAnyOperator))
        {
            _ = await LoadIncludesAsync(
                    entityStore,
                    modelDescriptor,
                    entityDescriptor,
                    queryContext,
                    plan,
                    candidates,
                    resolveTrackedEntities: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var predicates = plan.Filters
            .Select(filter => CreatePredicate<TEntity>(queryContext, filter))
            .ToArray();
        var filtered = candidates
            .Where(entity => predicates.All(predicate => predicate(entity)))
            .ToList();

        // A required reference is an inner join in EF: an entity whose required principal is rejected
        // by a filter (or missing) leaves the results. The drops are found by a trial include load
        // and applied before ordering and paging so Skip and Take count only the surviving rows.
        if (loadIncludes
            && new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters)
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

        ApplyOrdering(filtered, queryContext, plan);
        ApplyPaging(filtered, queryContext, plan);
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
        return (filtered, includedEntities, trackEntityResults ? entityDescriptor : null);
    }

    private static bool ContainsAnyOperator(LambdaExpression filter)
    {
        var visitor = new AnyMethodVisitor();
        visitor.Visit(filter.Body);
        return visitor.Found;
    }

    private sealed class AnyMethodVisitor : ExpressionVisitor
    {
        internal bool Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (string.Equals(node.Method.Name, nameof(Enumerable.Any), StringComparison.Ordinal))
                Found = true;

            return base.VisitMethodCall(node);
        }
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

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                options,
                acquireWriterLock: true,
                cancellationToken,
                legacyFolders: JsonColdStoreLegacyRecordStore.GetLegacyFolderNames(
                    JsonColdStoreModelDescriptor.Create(queryContext.Context)),
                model: JsonColdStoreModelDescriptor.Create(queryContext.Context))
            .ConfigureAwait(false);
        var modelDescriptor = JsonColdStoreModelDescriptor.Create(queryContext.Context);
        var entityStore = new JsonColdStoreEntityRecordStore(session, modelDescriptor);
        var entityDescriptor = modelDescriptor.FindEntity(typeof(TEntity));
        var candidates = await ReadCandidatesAsync<TEntity>(
                options,
                queryContext,
                entityStore,
                entityDescriptor,
                plan,
                cancellationToken)
            .ConfigureAwait(false);
        var predicates = plan.Filters
            .Select(filter => CreatePredicate<TEntity>(queryContext, filter))
            .ToArray();
        var matched = candidates
            .Where(entity => predicates.All(predicate => predicate(entity)))
            .ToList();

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

        await JsonColdStoreConcurrencyTokens.RenewAsync(session.Options, matched, entityDescriptor, cancellationToken)
            .ConfigureAwait(false);

        var updatedRecordIds = matched
            .Select(entity => entityDescriptor.CreateRecordIdFromEntity(entity))
            .ToHashSet(StringComparer.Ordinal);
        await ValidateExecuteUpdateUniqueIndexesAsync(
                entityStore,
                entityDescriptor,
                matched,
                updatedRecordIds,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var entity in matched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await entityStore.WriteEntityAsync(
                    entity,
                    entityDescriptor,
                    updatedRecordIds,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await entityStore.CommitAsync(cancellationToken).ConfigureAwait(false);
        JsonColdStoreRecoveryLog.ReportUnfinished(
            session,
            queryContext.Context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
        return matched.Count;
    }

    private static object? CreateSequenceResult<TEntity, TResult>(
        List<TEntity> results,
        QueryContext queryContext,
        JsonColdStoreQueryPlan plan)
        where TEntity : class
    {
        var elementType = TryGetSequenceElementType(typeof(TResult))
            ?? throw Unsupported("The LINQ sequence result shape is not supported.");

        return CreateSequenceListMethod
            .MakeGenericMethod(typeof(TEntity), elementType)
            .Invoke(null, [results, queryContext, plan]);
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

        var projector = CreateProjection<TEntity, TElement>(queryContext, plan.Projection);
        var projected = results.Select(projector).ToList();
        return plan.Distinct ? projected.Distinct().ToList() : projected;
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
            return plan.Terminal switch
            {
                JsonColdStoreQueryTerminal.Count => results.Count,
                JsonColdStoreQueryTerminal.LongCount => (long)results.Count,
                JsonColdStoreQueryTerminal.Any => results.Count > 0,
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
        if (entityDescriptor.IsSharedType || plan.Projection is not null)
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

        var filterResolver = new JsonColdStoreIncludeFilterResolver(queryContext, plan.IgnoredFilters);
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
        var referenceNavigation = sourceDescriptor.FindReferenceNavigation(navigationName);
        if (referenceNavigation is not null)
        {
            var targetDescriptor = modelDescriptor.FindEntity(referenceNavigation.TargetClrType);
            var required = filterResolver.IsRequiredReference(sourceDescriptor.ClrType, navigationName);
            var related = await LoadReferenceIncludeAsync(
                    entityStore,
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
                deeperDropped);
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
        HashSet<object> deeperDropped)
    {
        if (deeperDropped.Count == 0)
            return;

        foreach (var source in sourceEntities)
        {
            if (KeepsNavigations(queryContext, source, resolveTrackedEntities))
                continue;

            var collection = collectionProperty.GetValue(source);
            if (collection is IList list)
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

        var targetFilter = filterResolver.Find(navigation.TargetClrType);
        var relatedEntities = new List<object>();
        var relatedByRecordId = new Dictionary<string, object>(StringComparer.Ordinal);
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
                if (!keeps)
                    navigation.SetValue(entity, null);
                continue;
            }

            var targetRecordId = targetDescriptor.CreateRecordId(targetKeyValue);
            if (!relatedByRecordId.TryGetValue(targetRecordId, out var related))
            {
                related = await entityStore.ReadEntityAsync(
                        targetDescriptor,
                        targetKeyValue,
                        cancellationToken)
                    .ConfigureAwait(false);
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

        var targetFilter = filterResolver.Find(navigation.TargetClrType);
        var relatedBySourceRecordId = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        // Tracked children that the context has given another principal than the stored one.
        var moved = new HashSet<object>(ReferenceEqualityComparer.Instance);
        await foreach (var targetEntity in entityStore.ScanEntitiesAsync(
                           targetDescriptor,
                           cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (targetFilter is not null && !targetFilter(targetEntity))
                continue;

            var sourceKeyValue = navigation.CreateSourceKeyValue(targetDescriptor, targetEntity);
            if (sourceKeyValue is null)
                continue;

            var sourceRecordId = sourceDescriptor.CreateRecordId(sourceKeyValue);
            var related = targetEntity;
            if (resolveTrackedEntities
                && FindTrackedEntity(queryContext, targetDescriptor, targetEntity) is { } tracked)
            {
                related = tracked;
                var currentKeyValue = navigation.CreateSourceKeyValueFrom(
                    propertyName => queryContext.Context.Entry(tracked).Property(propertyName).CurrentValue);
                if (currentKeyValue is null
                    || !string.Equals(
                        sourceDescriptor.CreateRecordId(currentKeyValue),
                        sourceRecordId,
                        StringComparison.Ordinal))
                {
                    moved.Add(tracked);
                }
            }

            if (!relatedBySourceRecordId.TryGetValue(sourceRecordId, out var sourceRelatedEntities))
            {
                sourceRelatedEntities = [];
                relatedBySourceRecordId.Add(sourceRecordId, sourceRelatedEntities);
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

            var sourceRecordId = sourceDescriptor.CreateRecordId(sourceKeyValue);
            if (!relatedBySourceRecordId.TryGetValue(sourceRecordId, out var sourceRelatedEntities))
                sourceRelatedEntities = [];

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

        var targetFilter = filterResolver.Find(navigation.TargetClrType);
        var joinFilter = filterResolver.FindJoin(joinDescriptor);
        var joinEntities = new List<object>();
        await foreach (var joinEntity in entityStore.ScanEntitiesAsync(joinDescriptor, cancellationToken))
        {
            if (joinFilter is null || joinFilter(joinEntity))
                joinEntities.Add(joinEntity);
        }

        var allRelatedEntities = new List<object>();
        var targetEntitiesByRecordId = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var sourceEntity in sourceEntities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceKeyValues = navigation.CreateSourceKeyValues(sourceDescriptor, sourceEntity);
            var keeps = KeepsNavigations(queryContext, sourceEntity, resolveTrackedEntities);
            var sourceRelatedEntities = new List<object>();
            var seenTargetRecordIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var joinEntity in joinEntities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!navigation.JoinEntityMatchesSource(joinDescriptor, joinEntity, sourceKeyValues))
                    continue;

                var targetKeyValue = navigation.CreateTargetKeyValue(joinDescriptor, joinEntity);
                if (targetKeyValue is null)
                    continue;

                var targetRecordId = targetDescriptor.CreateRecordId(targetKeyValue);
                if (!seenTargetRecordIds.Add(targetRecordId))
                    continue;

                if (!targetEntitiesByRecordId.TryGetValue(targetRecordId, out var related))
                {
                    related = await entityStore.ReadEntityAsync(
                            targetDescriptor,
                            targetKeyValue,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (related is null)
                        continue;
                    if (targetFilter is not null && !targetFilter(related))
                    {
                        // Remember the rejection so later join rows skip the re-read.
                        targetEntitiesByRecordId[targetRecordId] = RejectedByFilter;
                        continue;
                    }

                    if (resolveTrackedEntities)
                        related = FindTrackedEntity(queryContext, targetDescriptor, related) ?? related;
                    targetEntitiesByRecordId[targetRecordId] = related;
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
            tracked.Add((TEntity)TrackEntityResult(queryContext, entityDescriptor, entity));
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
        object entity)
    {
        var existing = FindTrackedEntity(queryContext, entityDescriptor, entity);
        if (existing is not null)
            return existing;

        var entry = queryContext.Context.Entry(entity);
        entry.State = EntityState.Unchanged;
        JsonColdStoreShadowPropertyStore.ApplyTo(queryContext.Context, entity, entityDescriptor);
        entry.State = EntityState.Unchanged;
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
        foreach (var keyProperty in entityDescriptor.Key.Properties)
        {
            if (!Equals(keyProperty.GetValue(left), keyProperty.GetValue(right)))
                return false;
        }

        return true;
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
        where TEntity : class
    {
        IOrderedEnumerable<TEntity>? ordered = null;
        foreach (var ordering in plan.Orderings)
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
        LambdaExpression projection)
        where TEntity : class =>
        CompileLambda<TEntity, TElement>(queryContext, projection);

    private static Func<TEntity, TResult> CompileLambda<TEntity, TResult>(
        QueryContext queryContext,
        LambdaExpression expression)
        where TEntity : class
    {
        if (expression.Parameters.Count != 1)
            throw Unsupported("Only single-input LINQ lambdas are supported.");

        var body = new QueryParameterBindingVisitor(queryContext).Visit(expression.Body)
            ?? throw Unsupported("The LINQ expression body is not supported.");
        body = RewriteComparisons(queryContext, body);
        if (body.Type != typeof(TResult))
            body = Expression.Convert(body, typeof(TResult));

        var lambda = Expression.Lambda<Func<TEntity, TResult>>(
            body,
            (ParameterExpression)expression.Parameters[0]);
        return lambda.Compile();
    }

    internal static Expression RewriteComparisons(QueryContext queryContext, Expression expression) =>
        JsonColdStoreOwnTypeComparison.Rewrite(
            JsonColdStoreByteArrayComparison.Rewrite(expression),
            queryContext.Context.Model);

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
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<TEntity> entities,
        IReadOnlySet<string> updatedRecordIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var pendingUniqueKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recordId = descriptor.CreateRecordIdFromEntity(entity);
            foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
            {
                var pendingKey = string.Join(
                    '\u001F',
                    descriptor.EntityName,
                    index.StorageName,
                    index.CreateIndexKeyFromEntity(entity));
                if (pendingUniqueKeys.TryGetValue(pendingKey, out var existingRecordId)
                    && !string.Equals(existingRecordId, recordId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore unique index '{index.StorageName}' for entity "
                        + $"'{descriptor.EntityName}' contains a duplicate value inside the current ExecuteUpdate batch.");
                }

                pendingUniqueKeys[pendingKey] = recordId;
            }
        }

        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await entityStore.ValidateUniqueIndexesAsync(
                    entity,
                    descriptor,
                    updatedRecordIds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<List<TEntity>> ReadCandidatesAsync<TEntity>(
        JsonColdStoreOptions options,
        QueryContext queryContext,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var seek = plan.Filters
            .Select(filter => TryCreateSeek(queryContext, filter))
            .FirstOrDefault(candidate => candidate is not null && CanUseSeek(entityDescriptor, candidate));

        if (seek is not null)
        {
            if (IsSinglePropertyKeySeek(entityDescriptor, seek))
            {
                var keyLookup = JsonColdStoreIndexLookup.ForKey(
                    FindPropertyType(entityDescriptor, seek.PropertyName),
                    seek.Value)!;
                if (keyLookup.Kind == JsonColdStoreLookupKind.None)
                    return [];

                var entity = await entityStore.ReadEntityAsync<TEntity>(
                        keyLookup.Value!,
                        cancellationToken)
                    .ConfigureAwait(false);
                return entity is null ? [] : [entity];
            }

            var lookup = JsonColdStoreIndexLookup.ForIndex(
                FindPropertyType(entityDescriptor, seek.PropertyName),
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

        // The text of some key values isn't reliable (decimal 1.0 and 1.00, a type of one's own). The record that the
        // text names is taken if it has the key; otherwise the records are read and the filter decides.
        var keyFilter = plan.Filters.FirstOrDefault(filter =>
            TryCreateSeek(queryContext, filter) is { Value: not null } candidate
            && IsSinglePropertyKeySeek(entityDescriptor, candidate));
        if (keyFilter is not null)
        {
            var keyValue = TryCreateSeek(queryContext, keyFilter)!.Value!;
            if (!string.IsNullOrWhiteSpace(Convert.ToString(keyValue, CultureInfo.InvariantCulture)))
            {
                var named = await entityStore.ReadEntityAsync<TEntity>(keyValue, cancellationToken)
                    .ConfigureAwait(false);
                if (named is not null && CreatePredicate<TEntity>(queryContext, keyFilter)(named))
                    return [named];
            }
        }

        var contains = plan.Filters
            .Select(filter => TryCreateContains(queryContext, filter))
            .FirstOrDefault(candidate => candidate is not null && CanUseContains(entityDescriptor, candidate));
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

        var range = TryCreateRangeCandidate(queryContext, entityDescriptor, plan);
        if (range is not null)
        {
            var indexed = await entityStore.ReadEntitiesByIndexedRangeAsync<TEntity>(
                    range.PropertyName,
                    range.Constraints,
                    cancellationToken)
                .ConfigureAwait(false);
            return indexed.ToList();
        }

        var boundedScanLimit = TryCreateUnorderedPureScanLimit(queryContext, plan);
        if (boundedScanLimit is not null)
        {
            var boundedResults = new List<TEntity>();
            if (boundedScanLimit.Value <= 0)
                return boundedResults;

            await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(cancellationToken))
            {
                boundedResults.Add(entity);
                if (boundedResults.Count >= boundedScanLimit.Value)
                    break;
            }

            return boundedResults;
        }

        // A search by key is never refused for the kind of its value.
        var searchesByKey = keyFilter is not null
            || plan.Filters.Any(filter =>
                TryCreateContains(queryContext, filter) is { } candidate
                && IsSinglePropertyKeyContains(entityDescriptor, candidate));
        if (!searchesByKey && !CanExecuteFullScan(options, plan))
        {
            throw Unsupported(
                "LINQ query execution would require a full scan. Declare a single-property index, "
                + "query by primary key, call AsJsonColdStoreExplicitScan with AllowExplicitScans, "
                + "or allow silent scans for small stores.");
        }

        var results = new List<TEntity>();
        await foreach (var entity in entityStore.ScanEntitiesAsync<TEntity>(cancellationToken))
            results.Add(entity);

        return results;
    }

    private static bool CanExecuteFullScan(
        JsonColdStoreOptions options,
        JsonColdStoreQueryPlan plan) =>
        options.FullScanPolicy == JsonColdStoreScanPolicy.AllowSilentScans
        || (options.FullScanPolicy == JsonColdStoreScanPolicy.AllowExplicitScans && plan.ExplicitScan);

    private static int? TryCreateUnorderedPureSeekLimit(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan,
        JsonColdStoreQuerySeek seek,
        JsonColdStoreLookup lookup)
    {
        if (plan.Orderings.Count > 0 || plan.Skip is not null || IncludeMayDropRoots(queryContext, plan))
            return null;

        // Stopping early is only right where every record the text finds is a record the filter accepts.
        if (lookup.Kind != JsonColdStoreLookupKind.Key || !lookup.ExactText)
            return null;

        if (!HasOnlyEquivalentSeekFilter(queryContext, entityDescriptor, plan, seek, lookup))
            return null;

        var take = plan.Take is null
            ? (int?)null
            : EvaluateNonNegativeInt(queryContext, plan.Take, "Take");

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
            || IncludeMayDropRoots(queryContext, plan))
        {
            return null;
        }

        var take = plan.Take is null
            ? (int?)null
            : EvaluateNonNegativeInt(queryContext, plan.Take, "Take");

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

        var filterLookup = JsonColdStoreIndexLookup.ForIndex(
            FindPropertyType(entityDescriptor, seek.PropertyName),
            filterSeek.Value);
        return filterLookup.Kind == JsonColdStoreLookupKind.Key
            && filterLookup.ExactText
            && Equals(filterLookup.Value, lookup.Value);
    }

    private static JsonColdStoreQueryRangeCandidate? TryCreateRangeCandidate(
        QueryContext queryContext,
        JsonColdStoreEntityDescriptor entityDescriptor,
        JsonColdStoreQueryPlan plan)
    {
        var indexedRanges = plan.Filters
            .Select(filter => TryCreateRange(queryContext, filter))
            .Where(range => range is not null && CanUseIndexedRange(entityDescriptor, range))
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
        where TEntity : class =>
        CompileLambda<TEntity, bool>(queryContext, filter);

    private static Type FindPropertyType(JsonColdStoreEntityDescriptor descriptor, string propertyName) =>
        descriptor.FindProperty(propertyName).ClrType;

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
        var propertyType = FindPropertyType(entityDescriptor, contains.PropertyName);
        if (IsSinglePropertyKeyContains(entityDescriptor, contains))
        {
            foreach (var value in contains.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (value is null)
                    continue;

                var keyLookup = JsonColdStoreIndexLookup.ForKey(propertyType, value)!;
                if (keyLookup.Kind == JsonColdStoreLookupKind.None)
                    continue;

                var entity = await entityStore.ReadEntityAsync<TEntity>(
                        keyLookup.Value!,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (entity is null)
                    continue;

                var recordId = entityDescriptor.CreateRecordIdFromEntity(entity);
                if (seenRecordIds.Add(recordId))
                    results.Add(entity);
            }

            return results;
        }

        var lookups = contains.Values
            .Select(value => JsonColdStoreIndexLookup.ForIndex(propertyType, value))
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
                var recordId = entityDescriptor.CreateRecordIdFromEntity(entity);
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
            return JsonColdStoreIndexLookup.ForKey(FindPropertyType(descriptor, seek.PropertyName), seek.Value) is not null;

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
            var keyType = FindPropertyType(descriptor, contains.PropertyName);
            return !contains.OwnEquality && contains.Values.All(value =>
                value is null || JsonColdStoreIndexLookup.ForKey(keyType, value) is not null);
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
        var propertyName = TryGetFilterPropertyName(parameter, memberExpression)
            ?? JsonColdStoreQueryNormalizer.TryGetShadowPropertyName(UnwrapLosslessConvert(memberExpression), parameter);
        if (propertyName is null || ReadsParameter(valueExpression, parameter))
            return null;

        return new JsonColdStoreQuerySeek(propertyName, Evaluate(queryContext, valueExpression));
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
        if (propertyName is null || ReadsParameter(collectionExpression, filter.Parameters[0]))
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
            || ReadsParameter(valueExpression, parameter))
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

    // A comparison of two properties of the same record has no value to look up.
    private static bool ReadsParameter(Expression expression, ParameterExpression parameter)
    {
        var finder = new ParameterFinder(parameter);
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class ParameterFinder(ParameterExpression parameter) : ExpressionVisitor
    {
        internal bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == parameter;
            return node;
        }
    }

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
    bool Distinct,
    IReadOnlyList<JsonColdStoreUpdateAssignment> UpdateAssignments,
    JsonColdStoreQueryTerminal Terminal,
    QueryTrackingBehavior? TrackingBehavior,
    QuerySplittingBehavior? SplittingBehavior,
    bool ExplicitScan,
    JsonColdStoreIgnoredFilters IgnoredFilters)
{
    private static readonly MethodInfo ExplicitScanMethod =
        typeof(JsonColdStoreQueryableExtensions)
            .GetMethod(nameof(JsonColdStoreQueryableExtensions.AsJsonColdStoreExplicitScan))
        ?? throw new InvalidOperationException("The JSONColdStore query planner is misconfigured.");

    internal static JsonColdStoreQueryPlan Create(Expression query, QueryContext queryContext)
    {
        var builder = Parse(query);
        var ignoredFilters = ResolveIgnoredFilters(queryContext, builder);
        AddModelQueryFilters(builder, queryContext, ignoredFilters);
        // EntityEntry.GetDatabaseValues and Reload ask for every property with EF.Property in a projection.
        if (builder.Projection is { } written)
        {
            var projection = OverEntity(written, builder.EntityType);
            builder.Projection = Expression.Lambda(
                projection.Type,
                JsonColdStoreQueryNormalizer.Normalize(projection.Body, queryContext.Context.Model),
                projection.Parameters);
        }

        return new JsonColdStoreQueryPlan(
            builder.EntityType,
            builder.Filters,
            builder.Orderings,
            builder.Skip,
            builder.Take,
            builder.Projection,
            builder.Includes,
            builder.Distinct,
            builder.UpdateAssignments,
            builder.Terminal,
            builder.TrackingBehavior,
            builder.SplittingBehavior,
            builder.ExplicitScan,
            ignoredFilters);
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
                     builder.EntityType,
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
            return new JsonColdStoreQueryPlanBuilder(root.EntityType.ClrType, root.EntityType.Model);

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

            case nameof(Queryable.Where):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is not null)
                    throw Unsupported("Filtering after projection is not supported.");
                if (builder.Skip is not null || builder.Take is not null)
                    throw Unsupported("Filtering after paging is not supported.");

                AddFilters(builder, call.Arguments[1]);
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
                if (builder.Skip is not null || builder.Take is not null)
                    throw Unsupported("Ordering after paging is not supported.");

                // Another OrderBy replaces the one before it, as in EF Core; only ThenBy adds to it.
                if (methodName is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                    builder.Orderings.Clear();

                builder.Orderings.Add(new JsonColdStoreQueryOrdering(
                    UnquoteLambda(call.Arguments[1]),
                    methodName is nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenByDescending)));
                return builder;
            }

            case nameof(Queryable.Skip):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Skip is not null)
                    throw Unsupported("Only one Skip operator is supported.");
                if (builder.Take is not null)
                    throw Unsupported("Skipping after Take is not supported.");

                builder.Skip = call.Arguments[1];
                return builder;
            }

            case nameof(Queryable.Take):
            {
                var builder = Parse(call.Arguments[0]);
                if (builder.Take is not null)
                    throw Unsupported("Only one Take operator is supported.");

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

                var navigationName = ParseIncludeNavigationName(call.Arguments[1]);
                if (!builder.Includes.Any(include =>
                        include.NavigationPath.Count == 1
                        && string.Equals(include.NavigationPath[0], navigationName, StringComparison.Ordinal)))
                {
                    builder.Includes.Add(JsonColdStoreQueryInclude.Create(navigationName));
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

                var navigationName = ParseIncludeNavigationName(call.Arguments[1]);
                var previous = builder.Includes[^1];
                builder.Includes[^1] = previous.Append(navigationName);
                return builder;
            }

            case nameof(Queryable.Distinct):
            {
                if (call.Arguments.Count != 1)
                    throw Unsupported("Distinct with a custom comparer is not supported.");

                var builder = Parse(call.Arguments[0]);
                if (builder.Projection is null)
                    throw Unsupported("Distinct is only supported after projection.");
                if (builder.Distinct)
                    throw Unsupported("Only one Distinct operator is supported.");

                builder.Distinct = true;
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
                if (builder.Distinct
                    && methodName is nameof(Queryable.Count) or nameof(Queryable.LongCount))
                {
                    throw Unsupported("Count after Distinct is not supported.");
                }

                if (call.Arguments.Count == 2)
                {
                    if (builder.Projection is not null)
                        throw Unsupported("Predicate terminals after projection are not supported.");
                    if (builder.Skip is not null || builder.Take is not null)
                        throw Unsupported("Predicate filtering after paging is not supported.");

                    AddFilters(builder, call.Arguments[1]);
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
                if (builder.Skip is not null || builder.Take is not null)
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

    private static void AddFilters(JsonColdStoreQueryPlanBuilder builder, Expression expression)
    {
        var lambda = OverEntity(UnquoteLambda(expression), builder.EntityType);
        var body = JsonColdStoreQueryNormalizer.Normalize(lambda.Body, builder.Model);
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

internal sealed class JsonColdStoreQueryPlanBuilder(Type entityType, IModel model)
{
    internal IModel Model { get; } = model;

    internal Type EntityType { get; } = entityType;

    internal List<LambdaExpression> Filters { get; } = [];

    internal List<JsonColdStoreQueryOrdering> Orderings { get; } = [];

    internal Expression? Skip { get; set; }

    internal Expression? Take { get; set; }

    internal LambdaExpression? Projection { get; set; }

    internal List<JsonColdStoreQueryInclude> Includes { get; } = [];

    internal bool Distinct { get; set; }

    internal List<JsonColdStoreUpdateAssignment> UpdateAssignments { get; } = [];

    internal JsonColdStoreQueryTerminal Terminal { get; set; } = JsonColdStoreQueryTerminal.Sequence;

    internal QueryTrackingBehavior? TrackingBehavior { get; set; }

    internal QuerySplittingBehavior? SplittingBehavior { get; set; }

    internal bool ExplicitScan { get; set; }

    internal bool IgnoreAllQueryFilters { get; set; }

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
                // A shared-type join record is a dictionary without navigations: all it holds is stored.
                if (type.IsPropertyBag)
                    new SharedJoinCheck(lambda.Parameters[0], type).Visit(lambda.Body);
                else
                    new StoredPropertyCheck(lambda.Parameters[0], type).Visit(lambda.Body);
                var body = new Binder(lambda.Parameters[0], entity, queryContext.Context).Visit(lambda.Body)!;
                yield return JsonColdStoreQueryNormalizer.Normalize(body, queryContext.Context.Model);
            }
        }
    }

    // A filter runs over one stored record. Related records and other members that aren't stored with it are
    // empty there, and a filter that reads them could let a record through, so such a filter is refused. The
    // entity may only appear where it is plain what is read: a stored property, a check for null or its type.
    private sealed class StoredPropertyCheck(ParameterExpression parameter, IEntityType entityType)
        : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (!IsEntity(node.Expression))
                return base.VisitMember(node);

            CheckStored(node.Member.Name);
            return node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!JsonColdStoreQueryNormalizer.IsEfProperty(node) || !IsEntity(node.Arguments[0]))
                return base.VisitMethodCall(node);

            if (node.Arguments[1] is not ConstantExpression { Value: string name })
                throw Refused("reads a property whose name is not written in the filter");

            CheckStored(name);
            return node;
        }

        protected override Expression VisitBinary(BinaryExpression node) =>
            node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
            && node.Method is null
            && ((IsEntity(node.Left) && IsNull(node.Right)) || (IsNull(node.Left) && IsEntity(node.Right)))
                ? node
                : base.VisitBinary(node);

        protected override Expression VisitTypeBinary(TypeBinaryExpression node) =>
            IsEntity(node.Expression) ? node : base.VisitTypeBinary(node);

        // Every other use hands the whole entity on, for example to a method, which may read anything of it.
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter
                ? throw Refused("uses the whole record, for example as the argument of a method")
                : base.VisitParameter(node);

        private bool IsEntity(Expression? expression) => WithoutConversions(expression) == parameter;

        private static bool IsNull(Expression expression) =>
            WithoutConversions(expression) is ConstantExpression { Value: null };

        private static Expression? WithoutConversions(Expression? expression)
        {
            while (expression is UnaryExpression
                {
                    NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs,
                } converted)
            {
                expression = converted.Operand;
            }

            return expression;
        }

        private void CheckStored(string name)
        {
            if (JsonColdStoreQueryNormalizer.FindMappedProperty(entityType, name) is null)
                throw Refused($"reads '{name}', which is not a stored property of the record");
        }

        private NotSupportedException Refused(string what) =>
            new("JSONColdStore EF provider support is incomplete: "
                + $"The query filter of '{entityType.DisplayName()}' {what}. "
                + "A query filter can only read stored properties of its own entity.");
    }

    // EF.Property has no member to read on a dictionary, so it would fail when the filter runs.
    private sealed class SharedJoinCheck(ParameterExpression parameter, IEntityType entityType)
        : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!JsonColdStoreQueryNormalizer.IsEfProperty(node))
                return base.VisitMethodCall(node);

            var record = node.Arguments[0];
            while (record is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } converted)
                record = converted.Operand;

            if (record != parameter)
                return base.VisitMethodCall(node);

            var name = node.Arguments[1] is ConstantExpression { Value: string written } ? written : "Name";
            throw new NotSupportedException(
                "JSONColdStore EF provider support is incomplete: "
                + $"The query filter of '{entityType.DisplayName()}' reads '{name}' with EF.Property, which is "
                + $"not supported for a Dictionary join. Write j[\"{name}\"] instead.");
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
    JsonColdStoreIgnoredFilters ignoredFilters)
{
    private readonly Dictionary<Type, Func<object, bool>?> cache = [];

    private bool dropsEnabled;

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

    // A Dictionary join's filter that can't be evaluated is refused before anything is read.
    internal void CheckJoinFilters(Type rootClrType, IEnumerable<JsonColdStoreQueryInclude> includes)
    {
        foreach (var include in includes)
        {
            var type = queryContext.Context.Model.FindEntityType(rootClrType);
            foreach (var name in include.NavigationPath)
            {
                if (type is null)
                    break;

                if (type.FindNavigation(name) is { } navigation)
                {
                    type = navigation.TargetEntityType;
                    continue;
                }

                var skip = type.FindSkipNavigation(name);
                if (skip?.JoinEntityType is { IsPropertyBag: true } join)
                {
                    _ = JsonColdStoreQueryFilterBinder.CreateBodies(
                            queryContext,
                            join,
                            ignoredFilters,
                            Expression.Parameter(join.ClrType))
                        .Count();
                }

                type = skip?.TargetEntityType;
            }
        }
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

        var predicate = Build(queryContext.Context.Model.FindEntityType(entityClrType), entityClrType);
        cache[entityClrType] = predicate;
        return predicate;
    }

    // The query filter of a skip navigation's join record. A shared-type join is known by its name, not by
    // its CLR type.
    internal Func<object, bool>? FindJoin(JsonColdStoreEntityDescriptor join) =>
        join.IsSharedType
            ? Build(queryContext.Context.Model.FindEntityType(join.EntityName), join.ClrType)
            : Find(join.ClrType);

    private Func<object, bool>? Build(IEntityType? entityType, Type entityClrType)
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
            combined = combined is null ? body : Expression.AndAlso(combined, body);
        }

        Func<object, bool>? predicate = null;
        if (combined is not null)
        {
            var bound = new JsonColdStoreQueryExecutor.QueryParameterBindingVisitor(queryContext)
                .Visit(combined);
            bound = JsonColdStoreQueryExecutor.RewriteComparisons(queryContext, bound);
            predicate = Expression.Lambda<Func<object, bool>>(bound, input).Compile();
        }

        return predicate;
    }
}

internal sealed record JsonColdStoreQueryOrdering(LambdaExpression KeySelector, bool Descending);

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
