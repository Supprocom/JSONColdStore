using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreEntityRecordStore
{
    private static readonly JsonSerializerOptions EntityWriteJsonOptions = new()
    {
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions EntityReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(), new NullableGuidConverter(), new JsonColdStoreDateTimeText.Converter() },
    };

    private readonly JsonColdStoreDatabaseSession _session;
    private readonly JsonColdStoreModelDescriptor _modelDescriptor;
    private readonly JsonColdStoreModelCatalog _modelCatalog;
    private readonly JsonColdStoreIndexStore _indexStore;
    // In a store with hashes and heads the files of a save are staged here and applied by CommitAsync; null elsewhere,
    // where each file is written at once.
    private readonly JsonColdStoreJournalBatch? _batch;
    private readonly JsonColdStoreHashStore _hashStore;
    private bool _modelCatalogValidatedForReads;
    private bool _modelCatalogValidatedForWrites;

    internal JsonColdStoreEntityRecordStore(
        JsonColdStoreDatabaseSession session,
        JsonColdStoreModelDescriptor modelDescriptor)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _modelDescriptor = modelDescriptor ?? throw new ArgumentNullException(nameof(modelDescriptor));
        _modelCatalog = new JsonColdStoreModelCatalog(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled);
        _batch = JsonColdStoreHeads.Applies(session.Options)
            ? new JsonColdStoreJournalBatch(keepsDocuments: true)
            : null;
        session.Records.Overlay = _batch;
        _indexStore = new JsonColdStoreIndexStore(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled,
            _batch);
        _hashStore = new JsonColdStoreHashStore(
            session.Options,
            session.Metadata.Policy.EncryptionEnabled,
            _batch);
    }

    /// <summary>Applies everything staged since the last commit as one unit. Nothing to do where nothing is staged.</summary>
    internal Task CommitAsync(CancellationToken cancellationToken = default) =>
        _batch is null
            ? Task.CompletedTask
            : _session.Records.Journal.CommitAsync(_batch, cancellationToken);

    private async Task WriteRecordAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        byte[] payload,
        Func<CancellationToken, Task> restOfSave,
        CancellationToken cancellationToken)
    {
        if (_batch is null)
        {
            await _session.Records.WriteRecordAsync(
                descriptor.EntityName, recordId, payload, cancellationToken, restOfSave);
            return;
        }

        var hash = _session.Records.StageRecordWrite(_batch, descriptor.EntityName, recordId, payload);
        await _hashStore.SetAsync(descriptor.EntityName, recordId, hash, cancellationToken);
        await restOfSave(cancellationToken);
    }

    private async Task DeleteRecordAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        Func<CancellationToken, Task> restOfSave,
        CancellationToken cancellationToken)
    {
        if (_batch is null)
        {
            await _session.Records.DeleteRecordAsync(
                descriptor.EntityName, recordId, cancellationToken, restOfSave);
            return;
        }

        _session.Records.StageRecordDelete(_batch, descriptor.EntityName, recordId);
        await _hashStore.RemoveAsync(descriptor.EntityName, recordId, cancellationToken);
        await restOfSave(cancellationToken);
    }

    // The old layout's file of a record goes in the same save that replaces or deletes the record.
    private void DeleteLegacyRecord(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        if (_batch is null)
        {
            _session.LegacyRecords.DeleteRecordIfExists(descriptor, recordId);
            return;
        }

        // Where the old-layout files are listed, the file and its line go in the same save.
        _session.LegacyRecords.StageDelete(_batch, descriptor, recordId);
    }

    // The old layout's file of a record goes with the save that replaces or deletes the record.
    private async Task DeleteOldFileOfKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        if (!await OldFileHoldsAnotherKeyAsync(descriptor, recordId, cancellationToken))
            DeleteLegacyRecord(descriptor, recordId);
    }

    // A save replaces the record that an old-layout file holds: what the file holds beyond it is kept first.
    private async Task ReplaceOldFileOfKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        if (await OldFileHoldsAnotherKeyAsync(descriptor, recordId, cancellationToken))
            return;

        await ImportEmbeddedOwnedAsync(descriptor, recordId, cancellationToken);
        DeleteLegacyRecord(descriptor, recordId);
    }

    // A record of the old layout holds its owned objects inside itself. They get records of their own before its file
    // goes, so a process that stops in between finds the file again. A record that is already there is the newer one.
    private async Task ImportEmbeddedOwnedAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string legacyRecordId,
        CancellationToken cancellationToken)
    {
        if (descriptor.IsSharedType
            || descriptor.EntityType?.GetNavigations().Any(IsOwnedByThis) != true
            || !_session.LegacyRecords.RecordExists(descriptor, legacyRecordId))
        {
            return;
        }

        var payload = await _session.LegacyRecords.ReadRecordAsync(descriptor, legacyRecordId, cancellationToken);
        JsonDocument document;
        object? owner;
        try
        {
            document = JsonDocument.Parse(payload);
            owner = DeserializeEntity(payload, descriptor);
        }
        catch (JsonException)
        {
            // A file that can't be read as a record goes, as before.
            return;
        }

        using (document)
        {
            if (owner is not null && document.RootElement.ValueKind == JsonValueKind.Object)
                await ImportEmbeddedOwnedAsync(owner, descriptor, document.RootElement, cancellationToken);
        }
    }

    private static bool IsOwnedByThis(INavigation navigation) =>
        navigation.ForeignKey.IsOwnership && !navigation.IsOnDependent;

    private async Task ImportEmbeddedOwnedAsync(
        object owner,
        JsonColdStoreEntityDescriptor descriptor,
        JsonElement json,
        CancellationToken cancellationToken)
    {
        foreach (var navigation in descriptor.EntityType!.GetNavigations().Where(IsOwnedByThis))
        {
            if (!TryGetJsonProperty(json, navigation.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;

            var target = _modelDescriptor.FindEntity(navigation.TargetEntityType);
            var foreignKey = navigation.ForeignKey.Properties.Select(property => property.Name).ToArray();
            var principalKey = navigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray();
            JsonElement[] items = navigation.IsCollection ? [.. value.EnumerateArray()] : [value];
            var recordIds = new HashSet<string>(StringComparer.Ordinal);
            for (var position = 0; position < items.Length; position++)
            {
                var item = items[position];
                if (item.ValueKind == JsonValueKind.Null)
                    continue;

                // Read as its class, also where the class is owned more than once.
                var owned = DeserializeEntity(
                        Encoding.UTF8.GetBytes(item.GetRawText()),
                        target with { IsSharedType = false })
                    ?? throw new InvalidDataException(
                        $"An owned object of '{descriptor.EntityName}.{navigation.Name}' in the old layout can't be read.");
                for (var part = 0; part < foreignKey.Length; part++)
                {
                    target.FindProperty(foreignKey[part]).SetValue(
                        owned,
                        descriptor.FindProperty(principalKey[part]).GetValue(owner));
                }

                // An item that the old record gives no number is numbered by its place in the list.
                foreach (var name in target.Key.PropertyNames.Except(foreignKey))
                {
                    var property = target.FindProperty(name);
                    var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                    if (!TryGetJsonProperty(item, name, out _)
                        && (type == typeof(int) || type == typeof(long) || type == typeof(short)))
                    {
                        property.SetValue(owned, Convert.ChangeType(position + 1, type, CultureInfo.InvariantCulture));
                    }
                }

                var recordId = target.CreateRecordIdFromEntity(owned);
                if (!recordIds.Add(recordId))
                {
                    throw new InvalidDataException(
                        $"Two items of '{descriptor.EntityName}.{navigation.Name}' in one record of the old layout "
                        + "have the same key.");
                }

                if (!_session.Records.RecordExists(target.EntityName, recordId))
                    await WriteEntityAsync(owned, target, ignoredRecordIds: null, cancellationToken);

                await ImportEmbeddedOwnedAsync(owned, target, item, cancellationToken);
            }
        }
    }

    // A file of the old layout goes with the record of its key: one under the same name that holds another key
    // is a record of its own. A file that can't be read as a record goes, as before.
    private async Task<bool> OldFileHoldsAnotherKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        if (descriptor.IsSharedType || !_session.LegacyRecords.RecordExists(descriptor, recordId))
            return false;

        try
        {
            var payload = await _session.LegacyRecords.ReadRecordAsync(descriptor, recordId, cancellationToken);
            return DeserializeEntity(payload, descriptor) is { } entity
                && !string.Equals(descriptor.CreateRecordIdFromEntity(entity), recordId, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException
            or InvalidOperationException or NotSupportedException or FormatException)
        {
            return false;
        }
    }

    internal async Task WriteEntityAsync<TEntity>(
        TEntity entity,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        await WriteEntityAsync(entity, typeof(TEntity), cancellationToken);
    }

    internal async Task WriteEntityAsync(
        object entity,
        Type entityType,
        CancellationToken cancellationToken = default)
    {
        await WriteEntityAsync(
            entity,
            entityType,
            ignoredRecordIds: null,
            cancellationToken);
    }

    internal async Task WriteEntityAsync(
        object entity,
        Type entityType,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await WriteEntityAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            cancellationToken);
    }

    internal Task WriteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken = default) =>
        WriteEntityAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    internal async Task WriteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var recordId = descriptor.CreateRecordIdFromEntity(entity, updateEntry);
        await EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry,
            cancellationToken);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            descriptor.CreateRecordPayload(entity, updateEntry),
            EntityWriteJsonOptions);

        await WriteRecordAsync(
            descriptor,
            recordId,
            payload,
            async token =>
            {
                await UpsertIndexesAsync(descriptor, entity, recordId, updateEntry, token);
                await ReplaceOldFileOfKeyAsync(descriptor, recordId, token);
            },
            cancellationToken);
    }

    internal async Task WriteEntityAsync(
        JsonColdStoreTransactionalWrite write,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await EnsureUniqueIndexesAsync(
            write.Descriptor,
            write.RecordId,
            write.IndexValues,
            ignoredRecordIds,
            cancellationToken);

        await WriteRecordAsync(
            write.Descriptor,
            write.RecordId,
            write.Payload,
            async token =>
            {
                await UpsertIndexesAsync(write.Descriptor, write.RecordId, write.IndexValues, token);
                await ReplaceOldFileOfKeyAsync(write.Descriptor, write.RecordId, token);
            },
            cancellationToken);
    }

    internal async Task ValidateUniqueIndexesAsync(
        object entity,
        Type entityType,
        IReadOnlySet<string>? ignoredRecordIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await ValidateUniqueIndexesAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            cancellationToken);
    }

    internal Task ValidateUniqueIndexesAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds = null,
        CancellationToken cancellationToken = default) =>
        ValidateUniqueIndexesAsync(
            entity,
            descriptor,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    internal async Task ValidateUniqueIndexesAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlySet<string>? ignoredRecordIds = null,
        IUpdateEntry? updateEntry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var recordId = descriptor.CreateRecordIdFromEntity(entity, updateEntry);
        await EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry,
            cancellationToken);
    }

    internal async Task ValidateUniqueIndexesAsync(
        JsonColdStoreTransactionalWrite write,
        IReadOnlySet<string>? ignoredRecordIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await EnsureUniqueIndexesAsync(
            write.Descriptor,
            write.RecordId,
            write.IndexValues,
            ignoredRecordIds,
            cancellationToken);
    }

    internal async Task<TEntity?> ReadEntityAsync<TEntity>(
        object keyValue,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        return (TEntity?)await ReadEntityAsync(
                descriptor,
                keyValue,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<object?> ReadEntityAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object keyValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var recordId = descriptor.CreateRecordId(keyValue);
        byte[] payload;
        if (_session.Records.RecordExists(descriptor.EntityName, recordId))
        {
            payload = await _session.Records.ReadRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
        }
        else if (_session.LegacyRecords.RecordExists(descriptor, recordId))
        {
            payload = await _session.LegacyRecords.ReadRecordAsync(
                descriptor,
                recordId,
                cancellationToken);
        }
        else
        {
            return null;
        }

        return DeserializeEntity(payload, descriptor);
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexAsync<TEntity>(
        string propertyName,
        object indexValue,
        CancellationToken cancellationToken = default,
        int? maxResults = null)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        if (maxResults <= 0)
            return [];

        EnsureCurrentIndexAvailable(descriptor, index);

        var indexKey = index.CreateIndexKeyFromValues(indexValue);
        var recordIds = await _indexStore.ReadRecordIdsAsync(
            descriptor.EntityName,
            index.StorageName,
            indexKey,
            cancellationToken);
        var results = new List<TEntity>();
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var recordId in recordIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_session.Records.RecordExists(descriptor.EntityName, recordId))
                continue;

            var payload = await _session.Records.ReadRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
            var entity = (TEntity?)DeserializeEntity(payload, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(recordId);
                if (!EntityMatchesIndexKey(index, entity, indexKey))
                    continue;

                results.Add(entity);
                if (HasReachedLimit(results, maxResults))
                    return results;
            }
        }

        await AddLegacyIndexResultsAsync(
            descriptor,
            index,
            indexKey,
            seenRecordIds,
            results,
            maxResults,
            cancellationToken);

        return results;
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexedPropertyAsync<TEntity>(
        string propertyName,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        EnsureCurrentIndexAvailable(descriptor, index);

        var recordIds = await _indexStore.ReadAllRecordIdsAsync(
            descriptor.EntityName,
            index.StorageName,
            cancellationToken);
        return await ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
            descriptor,
            recordIds,
            cancellationToken);
    }

    internal async Task<IReadOnlyList<TEntity>> ReadEntitiesByIndexedRangeAsync<TEntity>(
        string propertyName,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (constraints.Count == 0)
            throw new ArgumentException("At least one range constraint is required.", nameof(constraints));

        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        var index = descriptor.FindSinglePropertyIndex(propertyName);
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        EnsureCurrentIndexAvailable(descriptor, index);

        var recordIds = await ReadRangeRecordIdsAsync(
            descriptor,
            index,
            constraints,
            cancellationToken);
        return await ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
            descriptor,
            recordIds,
            cancellationToken);
    }

    internal async IAsyncEnumerable<TEntity> ScanEntitiesAsync<TEntity>(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptor = _modelDescriptor.FindEntity(typeof(TEntity));
        await foreach (var entity in ScanEntitiesAsync(descriptor, cancellationToken))
            yield return (TEntity)entity;
    }

    /// <summary>The counters as far as the stored records tell them: the highest row version.</summary>
    internal async Task<Dictionary<string, ulong>> ReadStoredCountersAsync(CancellationToken cancellationToken)
    {
        var highest = 0UL;
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var versions = descriptor.Properties
                .Where(property => property.Metadata is { } metadata && JsonColdStoreConcurrencyTokens.IsGenerated(metadata))
                .ToArray();
            if (versions.Length == 0)
                continue;

            await foreach (var entity in ScanEntitiesAsync(descriptor, cancellationToken))
            {
                foreach (var version in versions)
                    highest = Math.Max(highest, JsonColdStoreConcurrencyTokens.NumberOf(version.GetValue(entity)));
            }
        }

        var counters = new Dictionary<string, ulong>(StringComparer.Ordinal);
        if (highest > 0)
            counters[JsonColdStoreCounters.RowVersion] = highest;

        return counters;
    }

    internal async IAsyncEnumerable<object> ScanEntitiesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var payload in _session.Records.ReadAllRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            var entity = DeserializeEntity(payload, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(descriptor.CreateRecordIdFromEntity(entity));
                yield return entity;
            }
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (seenRecordIds.Contains(legacyRecord.RecordId))
                continue;

            var entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null)
                yield return entity;
        }
    }

    internal async Task<int> RebuildIndexesAsync<TEntity>(
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var descriptors = _modelDescriptor.FindEntities(typeof(TEntity));
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var records = 0;
        foreach (var descriptor in descriptors)
            records += await RebuildIndexesAsync(descriptor, cancellationToken);

        await CommitAsync(cancellationToken);
        _session.Records.Journal.ThrowIfUnfinished();
        return records;
    }

    internal async Task<int> RebuildIndexesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var records = 0;

        foreach (var descriptor in _modelDescriptor.Entities)
            records += await RebuildIndexesAsync(descriptor, cancellationToken);

        await CommitAsync(cancellationToken);
        _session.Records.Journal.ThrowIfUnfinished();
        return records;
    }

    private async Task<int> RebuildIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var bucketsByIndex = descriptor.Indexes.ToDictionary(
            index => index,
            _ => new Dictionary<string, List<string>>(StringComparer.Ordinal));
        var records = 0;
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            var entity = DeserializeEntity(record.Payload, descriptor);
            if (entity is null)
                continue;

            // A record of an owned class that is owned more than once is read as a dictionary, which doesn't hold
            // the whole key: its file's name does.
            var recordId = descriptor.ClrType.IsInstanceOfType(entity)
                ? descriptor.CreateRecordIdFromEntity(entity)
                : record.RecordId;
            seenRecordIds.Add(recordId);
            records++;
            AddEntityToIndexBuckets(descriptor, bucketsByIndex, entity, recordId);
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            var entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is null)
                continue;

            records++;
            AddEntityToIndexBuckets(descriptor, bucketsByIndex, entity, legacyRecord.RecordId);
        }

        foreach (var (index, buckets) in bucketsByIndex)
        {
            await _indexStore.ReplaceAsync(
                descriptor.EntityName,
                index.StorageName,
                buckets.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<string>)pair.Value,
                    StringComparer.Ordinal),
                cancellationToken);
        }

        return records;
    }

    /// <summary>
    /// Two records of the old layout with one key become one record when they are brought over. Where they hold
    /// the same content nothing is lost; otherwise this stops before anything is written.
    /// </summary>
    internal static async Task ThrowIfTheOldLayoutHoldsAKeyTwiceAsync(
        JsonColdStoreLegacyRecordStore legacyRecords,
        JsonColdStoreModelDescriptor modelDescriptor,
        string databaseDirectory,
        CancellationToken cancellationToken)
    {
        foreach (var descriptor in modelDescriptor.Entities)
        {
            var records = new Dictionary<string, (string Where, byte[] Json)>(StringComparer.Ordinal);

            void Take(string recordId, byte[] json, string where)
            {
                if (records.TryAdd(recordId, (where, json)) || SameContent(records[recordId].Json, json))
                    return;

                throw new InvalidDataException(
                    $"Two records of '{descriptor.EntityName}' in the old folder layout hold one key and differ: "
                    + $"{records[recordId].Where} and {where}. Decide which one is right, take the other one out, "
                    + "then call Database.EnsureCreated() again. Nothing was changed.");
            }

            if (descriptor.IsSharedType)
            {
                var row = 0;
                await foreach (var legacyRow in legacyRecords.ReadAllSharedRowsAsync(descriptor, cancellationToken))
                {
                    row++;
                    Take(legacyRow.RecordId, legacyRow.Source, $"row {row} of '{descriptor.EntityName}/_rows.json'");
                }

                continue;
            }

            await foreach (var legacyRecord in legacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken))
            {
                var entity = DeserializeEntity(legacyRecord.Payload, descriptor)
                    ?? throw new InvalidDataException(
                        $"The legacy JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");
                Take(
                    descriptor.CreateRecordIdFromEntity(entity),
                    legacyRecord.Payload,
                    $"'{Path.GetRelativePath(databaseDirectory, legacyRecord.FilePath ?? legacyRecord.RecordId)}'");
            }
        }
    }

    private static bool SameContent(byte[] first, byte[] second)
    {
        using var one = JsonDocument.Parse(first);
        using var other = JsonDocument.Parse(second);
        return JsonElement.DeepEquals(one.RootElement, other.RootElement);
    }

    internal async Task<int> ImportLegacyRecordsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var imported = 0;

        foreach (var descriptor in _modelDescriptor.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            imported += await ImportLegacyRecordsAsync(descriptor, cancellationToken);
        }

        return imported;
    }

    private async Task<int> ImportLegacyRecordsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (descriptor.IsSharedType)
            return await ImportLegacySharedRowsAsync(descriptor, cancellationToken);

        var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            currentRecordIds.Add(record.RecordId);
        }

        var legacyRecords = new List<JsonColdStoreLegacyRecord>();
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            legacyRecords.Add(legacyRecord);
        }

        var imported = 0;
        foreach (var legacyRecord in legacyRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is null)
                throw new InvalidDataException(
                    $"The legacy JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");

            var currentRecordId = descriptor.CreateRecordIdFromEntity(entity);
            if (currentRecordIds.Contains(currentRecordId))
            {
                await ImportEmbeddedOwnedAsync(descriptor, legacyRecord.RecordId, cancellationToken);
                DeleteLegacyRecord(descriptor, legacyRecord.RecordId);
                await CommitAsync(cancellationToken);
                continue;
            }

            await WriteEntityAsync(
                entity,
                descriptor,
                ignoredRecordIds: null,
                cancellationToken);
            currentRecordIds.Add(currentRecordId);
            await ImportEmbeddedOwnedAsync(descriptor, legacyRecord.RecordId, cancellationToken);
            DeleteLegacyRecord(descriptor, legacyRecord.RecordId);
            await CommitAsync(cancellationToken);
            imported++;
        }

        return imported;
    }

    private async Task<int> ImportLegacySharedRowsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (!_session.LegacyRecords.SharedRowsDocumentExists(descriptor))
            return 0;

        var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
            descriptor.EntityName,
            cancellationToken))
        {
            currentRecordIds.Add(record.RecordId);
        }

        var legacyRows = new List<JsonColdStoreLegacySharedRow>();
        await foreach (var legacyRow in _session.LegacyRecords.ReadAllSharedRowsAsync(
            descriptor,
            cancellationToken))
        {
            legacyRows.Add(legacyRow);
        }

        var imported = 0;
        foreach (var legacyRow in legacyRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentRecordIds.Contains(legacyRow.RecordId))
                continue;

            await WriteEntityAsync(
                legacyRow.Entity,
                descriptor,
                ignoredRecordIds: null,
                cancellationToken);
            await CommitAsync(cancellationToken);
            currentRecordIds.Add(legacyRow.RecordId);
            imported++;
        }

        if (_batch is null)
        {
            _session.LegacyRecords.DeleteSharedRowsIfExists(descriptor);
        }
        else
        {
            _session.LegacyRecords.StageDeleteSharedRows(_batch, descriptor);
            await CommitAsync(cancellationToken);
        }

        return imported;
    }

    private static void AddEntityToIndexBuckets(
        JsonColdStoreEntityDescriptor descriptor,
        Dictionary<JsonColdStoreIndexDescriptor, Dictionary<string, List<string>>> bucketsByIndex,
        object entity,
        string recordId)
    {
        foreach (var index in descriptor.Indexes)
        {
            var indexKey = index.CreateIndexKeyFromEntity(entity);
            var buckets = bucketsByIndex[index];
            if (!buckets.TryGetValue(indexKey, out var recordIds))
            {
                recordIds = [];
                buckets[indexKey] = recordIds;
            }

            if (!recordIds.Contains(recordId, StringComparer.Ordinal))
                recordIds.Add(recordId);
        }
    }

    internal async Task<JsonColdStoreEntityVerificationResult> VerifyEntitiesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
        var verifiedRecords = 0;
        var verifiedLegacyRecords = 0;
        var verifiedIndexes = 0;

        foreach (var descriptor in _modelDescriptor.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentRecords = new List<JsonColdStoreVerifiedEntityRecord>();
            var indexRecords = new List<JsonColdStoreVerifiedEntityRecord>();
            var currentRecordIds = new HashSet<string>(StringComparer.Ordinal);

            await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(
                descriptor.EntityName,
                cancellationToken))
            {
                var entity = VerifyPayload(record.Payload, descriptor);
                var verifiedRecord = new JsonColdStoreVerifiedEntityRecord(record.RecordId, entity);
                currentRecords.Add(verifiedRecord);
                indexRecords.Add(verifiedRecord);
                currentRecordIds.Add(record.RecordId);
                verifiedRecords++;
            }

            await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
                descriptor,
                cancellationToken))
            {
                var entity = VerifyPayload(legacyRecord.Payload, descriptor);
                if (!currentRecordIds.Contains(legacyRecord.RecordId))
                    indexRecords.Add(new JsonColdStoreVerifiedEntityRecord(legacyRecord.RecordId, entity));

                verifiedLegacyRecords++;
            }

            verifiedIndexes += await VerifyIndexesAsync(
                descriptor,
                indexRecords,
                requireCurrentIndexes: currentRecords.Count > 0,
                cancellationToken);
        }

        return new JsonColdStoreEntityVerificationResult(
            verifiedRecords,
            verifiedLegacyRecords,
            verifiedIndexes);
    }

    private async Task<int> VerifyIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<JsonColdStoreVerifiedEntityRecord> indexRecords,
        bool requireCurrentIndexes,
        CancellationToken cancellationToken)
    {
        var verifiedIndexes = 0;
        var indexedRecordIds = indexRecords
            .Select(record => record.RecordId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var index in descriptor.Indexes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_indexStore.DocumentExists(descriptor.EntityName, index.StorageName))
            {
                if (requireCurrentIndexes)
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' is missing. "
                        + "Rebuild JSONColdStore indexes before verification can complete.");
                }

                continue;
            }

            var actualBuckets = await _indexStore.ReadBucketsAsync(
                descriptor.EntityName,
                index.StorageName,
                cancellationToken);

            foreach (var recordId in actualBuckets.Values.SelectMany(recordIds => recordIds).Distinct(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (indexedRecordIds.Contains(recordId))
                    continue;

                // The name of its file: in an encrypted store it doesn't show the key.
                var file = JsonColdStoreRecordNames.ForEntity(_session.Options, descriptor.EntityName).Name(recordId);
                throw new InvalidDataException(
                    $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' "
                    + $"references missing record '{file}'.");
            }

            var expectedBuckets = CreateExpectedIndexBuckets(index, indexRecords);
            if (!IndexBucketsEqual(expectedBuckets, actualBuckets))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' "
                    + "does not match current record values. Rebuild JSONColdStore indexes before verification can complete.");
            }

            verifiedIndexes++;
        }

        return verifiedIndexes;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> CreateExpectedIndexBuckets(
        JsonColdStoreIndexDescriptor index,
        IReadOnlyList<JsonColdStoreVerifiedEntityRecord> currentRecords)
    {
        var buckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var record in currentRecords)
        {
            var indexKey = index.CreateIndexKeyFromEntity(record.Entity);
            if (!buckets.TryGetValue(indexKey, out var recordIds))
            {
                recordIds = [];
                buckets[indexKey] = recordIds;
            }

            recordIds.Add(record.RecordId);
        }

        return buckets
            .Where(pair => pair.Value.Count > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);
    }

    private static bool IndexBucketsEqual(
        IReadOnlyDictionary<string, IReadOnlyList<string>> expected,
        IReadOnlyDictionary<string, IReadOnlyList<string>> actual)
    {
        if (expected.Count != actual.Count)
            return false;

        foreach (var expectedBucket in expected)
        {
            if (!actual.TryGetValue(expectedBucket.Key, out var actualRecordIds))
                return false;
            if (!expectedBucket.Value.SequenceEqual(actualRecordIds, StringComparer.Ordinal))
                return false;
        }

        return true;
    }

    private async Task<IReadOnlyList<string>> ReadRangeRecordIdsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints,
        CancellationToken cancellationToken)
    {
        var buckets = await _indexStore.ReadBucketsAsync(
            descriptor.EntityName,
            index.StorageName,
            cancellationToken);

        return buckets
            .Where(bucket => ShouldReadRangeBucket(index, bucket.Key, constraints))
            .SelectMany(bucket => bucket.Value)
            .Where(recordId => !string.IsNullOrWhiteSpace(recordId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<TEntity>> ReadCurrentRecordIdsAndLegacyAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        IEnumerable<string> recordIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var results = new List<TEntity>();
        var seenRecordIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var recordId in recordIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_session.Records.RecordExists(descriptor.EntityName, recordId))
                continue;

            var payload = await _session.Records.ReadRecordAsync(
                descriptor.EntityName,
                recordId,
                cancellationToken);
            var entity = (TEntity?)DeserializeEntity(payload, descriptor);
            if (entity is not null)
            {
                seenRecordIds.Add(recordId);
                results.Add(entity);
            }
        }

        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            var entity = (TEntity?)DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null)
                results.Add(entity);
        }

        return results;
    }

    private static bool ShouldReadRangeBucket(
        JsonColdStoreIndexDescriptor index,
        string bucketKey,
        IReadOnlyList<JsonColdStoreRangeConstraint> constraints)
    {
        if (string.Equals(bucketKey, "<null>", StringComparison.Ordinal))
            return false;

        var propertyType = index.Properties[0].ClrType;
        if (!TryConvertRangeOperand(bucketKey, propertyType, out var bucketValue, exact: false))
            return true;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        foreach (var constraint in constraints)
        {
            if (!TryConvertRangeOperand(constraint.IndexValue, propertyType, out var comparisonValue, exact: true))
                return true;

            var operatorType = constraint.OperatorType;
            if (targetType == typeof(DateTime) || targetType == typeof(DateTimeOffset))
            {
                // The index text of these types stops at whole seconds, so the bound is cut to them too and
                // is inclusive; the filter that runs over what is read decides the fractions.
                comparisonValue = TruncateToSeconds(comparisonValue);
                operatorType = operatorType switch
                {
                    ExpressionType.GreaterThan => ExpressionType.GreaterThanOrEqual,
                    ExpressionType.LessThan => ExpressionType.LessThanOrEqual,
                    _ => operatorType,
                };
            }

            var comparison = bucketValue.CompareTo(comparisonValue);
            if (!SatisfiesRangeConstraint(comparison, operatorType))
                return false;
        }

        return true;
    }

    private static IComparable TruncateToSeconds(IComparable value) =>
        value switch
        {
            DateTime dateTime => new DateTime(dateTime.Ticks - dateTime.Ticks % TimeSpan.TicksPerSecond),
            DateTimeOffset dateTimeOffset => new DateTimeOffset(
                dateTimeOffset.Ticks - dateTimeOffset.Ticks % TimeSpan.TicksPerSecond,
                dateTimeOffset.Offset),
            _ => value,
        };

    private static bool SatisfiesRangeConstraint(int comparison, ExpressionType operatorType) =>
        operatorType switch
        {
            ExpressionType.GreaterThan => comparison > 0,
            ExpressionType.GreaterThanOrEqual => comparison >= 0,
            ExpressionType.LessThan => comparison < 0,
            ExpressionType.LessThanOrEqual => comparison <= 0,
            _ => true,
        };

    private static bool TryConvertRangeOperand(
        object? value,
        Type propertyType,
        out IComparable comparable,
        bool exact)
    {
        comparable = default!;
        if (value is null)
            return false;

        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (string.Equals(text, "<null>", StringComparison.Ordinal))
            return false;

        try
        {
            object converted;
            if (targetType == typeof(DateTime))
            {
                converted = value is DateTime dateTime
                    ? dateTime
                    : DateTime.Parse(text!, CultureInfo.InvariantCulture);
            }
            else if (targetType == typeof(DateTimeOffset))
            {
                converted = value is DateTimeOffset dateTimeOffset
                    ? dateTimeOffset
                    : DateTimeOffset.Parse(text!, CultureInfo.InvariantCulture);
            }
            else if (targetType == typeof(Guid))
            {
                converted = value is Guid guid
                    ? guid
                    : Guid.Parse(text!);
            }
            else if (targetType.IsEnum)
            {
                converted = value is string enumText
                    ? Enum.Parse(targetType, enumText)
                    : Enum.ToObject(targetType, value);
            }
            else
            {
                converted = value.GetType() == targetType
                    ? value
                    : Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);

                // A searched number that the property's type can't hold as it is (2.5 for an int) is not
                // rounded into a bound: that would drop rows. The caller then reads every bucket.
                if (exact && value is not string && !JsonColdStoreIndexLookup.RoundTrips(converted, value))
                    return false;
            }

            if (converted is not IComparable convertedComparable)
                return false;

            comparable = convertedComparable;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static object VerifyPayload(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor)
    {
        var entity = DeserializeEntity(payload, descriptor);
        if (entity is null)
            throw new InvalidDataException(
                $"The JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");

        return entity;
    }

    internal async Task DeleteEntityAsync(
        object entity,
        Type entityType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(entityType);

        var descriptor = _modelDescriptor.FindEntity(entityType);
        await DeleteEntityAsync(entity, descriptor, cancellationToken);
    }

    internal async Task DeleteEntityAsync(
        object entity,
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        var recordId = descriptor.CreateRecordIdFromEntity(entity);

        await DeleteRecordAsync(
            descriptor,
            recordId,
            async token =>
            {
                await RemoveIndexesAsync(descriptor, recordId, token);
                await DeleteOldFileOfKeyAsync(descriptor, recordId, token);
            },
            cancellationToken);
    }

    internal async Task DeleteEntityAsync(
        JsonColdStoreTransactionalDelete delete,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delete);

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken);
        await DeleteRecordAsync(
            delete.Descriptor,
            delete.RecordId,
            async token =>
            {
                await RemoveIndexesAsync(delete.Descriptor, delete.RecordId, token);
                await DeleteOldFileOfKeyAsync(delete.Descriptor, delete.RecordId, token);
            },
            cancellationToken);
    }

    // The rest of a save that stopped after its pending file was written, done from what is on disk, so that it can
    // be done twice. False: the record or an index can't be used, and the pending file is to be set aside.
    internal async Task<bool> FinishRecoveredSaveAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken)
    {
        // Recovery made this entity store for one save: however this ends, what it staged is not for the session's reads.
        try
        {
            var descriptor = _modelDescriptor.Entities.FirstOrDefault(
                entity => string.Equals(entity.EntityName, entityName, StringComparison.Ordinal));
            if (descriptor is null)
                return true;

            object? entity = null;
            if (_session.Records.RecordExists(entityName, recordId))
            {
                try
                {
                    var payload = await _session.Records.ReadRecordAsync(entityName, recordId, cancellationToken);
                    entity = VerifyPayload(payload, descriptor);
                }
                catch (Exception exception) when (exception
                    is not (OperationCanceledException or JsonColdStoreUnsafePathException or OutOfMemoryException))
                {
                    return false;
                }
            }

            try
            {
                await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken);
                if (entity is null)
                {
                    await RemoveIndexesAsync(descriptor, recordId, cancellationToken);
                }
                else
                {
                    await UpsertIndexesAsync(descriptor, entity, recordId, updateEntry: null, cancellationToken);
                    await ImportEmbeddedOwnedAsync(descriptor, recordId, cancellationToken);
                }

                await DeleteOldFileOfKeyAsync(descriptor, recordId, cancellationToken);
                // Where the indexes of the store are saved as one unit with their heads, what was staged goes in now.
                await CommitAsync(cancellationToken);
            }
            // Working out the index values runs the class's own code, which can throw anything.
            catch (Exception exception) when (exception is not (IOException or UnauthorizedAccessException
                or OperationCanceledException or JsonColdStoreUnsafePathException or OutOfMemoryException))
            {
                // A file system error is not caught: the pending file stays for the next writer.
                return false;
            }

            return true;
        }
        finally
        {
            _session.Records.Overlay = null;
        }
    }

    private async Task EnsureModelCatalogAsync(
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        if (createIfMissing)
        {
            if (_modelCatalogValidatedForWrites)
                return;
        }
        else if (_modelCatalogValidatedForReads || _modelCatalogValidatedForWrites)
        {
            return;
        }

        var catalogExists = await _modelCatalog.EnsureCompatibleAsync(
            _modelDescriptor,
            createIfMissing,
            cancellationToken);

        if (catalogExists)
            _modelCatalogValidatedForReads = true;
        if (createIfMissing)
            _modelCatalogValidatedForWrites = true;
    }

    private async Task UpsertIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes)
        {
            await _indexStore.UpsertAsync(
                descriptor.EntityName,
                index.StorageName,
                index.CreateIndexKeyFromEntity(entity, updateEntry),
                recordId,
                cancellationToken);
        }
    }

    private async Task UpsertIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        IReadOnlyList<JsonColdStoreTransactionalIndexValue> indexValues,
        CancellationToken cancellationToken)
    {
        foreach (var indexValue in indexValues)
        {
            await _indexStore.UpsertAsync(
                descriptor.EntityName,
                indexValue.Index.StorageName,
                indexValue.IndexKey,
                recordId,
                cancellationToken);
        }
    }

    private Task EnsureUniqueIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken) =>
        EnsureUniqueIndexesAsync(
            descriptor,
            entity,
            recordId,
            ignoredRecordIds,
            updateEntry: null,
            cancellationToken);

    private async Task EnsureUniqueIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        string recordId,
        IReadOnlySet<string>? ignoredRecordIds,
        IUpdateEntry? updateEntry,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
        {
            var indexKey = index.CreateIndexKeyFromEntity(entity, updateEntry);
            EnsureCurrentIndexAvailable(descriptor, index);
            var currentRecordIds = await _indexStore.ReadRecordIdsAsync(
                descriptor.EntityName,
                index.StorageName,
                indexKey,
                cancellationToken);

            foreach (var currentRecordId in currentRecordIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSameRecord(currentRecordId, recordId)
                    || IsIgnoredRecord(currentRecordId, ignoredRecordIds))
                {
                    continue;
                }

                if (_session.Records.RecordExists(descriptor.EntityName, currentRecordId))
                    ThrowUniqueIndexConflict(descriptor, index);
            }

            await EnsureLegacyUniqueIndexAsync(
                descriptor,
                index,
                recordId,
                indexKey,
                ignoredRecordIds,
                cancellationToken);
        }
    }

    private async Task EnsureUniqueIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        IReadOnlyList<JsonColdStoreTransactionalIndexValue> indexValues,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken)
    {
        foreach (var indexValue in indexValues.Where(value => value.Index.IsUnique))
        {
            var index = indexValue.Index;
            EnsureCurrentIndexAvailable(descriptor, index);
            var currentRecordIds = await _indexStore.ReadRecordIdsAsync(
                descriptor.EntityName,
                index.StorageName,
                indexValue.IndexKey,
                cancellationToken);

            foreach (var currentRecordId in currentRecordIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSameRecord(currentRecordId, recordId)
                    || IsIgnoredRecord(currentRecordId, ignoredRecordIds))
                {
                    continue;
                }

                if (_session.Records.RecordExists(descriptor.EntityName, currentRecordId))
                    ThrowUniqueIndexConflict(descriptor, index);
            }

            await EnsureLegacyUniqueIndexAsync(
                descriptor,
                index,
                recordId,
                indexValue.IndexKey,
                ignoredRecordIds,
                cancellationToken);
        }
    }

    private async Task EnsureLegacyUniqueIndexAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string recordId,
        string indexKey,
        IReadOnlySet<string>? ignoredRecordIds,
        CancellationToken cancellationToken)
    {
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (IsSameRecord(legacyRecord.RecordId, recordId)
                || IsIgnoredRecord(legacyRecord.RecordId, ignoredRecordIds))
            {
                continue;
            }

            var legacyEntity = DeserializeEntity(legacyRecord.Payload, descriptor);
            if (legacyEntity is not null
                && string.Equals(
                    index.CreateIndexKeyFromEntity(legacyEntity),
                    indexKey,
                    StringComparison.Ordinal))
            {
                ThrowUniqueIndexConflict(descriptor, index);
            }
        }
    }

    private void EnsureCurrentIndexAvailable(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index)
    {
        if (_indexStore.DocumentExists(descriptor.EntityName, index.StorageName)
            || !_session.Records.EntityHasRecords(descriptor.EntityName))
        {
            return;
        }

        throw new InvalidOperationException(
            $"The JSONColdStore index '{index.StorageName}' for entity '{descriptor.EntityName}' is missing. "
            + "Rebuild JSONColdStore indexes before using this index.");
    }

    private static bool IsSameRecord(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool IsIgnoredRecord(string recordId, IReadOnlySet<string>? ignoredRecordIds) =>
        ignoredRecordIds?.Contains(recordId) == true;

    internal bool RecordExists(JsonColdStoreEntityDescriptor descriptor, string recordId) =>
        _session.Records.RecordExists(descriptor.EntityName, recordId);

    internal void ThrowIfOldFileCannotBeOpened(JsonColdStoreEntityDescriptor descriptor, string recordId) =>
        _session.LegacyRecords.ThrowIfFileCannotBeOpened(descriptor, recordId);

    internal static DbUpdateException DuplicateKey(
        JsonColdStoreEntityDescriptor descriptor,
        IUpdateEntry? entry) =>
        SaveFailure(
            $"The JSONColdStore entity '{descriptor.EntityName}' already contains a record with the added entity's key.",
            entry);

    internal static void ThrowIfKeyTooLong(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        IUpdateEntry entry)
    {
        var length = JsonColdStoreNameEncoder.GetRecordFileNameLength(recordId);
        if (length <= JsonColdStoreNameEncoder.MaxFileNameLength)
            return;

        throw SaveFailure(
            $"The key of the JSONColdStore entity '{descriptor.EntityName}' is too long: the record's file name would "
            + $"have {length} characters, and at most {JsonColdStoreNameEncoder.MaxFileNameLength} are possible. "
            + "Nothing was saved.",
            entry);
    }

    private static DbUpdateException SaveFailure(string message, IUpdateEntry? entry) =>
        entry is null
            ? new DbUpdateException(message)
            : new DbUpdateException(message, [entry]);

    /// <summary>
    /// With RequireEncryptedStore, reads every index a save will touch before the save changes anything: a save
    /// is not one step here, and an index that is refused halfway would leave the record written.
    /// </summary>
    internal async Task CheckIndexDocumentsAsync(
        IEnumerable<JsonColdStoreEntityDescriptor> descriptors,
        CancellationToken cancellationToken)
    {
        if (_session.Options.Encryption?.RequireEncryptedStore != true)
            return;

        foreach (var descriptor in descriptors.Distinct())
        {
            foreach (var index in descriptor.Indexes)
            {
                _ = await _indexStore.ReadBucketsAsync(
                    descriptor.EntityName,
                    index.StorageName,
                    cancellationToken);
            }
        }
    }

    private static void ThrowUniqueIndexConflict(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index)
    {
        throw new InvalidOperationException(
            $"The JSONColdStore unique index '{index.StorageName}' for entity '{descriptor.EntityName}' "
            + "already contains the requested value.");
    }

    private async Task AddLegacyIndexResultsAsync<TEntity>(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        HashSet<string> seenRecordIds,
        List<TEntity> results,
        int? maxResults,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(
            descriptor,
            cancellationToken))
        {
            if (!seenRecordIds.Add(legacyRecord.RecordId))
                continue;

            var entity = (TEntity?)DeserializeEntity(legacyRecord.Payload, descriptor);
            if (entity is not null && string.Equals(
                    index.CreateIndexKeyFromEntity(entity),
                    indexKey,
                    StringComparison.Ordinal))
            {
                results.Add(entity);
                if (HasReachedLimit(results, maxResults))
                    return;
            }
        }
    }

    private static bool HasReachedLimit<TEntity>(List<TEntity> results, int? maxResults) =>
        maxResults is not null && results.Count >= maxResults.Value;

    private static bool EntityMatchesIndexKey(
        JsonColdStoreIndexDescriptor index,
        object entity,
        string indexKey) =>
        string.Equals(
            index.CreateIndexKeyFromEntity(entity),
            indexKey,
            StringComparison.Ordinal);

    /// <summary>
    /// The record ids that the key in a record's own JSON can have in the given entity folder, for a repair that
    /// has a file whose name doesn't give its id. None for a folder of no type of the model and for a record whose
    /// key can't be read.
    /// </summary>
    internal IEnumerable<string> RecordIdsOfDocument(string entityFolder, byte[] payload)
    {
        // An entity's folder, or a folder of the old layout.
        var descriptor = _modelDescriptor.Entities.FirstOrDefault(candidate => string.Equals(
                JsonColdStoreNameEncoder.EncodePathSegment(candidate.EntityName),
                entityFolder,
                StringComparison.Ordinal))
            ?? _modelDescriptor.Entities.FirstOrDefault(candidate => string.Equals(
                JsonColdStoreLegacyRecordStore.GetLegacyEntityDirectoryName(candidate),
                entityFolder,
                StringComparison.Ordinal));
        if (descriptor is null)
            return [];

        try
        {
            return DeserializeEntity(payload, descriptor) is { } entity
                ? [descriptor.CreateRecordIdFromEntity(entity)]
                : [];
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException
            or InvalidOperationException or NotSupportedException or FormatException)
        {
            return [];
        }
    }

    internal static object? DeserializeEntity(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor)
    {
        if (!descriptor.IsSharedType)
            return DeserializeMappedEntity(payload, descriptor);

        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The shared JSONColdStore record for '{descriptor.EntityName}' must be a JSON object.");
        }

        var entity = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in descriptor.Properties)
        {
            if (!TryGetJsonProperty(document.RootElement, property.Name, out var value))
            {
                throw new InvalidDataException(
                    $"The shared JSONColdStore record for '{descriptor.EntityName}' is missing '{property.Name}'.");
            }

            entity[property.Name] = ConvertJsonValue(
                value,
                property.ClrType,
                descriptor.EntityName,
                property.Name);
        }

        return entity;
    }

    private static object? DeserializeMappedEntity(
        byte[] payload,
        JsonColdStoreEntityDescriptor descriptor)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return JsonSerializer.Deserialize(payload, descriptor.ClrType, EntityReadJsonOptions);

        var filtered = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(filtered))
        {
            writer.WriteStartObject();
            foreach (var property in descriptor.Properties)
            {
                if (!TryGetJsonProperty(document.RootElement, property.Name, out var value))
                    continue;

                writer.WritePropertyName(property.Name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        var entity = JsonSerializer.Deserialize(filtered.WrittenSpan, descriptor.ClrType, EntityReadJsonOptions);
        if (entity is not null)
            CaptureShadowPropertyValues(document.RootElement, descriptor, entity);

        return entity;
    }

    private static void CaptureShadowPropertyValues(
        JsonElement document,
        JsonColdStoreEntityDescriptor descriptor,
        object entity)
    {
        foreach (var property in descriptor.Properties.Where(property => property.IsShadowProperty))
        {
            if (!TryGetJsonProperty(document, property.Name, out var value))
                continue;

            JsonColdStoreShadowPropertyStore.Set(
                entity,
                property.Name,
                ConvertJsonValue(value, property.ClrType, descriptor.EntityName, property.Name));
        }
    }

    private static bool TryGetJsonProperty(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
            return true;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static object? ConvertJsonValue(
        JsonElement value,
        Type propertyType,
        string entityName,
        string propertyName)
    {
        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (Nullable.GetUnderlyingType(propertyType) is not null || !propertyType.IsValueType)
                return null;

            throw new InvalidDataException(
                $"The shared JSONColdStore record for '{entityName}' has null for non-null '{propertyName}'.");
        }

        try
        {
            if (targetType == typeof(string))
                return value.GetString();
            if (targetType == typeof(Guid))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetGuid()
                    : JsonSerializer.Deserialize<Guid>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType == typeof(DateTime))
            {
                return value.ValueKind == JsonValueKind.String
                    ? JsonColdStoreDateTimeText.GetDateTime(value)
                    : JsonSerializer.Deserialize<DateTime>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType == typeof(DateTimeOffset))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetDateTimeOffset()
                    : JsonSerializer.Deserialize<DateTimeOffset>(value.GetRawText(), EntityReadJsonOptions);
            }
            if (targetType.IsEnum)
                return JsonSerializer.Deserialize(value.GetRawText(), targetType, EntityReadJsonOptions);

            return JsonSerializer.Deserialize(value.GetRawText(), targetType, EntityReadJsonOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                $"The shared JSONColdStore record for '{entityName}' has invalid '{propertyName}'.",
                ex);
        }
    }

    private sealed class NullableGuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? Guid.Empty : reader.GetGuid();

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private async Task RemoveIndexesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken)
    {
        foreach (var index in descriptor.Indexes)
        {
            await _indexStore.RemoveAsync(
                descriptor.EntityName,
                index.StorageName,
                recordId,
                cancellationToken);
        }
    }
}

internal sealed record JsonColdStoreEntityVerificationResult(
    int VerifiedRecords,
    int VerifiedLegacyRecords,
    int VerifiedIndexes);

internal sealed record JsonColdStoreVerifiedEntityRecord(string RecordId, object Entity);

internal sealed record JsonColdStoreRangeConstraint(
    object IndexValue,
    ExpressionType OperatorType);
