using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed record JsonColdStoreOwnedRecord(
    JsonColdStoreEntityDescriptor Descriptor,
    string RecordId,
    object Instance);

// Owned records belong to their owner and go with it. A save that removes an owner removes the owned records
// stored under its key (also those no tracked object stands for: an owner removed by a stub, or the leftovers
// of an older version), and a save that inserts an owner starts with none of them, so that records of an owner
// that was removed earlier never come back to a new owner of the same key.
internal static class JsonColdStoreOwnedCleanup
{
    internal static bool NeedsCleanup(JsonColdStoreEntityDescriptor descriptor, IUpdateEntry entry) =>
        descriptor.OwnedNavigations.Count > 0
        && (entry.EntityState is EntityState.Deleted or EntityState.Added);

    internal static Task<List<JsonColdStoreOwnedRecord>> FindAsync(
        JsonColdStoreEntityRecordStore store,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityDescriptor ownerDescriptor,
        IReadOnlyList<object?> ownerKeyValues,
        CancellationToken cancellationToken) =>
        FindManyAsync(store, model, ownerDescriptor, [ownerKeyValues.ToArray()], cancellationToken);

    // One pass over each owned type for all the owners of a save.
    internal static async Task<List<JsonColdStoreOwnedRecord>> FindManyAsync(
        JsonColdStoreEntityRecordStore store,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityDescriptor ownerDescriptor,
        IReadOnlyList<object?[]> ownerKeys,
        CancellationToken cancellationToken)
    {
        var found = new List<JsonColdStoreOwnedRecord>();
        foreach (var navigation in ownerDescriptor.OwnedNavigations)
        {
            var target = model.FindEntity(navigation.TargetEntityName) with { IsSharedType = false };
            var foreignKeys = ownerKeys
                .Select(key => navigation.PrincipalKeyPropertyNames
                    .Select(name => key[IndexOf(ownerDescriptor.Key.PropertyNames, name)])
                    .ToArray())
                .ToList();
            var groups = await JsonColdStoreOwnedLoader.ReadByOwnerAsync(
                    store, target, navigation, ownerDescriptor, foreignKeys,
                    JsonColdStoreScanGate.LibraryWork, cancellationToken)
                .ConfigureAwait(false);
            var owned = groups.Values.SelectMany(group => group).ToList();
            foreach (var instance in owned)
                found.Add(new JsonColdStoreOwnedRecord(
                    target,
                    await store.ResolveRecordIdAsync(target, target.Key.GetKeyValues(instance), cancellationToken)
                        .ConfigureAwait(false),
                    instance));

            if (owned.Count > 0)
            {
                found.AddRange(await FindManyAsync(
                        store,
                        model,
                        target,
                        owned.Select(instance => target.Key.GetKeyValues(instance)).ToList(),
                        cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        return found;
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var index = 0; index < names.Count; index++)
        {
            if (string.Equals(names[index], name, StringComparison.Ordinal))
                return index;
        }

        throw new InvalidOperationException($"The key of the owner has no property '{name}'.");
    }
}
