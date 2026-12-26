using System.Collections.Immutable;

namespace JSONColdStore.Storage;

/// <summary>
/// A hash or index document that a transaction's batch holds parsed. It never changes: a save replaces it in its
/// own copy of the batch, so a refused save or a rollback drops the change with that copy. It is written out
/// once, when the batch is committed.
/// </summary>
internal interface IJsonColdStoreBatchDocument
{
    /// <summary>The bytes of the file, as the store would have written them at once.</summary>
    byte[] ToFileBytes(string[] target);
}

/// <summary>A held <c>hashes.json</c>.</summary>
internal sealed class JsonColdStoreHeldHashes(
    JsonColdStoreHashStore store,
    ImmutableSortedDictionary<string, string> hashes) : IJsonColdStoreBatchDocument
{
    internal ImmutableSortedDictionary<string, string> Hashes { get; } = hashes;

    internal JsonColdStoreHeldHashes With(ImmutableSortedDictionary<string, string> changed) => new(store, changed);

    public byte[] ToFileBytes(string[] target) => store.Serialize(target, Hashes);
}

/// <summary>
/// A held index file: the record ids of each value, and for each record id the values it stands under, so that a
/// change doesn't look through every value.
/// </summary>
internal sealed class JsonColdStoreHeldIndex : IJsonColdStoreBatchDocument
{
    private readonly JsonColdStoreIndexStore _store;
    private readonly ImmutableSortedDictionary<string, ImmutableSortedSet<string>> _buckets;
    private readonly ImmutableDictionary<string, ImmutableList<string>> _keysByRecordId;

    private JsonColdStoreHeldIndex(
        JsonColdStoreIndexStore store,
        ImmutableSortedDictionary<string, ImmutableSortedSet<string>> buckets,
        ImmutableDictionary<string, ImmutableList<string>> keysByRecordId)
    {
        _store = store;
        _buckets = buckets;
        _keysByRecordId = keysByRecordId;
    }

    internal static JsonColdStoreHeldIndex From(JsonColdStoreIndexStore store, JsonColdStoreIndexDocument document)
    {
        var buckets = ImmutableSortedDictionary.CreateBuilder<string, ImmutableSortedSet<string>>(StringComparer.Ordinal);
        var keys = ImmutableDictionary.CreateBuilder<string, ImmutableList<string>>(StringComparer.Ordinal);
        foreach (var (key, recordIds) in document.Buckets)
        {
            if (recordIds.Count == 0)
                continue;

            var set = ImmutableSortedSet.CreateRange(StringComparer.Ordinal, recordIds);
            buckets[key] = set;
            foreach (var recordId in set)
            {
                if (recordId is null)
                    continue;

                keys[recordId] = keys.TryGetValue(recordId, out var held) ? held.Add(key) : [key];
            }
        }

        return new JsonColdStoreHeldIndex(store, buckets.ToImmutable(), keys.ToImmutable());
    }

    internal JsonColdStoreHeldIndex Without(string recordId)
    {
        if (!_keysByRecordId.TryGetValue(recordId, out var keys))
            return this;

        var buckets = _buckets;
        foreach (var key in keys)
        {
            var remaining = buckets[key].Remove(recordId);
            buckets = remaining.Count == 0 ? buckets.Remove(key) : buckets.SetItem(key, remaining);
        }

        return new JsonColdStoreHeldIndex(_store, buckets, _keysByRecordId.Remove(recordId));
    }

    /// <summary>The record moved to the value: it stands under this one only.</summary>
    internal JsonColdStoreHeldIndex With(string indexKey, string recordId)
    {
        var without = Without(recordId);
        var set = without._buckets.TryGetValue(indexKey, out var bucket)
            ? bucket
            : ImmutableSortedSet.Create<string>(StringComparer.Ordinal);
        return new JsonColdStoreHeldIndex(
            _store,
            without._buckets.SetItem(indexKey, set.Add(recordId)),
            without._keysByRecordId.SetItem(recordId, [indexKey]));
    }

    internal string[] RecordIds(string indexKey) =>
        _buckets.TryGetValue(indexKey, out var bucket) ? [.. bucket] : [];

    /// <summary>A copy of the whole document, in the order it is written.</summary>
    internal JsonColdStoreIndexDocument ToDocument() =>
        new(_buckets.ToDictionary(pair => pair.Key, pair => pair.Value.ToList(), StringComparer.Ordinal));

    public byte[] ToFileBytes(string[] target) => _store.Serialize(target, ToDocument());
}
