using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Internal;

namespace JSONColdStore.Infrastructure;

internal sealed record JsonColdStoreOwnedNavigationDescriptor(
    string Name,
    string TargetEntityName,
    Type TargetClrType,
    INavigation Metadata,
    bool IsCollection,
    IReadOnlyList<string> ForeignKeyPropertyNames,
    IReadOnlyList<string> PrincipalKeyPropertyNames)
{
    // What EF can set, works: a property with a private setter, a get-only property over a field, a field.
#pragma warning disable EF1001
    internal void SetReference(object owner, object? value)
    {
        if (Metadata.PropertyInfo?.SetMethod is not null)
            Metadata.PropertyInfo.SetValue(owner, value);
        else if (Metadata.FieldInfo is not null)
            Metadata.FieldInfo.SetValue(owner, value);
        else
            throw new InvalidOperationException($"The owned navigation '{Name}' has no setter and no field to set.");
    }

    internal void SetCollection(object owner, IReadOnlyList<object> values)
    {
        var collection = Metadata.GetCollectionAccessor()!.GetOrCreate(owner, forMaterialization: true);
        JsonColdStoreCollectionAccessor.Fill(collection, Name, TargetClrType, values);
    }
#pragma warning restore EF1001
}

// Owned objects (OwnsOne, OwnsMany, nested) are stored in a folder of their own, one record per object, with
// the owner's key as foreign key. They belong to their owner: every read of an owner loads them, as EF does.
internal static class JsonColdStoreOwnedLoader
{
    // The owned objects that were read from the store. An object the class made itself (a default
    // `Part = new Part()`) was never stored, and is not tracked, as in EF Core.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Loaded = new();

    internal static async Task LoadAsync(
        JsonColdStoreEntityRecordStore store,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object> owners,
        CancellationToken cancellationToken)
    {
        if (owners.Count == 0)
            return;

        // An owner read through its base type may be of a derived type with owned objects of its own.
        foreach (var group in owners.GroupBy(owner => owner.GetType()).ToList())
        {
            var own = group.Key == descriptor.ClrType
                ? descriptor
                : model.Entities.FirstOrDefault(entity => !entity.IsSharedType && entity.ClrType == group.Key);
            if (own is not null && !ReferenceEquals(own, descriptor))
            {
                await LoadAsync(store, model, own, group.ToList(), cancellationToken).ConfigureAwait(false);
                owners = owners.Where(owner => owner.GetType() != group.Key).ToList();
            }
        }

        if (owners.Count == 0 || descriptor.OwnedNavigations.Count == 0)
            return;

        foreach (var navigation in descriptor.OwnedNavigations)
        {
            // An owned type used twice has a shared CLR type, but its instances are of that CLR type.
            var target = model.FindEntity(navigation.TargetEntityName) with { IsSharedType = false };
            var groups = await ReadByOwnerAsync(
                    store,
                    target,
                    navigation,
                    owners.Select(owner => OwnerKey(descriptor, navigation, owner)).ToList(),
                    cancellationToken)
                .ConfigureAwait(false);
            var loaded = new List<object>();
            foreach (var owner in owners)
            {
                var values = OwnerKey(descriptor, navigation, owner);
                if (values.Any(value => value is null) || !groups.TryGetValue(values, out var group))
                    group = [];

                if (navigation.IsCollection)
                {
                    navigation.SetCollection(owner, group);
                    loaded.AddRange(group);
                }
                else if (group.Count > 0)
                {
                    navigation.SetReference(owner, group[0]);
                    loaded.Add(group[0]);
                }
            }

            foreach (var instance in loaded)
                Loaded.TryAdd(instance, instance);

            await LoadAsync(store, model, target, loaded, cancellationToken).ConfigureAwait(false);
        }
    }

    // The owned records of many owners in one pass, in the order of their key, grouped by owner key. Ways, in order:
    // an OwnsOne whose key is the foreign key is read by that key; an item whose key starts with the foreign key is
    // found by the record names, and only those files are opened; any other is read from all records of the type.
    // A declared index on the foreign key is not used (EF's key of an owned item starts with it).
    internal static async Task<Dictionary<object?[], List<object>>> ReadByOwnerAsync(
        JsonColdStoreEntityRecordStore store,
        JsonColdStoreEntityDescriptor target,
        JsonColdStoreOwnedNavigationDescriptor navigation,
        IReadOnlyList<object?[]> ownerKeys,
        CancellationToken cancellationToken)
    {
        var comparer = new KeyValuesComparer();
        var groups = new Dictionary<object?[], List<object>>(comparer);
        var keys = ownerKeys.Where(key => key.All(value => value is not null)).Distinct(comparer).ToList();
        if (keys.Count == 0)
            return groups;

        if (!navigation.IsCollection && target.Key.PropertyNames.SequenceEqual(navigation.ForeignKeyPropertyNames))
        {
            foreach (var key in keys)
            {
                var owned = await store.ReadEntityAsync(
                        target,
                        key.Length == 1 ? key[0]! : key,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (owned is not null)
                    groups[key] = [owned];
            }

            return groups;
        }

        var wanted = new HashSet<object?[]>(keys, comparer);
        var startsWithForeignKey = target.Key.PropertyNames.Take(navigation.ForeignKeyPropertyNames.Count)
            .SequenceEqual(navigation.ForeignKeyPropertyNames);
        var texts = startsWithForeignKey
            ? keys.Select(key => target.Key.CreateRecordIdPrefix(key)).ToHashSet(StringComparer.Ordinal)
            : null;
        var source = texts is not null && texts.All(text => !text.Contains('\u001F'))
            ? store.ScanEntitiesByKeyPrefixAsync(target, texts, navigation.ForeignKeyPropertyNames.Count, cancellationToken)
            : store.ScanEntitiesAsync(target, cancellationToken);
        await foreach (var owned in source.ConfigureAwait(false))
        {
            var values = navigation.ForeignKeyPropertyNames
                .Select(name => target.FindProperty(name).GetValue(owned))
                .ToArray();
            if (values.Any(value => value is null) || !wanted.Contains(values))
                continue;

            if (!groups.TryGetValue(values, out var group))
                groups[values] = group = [];
            group.Add(owned);
        }

        foreach (var list in groups.Values)
            list.Sort((left, right) => CompareKeys(target.Key.GetKeyValues(left), target.Key.GetKeyValues(right)));

        return groups;
    }

    // Tracks the owned objects of a newly tracked owner, with their shadow keys, so that a change, a
    // replacement or a removal of one of them, or of the owner, is saved. Other navigations are left alone.
    internal static void Track(DbContext context, object owner, JsonColdStoreEntityDescriptor descriptor)
    {
        if (!descriptor.HasOwnedNavigationsHereOrBelow)
            return;

        context.ChangeTracker.TrackGraph(owner, 0, node =>
        {
            if (node.InboundNavigation is not null && node.InboundNavigation is not INavigation { ForeignKey.IsOwnership: true })
                return false;
            if (node.Entry.State != EntityState.Detached)
                return true;
            if (!Loaded.TryGetValue(node.Entry.Entity, out _))
                return false;

            foreach (var property in node.Entry.Metadata.GetProperties().Where(property => property.IsShadowProperty()))
            {
                if (JsonColdStoreShadowPropertyStore.TryGet(node.Entry.Entity, property.Name, out var value))
                    node.Entry.Property(property.Name).CurrentValue = value;
            }

            node.Entry.State = EntityState.Unchanged;
            return true;
        });
    }

    // Files are read by name, where "10" comes before "2": owned objects are listed in the order of their key.
    private static int CompareKeys(object?[] left, object?[] right)
    {
        for (var index = 0; index < left.Length && index < right.Length; index++)
        {
            var a = left[index];
            var b = right[index];
            var result = a is null || b is null
                ? (a is null ? 0 : 1) - (b is null ? 0 : 1)
                : a is string textA && b is string textB
                    ? string.CompareOrdinal(textA, textB)
                    : a.GetType() == b.GetType() && a is IComparable comparable
                        ? comparable.CompareTo(b)
                        : string.CompareOrdinal(
                            Convert.ToString(a, CultureInfo.InvariantCulture),
                            Convert.ToString(b, CultureInfo.InvariantCulture));
            if (result != 0)
                return result;
        }

        return 0;
    }

    private static object?[] OwnerKey(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreOwnedNavigationDescriptor navigation,
        object owner) =>
        navigation.PrincipalKeyPropertyNames
            .Select(name => descriptor.FindProperty(name).GetValue(owner))
            .ToArray();

    // Values are the same by what EF Core's key comparison says, not by their text (a DateTime's text has no milliseconds).
    internal sealed class KeyValuesComparer : IEqualityComparer<object?[]>
    {
        public bool Equals(object?[]? left, object?[]? right) =>
            left is not null && right is not null && left.Length == right.Length
            && left.Zip(right).All(pair => JsonColdStoreValueComparer.ValuesEqual(pair.First, pair.Second));

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
            {
                hash.Add(value is null
                    ? 0
                    : JsonColdStoreKeyDescriptor.ReadsBackExactly(value.GetType())
                        ? System.Collections.StructuralComparisons.StructuralEqualityComparer.GetHashCode(value)
                        : Convert.ToString(value, CultureInfo.InvariantCulture)?.GetHashCode() ?? 0);
            }

            return hash.ToHashCode();
        }
    }
}
