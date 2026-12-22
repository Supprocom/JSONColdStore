using System.Collections.Immutable;

namespace JSONColdStore.Storage;

/// <summary>
/// A hash document that a transaction's batch holds parsed. It never changes: a save replaces it in its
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
