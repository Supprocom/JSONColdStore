using JSONColdStore.Storage;

namespace JSONColdStore.Infrastructure;

// Reads the records that hold one of some foreign keys, without opening the others where that can be told.
internal sealed partial class JsonColdStoreEntityRecordStore
{
    /// <summary>Whether the index on the property is not built yet for the type or for one derived from it.</summary>
    internal bool IsAnyIndexStale(JsonColdStoreEntityDescriptor descriptor, string propertyName) =>
        _modelDescriptor.TypesToRead(descriptor).Any(type => IsIndexStale(type, propertyName));

    /// <summary>Whether the index on the properties is not built yet for the type or for one derived from it.</summary>
    internal bool IsAnyIndexStale(JsonColdStoreEntityDescriptor descriptor, IReadOnlyList<string> propertyNames) =>
        _modelDescriptor.TypesToRead(descriptor).Any(type => type.Indexes.Any(index =>
            index.PropertyNames.SequenceEqual(propertyNames, StringComparer.Ordinal) && IsIndexStale(type, index)));

    /// <summary>
    /// Every record of the type and of those derived from it that holds one of the keys as its foreign key, and
    /// possibly others: the caller compares. They come in the order a scan gives them. Where the records can only
    /// be told by reading them all, the gate is asked. <paramref name="principal"/> are the properties the foreign
    /// key refers to, in its order.
    /// </summary>
    internal async Task<List<object>> ReadByForeignKeyAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<string> foreignKey,
        IReadOnlyList<JsonColdStorePropertyDescriptor> principal,
        IReadOnlyCollection<object?[]> keys,
        JsonColdStoreScanGate gate,
        CancellationToken cancellationToken)
    {
        var results = new List<object>();
        if (keys.Count == 0)
            return results;

        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken).ConfigureAwait(false);
        foreach (var type in _modelDescriptor.TypesToRead(descriptor))
        {
            var found = await ReadByKeyNamesAsync(type, foreignKey, principal, keys, cancellationToken).ConfigureAwait(false)
                ?? await ReadByForeignKeyIndexAsync(type, foreignKey, principal, keys, cancellationToken).ConfigureAwait(false);
            if (found is not null)
            {
                results.AddRange(found);
                continue;
            }

            gate.Enter(foreignKey.Count == 1 && IsIndexStale(type, foreignKey[0])
                ? JsonColdStoreScanReason.IndexNotBuilt(type.EntityName, foreignKey[0])
                : JsonColdStoreScanReason.ForeignKey(type.EntityName, foreignKey));
            await foreach (var entity in ScanOwnEntitiesAsync(type, cancellationToken).ConfigureAwait(false))
                results.Add(entity);
        }

        return results;
    }

    // Keys that a comparer finds equal under other texts, where the text itself is what is compared.
    private static bool ComparesTexts(JsonColdStorePropertyDescriptor principal)
    {
        var type = Nullable.GetUnderlyingType(principal.StoredType) ?? principal.StoredType;
        return type != typeof(decimal) && type != typeof(double) && type != typeof(float)
            && JsonColdStoreKeyNames.HasSeveralSpellings(principal);
    }

    // The foreign key is the start of the record's key: the record names say which files to open. Null where
    // they can't tell.
    private async Task<List<object>?> ReadByKeyNamesAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<string> foreignKey,
        IReadOnlyList<JsonColdStorePropertyDescriptor> principal,
        IReadOnlyCollection<object?[]> keys,
        CancellationToken cancellationToken)
    {
        var count = foreignKey.Count;
        if (!descriptor.Key.PropertyNames.Take(count).SequenceEqual(foreignKey, StringComparer.Ordinal))
            return null;

        var texts = new HashSet<string>(StringComparer.Ordinal);
        var others = new List<Func<string, bool>[]>();
        foreach (var key in keys)
        {
            var matchers = new Func<string, bool>[count];
            var exact = true;
            for (var index = 0; index < count; index++)
            {
                var property = descriptor.FindProperty(foreignKey[index]);
                var value = key[index];
                if (ComparesTexts(principal[index]))
                {
                    if (property.IsConverted || value is not string wanted
                        || principal[index].Metadata?.GetKeyValueComparer() is not { } comparer)
                    {
                        return null;
                    }

                    matchers[index] = part => comparer.Equals(part, wanted);
                    exact = false;
                    continue;
                }

                var lookup = JsonColdStoreIndexLookup.ForIndex(property, value);
                if (lookup.Kind == JsonColdStoreLookupKind.Range && lookup.Value is { } number
                    && JsonColdStoreIndexLookup.KeyNameMatcher(property, number) is { } byValue)
                {
                    matchers[index] = byValue;
                    exact = false;
                    continue;
                }

                if (lookup.Kind != JsonColdStoreLookupKind.Key)
                    return null;

                var text = JsonColdStoreKeyDescriptor.CreateRecordIdPart(
                    property.Name,
                    property.ToStored(lookup.Value));
                if (text.Contains('\u001F'))
                    return null;

                matchers[index] = part => string.Equals(part, text, StringComparison.Ordinal);
            }

            if (exact)
                texts.Add(descriptor.Key.CreateRecordIdPrefix(key));
            else
                others.Add(matchers);
        }

        var whole = descriptor.Key.PropertyNames.Count == 1;
        bool Wanted(string recordId)
        {
            if (JsonColdStoreNameEncoder.IsExactId(recordId))
                return true;

            var parts = whole ? [recordId] : recordId.Split('\u001F');
            if (parts.Length < count)
                return true;

            return texts.Contains(string.Join('\u001F', parts.Take(count)))
                || others.Any(matchers => matchers.Select((matches, index) => matches(parts[index])).All(match => match));
        }

        var names = _session.Records.ListRecordIds(descriptor.EntityName).ToArray();
        var results = new List<object>();
        foreach (var recordId in names.Where(Wanted))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await _session.Records.ReadNamedRecordAsync(descriptor.EntityName, recordId, cancellationToken)
                .ConfigureAwait(false);
            if (DeserializeEntity(record, descriptor) is { } entity)
                results.Add(entity);
        }

        await AddOldLayoutRecordsAsync(descriptor, names, results, cancellationToken).ConfigureAwait(false);
        return results;
    }

    // The declared index on a foreign key of one property. Null where there is none that can be used.
    private async Task<List<object>?> ReadByForeignKeyIndexAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<string> foreignKey,
        IReadOnlyList<JsonColdStorePropertyDescriptor> principal,
        IReadOnlyCollection<object?[]> keys,
        CancellationToken cancellationToken)
    {
        if (foreignKey.Count != 1)
            return null;

        var index = descriptor.Indexes.FirstOrDefault(candidate =>
            candidate.PropertyNames.Length == 1
            && string.Equals(candidate.PropertyNames[0], foreignKey[0], StringComparison.Ordinal));
        if (index is null || IsIndexStale(descriptor, foreignKey[0]))
            return null;

        var property = descriptor.FindProperty(foreignKey[0]);
        var byText = ComparesTexts(principal[0]);
        var comparer = byText ? principal[0].Metadata?.GetKeyValueComparer() : null;
        if (byText && (property.IsConverted || comparer is null))
            return null;

        await EnsureCurrentIndexAvailableAsync(descriptor, index, cancellationToken).ConfigureAwait(false);
        var buckets = await _indexStore.ReadBucketsAsync(descriptor.EntityName, index.StorageName, cancellationToken)
            .ConfigureAwait(false);
        var recordIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (comparer is not null)
            {
                foreach (var bucket in buckets.Where(bucket => comparer.Equals(bucket.Key, key[0])))
                    recordIds.UnionWith(bucket.Value);
                continue;
            }

            var lookup = JsonColdStoreIndexLookup.ForIndex(property, key[0]);
            if (lookup.Kind == JsonColdStoreLookupKind.All)
                return null;

            if (lookup.Kind == JsonColdStoreLookupKind.Key)
            {
                if (buckets.TryGetValue(index.CreateIndexKeyFromValues(lookup.Value), out var ids))
                    recordIds.UnionWith(ids);
            }
            else if (lookup.Kind == JsonColdStoreLookupKind.Range && lookup.Value is { } value)
            {
                recordIds.UnionWith(await ReadRangeRecordIdsAsync(
                        descriptor,
                        index,
                        JsonColdStoreIndexLookup.EqualityRange(value),
                        cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        var (candidateIds, changed) = await WithHandEditsAsync(descriptor, recordIds.ToArray(), cancellationToken)
            .ConfigureAwait(false);
        var names = _session.Records.ListRecordIds(descriptor.EntityName).ToArray();
        var wanted = new HashSet<string>(candidateIds, StringComparer.Ordinal);
        var listed = names.Where(wanted.Contains).ToArray();
        var results = new List<object>();
        foreach (var recordId in listed.Concat(wanted.Except(listed, StringComparer.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await ReadIndexedRecordAsync(descriptor, recordId, changed, cancellationToken)
                .ConfigureAwait(false);
            if (record is not null && DeserializeEntity(record, descriptor) is { } entity)
                results.Add(entity);
        }

        await AddOldLayoutRecordsAsync(descriptor, names, results, cancellationToken).ConfigureAwait(false);
        return results;
    }

    // Records of the old layout have no index to trust and are all read, as for a filter.
    private async Task AddOldLayoutRecordsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyCollection<string> currentIds,
        List<object> results,
        CancellationToken cancellationToken)
    {
        var current = new HashSet<string>(currentIds, StringComparer.Ordinal);
        await foreach (var legacyRecord in _session.LegacyRecords.ReadAllRecordsAsync(descriptor, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (current.Add(legacyRecord.RecordId) && DeserializeEntity(legacyRecord.Payload, descriptor) is { } entity)
                results.Add(entity);
        }
    }
}
