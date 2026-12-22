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
        && (entry.EntityState == EntityState.Deleted || JsonColdStoreDatabase.IsInsert(entry));

    internal static async Task<List<JsonColdStoreOwnedRecord>> FindAsync(
        JsonColdStoreEntityRecordStore store,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityDescriptor ownerDescriptor,
        IReadOnlyList<object?> ownerKeyValues,
        CancellationToken cancellationToken)
    {
        var found = new List<JsonColdStoreOwnedRecord>();
        if (ownerKeyValues.Any(value => value is null))
            return found;

        foreach (var navigation in ownerDescriptor.OwnedNavigations)
        {
            var target = model.FindEntity(navigation.TargetEntityName) with { IsSharedType = false };
            var keyValues = navigation.PrincipalKeyPropertyNames
                .Select(name => ownerKeyValues[IndexOf(ownerDescriptor.Key.PropertyNames, name)])
                .ToArray();
            var owned = new List<object>();
            if (!navigation.IsCollection && target.Key.PropertyNames.SequenceEqual(navigation.ForeignKeyPropertyNames))
            {
                if (store.RecordExists(target, target.Key.CreateRecordIdFromValues(keyValues)))
                {
                    var one = await store.ReadEntityAsync(
                            target,
                            keyValues.Length == 1 ? keyValues[0]! : keyValues,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (one is not null)
                        owned.Add(one);
                }
            }
            else
            {
                await foreach (var record in store.ScanEntitiesAsync(target, cancellationToken).ConfigureAwait(false))
                {
                    var foreignKey = navigation.ForeignKeyPropertyNames
                        .Select(name => target.FindProperty(name).GetValue(record))
                        .ToArray();
                    if (foreignKey.Length == keyValues.Length
                        && foreignKey.Zip(keyValues).All(pair => JsonColdStoreValueComparer.ValuesEqual(pair.First, pair.Second)))
                    {
                        owned.Add(record);
                    }
                }
            }

            foreach (var instance in owned)
            {
                found.Add(new JsonColdStoreOwnedRecord(target, target.CreateRecordIdFromEntity(instance), instance));
                found.AddRange(await FindAsync(
                        store,
                        model,
                        target,
                        target.Key.GetKeyValues(instance),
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
