using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace JSONColdStore.Infrastructure;

// Generated int, long and short keys (Guid keys use EF's own generator). Among them the Id of an OwnsMany item
// without a key of its own. As with a database that numbers rows itself: an added entry has a temporary value,
// and SaveChanges gives it its number under the writer lock, one more than the highest number stored or tracked
// (for an owned item: of its owner). The number of a record that was removed is given again when no higher one
// is left; not giving it again would need the highest number to be stored somewhere.
internal sealed class JsonColdStoreValueGeneratorSelector(ValueGeneratorSelectorDependencies dependencies)
    : ValueGeneratorSelector(dependencies)
{
    protected override ValueGenerator? FindForType(IProperty property, ITypeBase typeBase, Type clrType)
    {
        if (JsonColdStoreKeyGeneration.IsGenerated(property))
            return new JsonColdStoreTemporaryKeyGenerator(Nullable.GetUnderlyingType(clrType) ?? clrType);

        return base.FindForType(property, typeBase, clrType);
    }
}

// Temporary values rise in the order the entries were added.
internal sealed class JsonColdStoreTemporaryKeyGenerator(Type type) : ValueGenerator
{
    private int _added;

    public override bool GeneratesTemporaryValues => true;

    protected override object? NextValue(EntityEntry entry)
    {
        var added = Interlocked.Increment(ref _added);
        var value = type == typeof(short)
            ? short.MinValue + (added % 30000)
            : (long)int.MinValue + added;
        return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }
}

internal static class JsonColdStoreKeyGeneration
{
    internal static bool IsGenerated(IReadOnlyProperty property)
    {
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        return (type == typeof(int) || type == typeof(long) || type == typeof(short))
            && property.IsPrimaryKey()
            && !property.IsForeignKey();
    }

    // Replaces the temporary key values of the added entries. Runs under the writer lock before anything is
    // staged; inside a transaction the store is read as the transaction has left it.
    internal static async Task AssignAsync(
        IList<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityRecordStore store,
        CancellationToken cancellationToken)
    {
        var pending = entries
            .Where(entry => entry.EntityState == EntityState.Added && entry.EntityType.FindPrimaryKey() is not null)
            .SelectMany(entry => entry.EntityType.FindPrimaryKey()!.Properties
                .Where(property => IsGenerated(property) && entry.HasTemporaryValue(property))
                .Select(property => (
                    Entry: entry,
                    Property: property,
                    Temporary: Number(entry.GetCurrentValue(property)))))
            // Owners before their items, whose numbers are counted per owner; then the order of adding.
            .OrderBy(item => Depth(item.Entry.EntityType))
            .ThenBy(item => item.Temporary)
            .ToList();
        if (pending.Count == 0)
            return;

#pragma warning disable EF1001
        var tracked = entries[0].Context.GetService<IStateManager>().Entries.ToList<IUpdateEntry>();
#pragma warning restore EF1001
        var comparer = new JsonColdStoreOwnedLoader.KeyValuesComparer();
        var highest = new Dictionary<(string Type, string Property), Dictionary<object?[], long>>();
        foreach (var (entry, property, _) in pending)
        {
            // Unique among the items of one owner; any other key among all types of its hierarchy.
            var key = entry.EntityType.FindPrimaryKey()!;
            var ownership = entry.EntityType.FindOwnership();
            var scope = key.Properties
                .Where(part => ownership is not null && ownership.Properties.Contains(part))
                .ToArray();
            var group = (
                Type: ownership is null ? entry.EntityType.GetRootType().Name : entry.EntityType.Name,
                property.Name);
            if (!highest.TryGetValue(group, out var numbers))
            {
                highest[group] = numbers = new Dictionary<object?[], long>(comparer);
                var descriptor = model.FindEntity(entry.EntityType);
                var types = ownership is null ? model.TypesOfHierarchy(descriptor) : [descriptor];
                var scopeNames = scope.Select(part => part.Name).ToArray();
                foreach (var type in types)
                {
                    var names = type.Key.PropertyNames.ToList();
                    var part = names.IndexOf(property.Name);
                    var scopeParts = scopeNames.Select(name => names.IndexOf(name)).ToArray();
                    await foreach (var texts in store.ReadKeyTextsAsync(type, cancellationToken).ConfigureAwait(false))
                    {
                        if (long.TryParse(texts[part], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                            Raise(numbers, scopeParts.Select(index => (object?)texts[index]).ToArray(), number);
                    }
                }

                // Numbers the application set itself, and those of records the context still holds.
                foreach (var other in tracked)
                {
                    if (ownership is null
                        ? other.EntityType.GetRootType() != entry.EntityType.GetRootType()
                        : other.EntityType != entry.EntityType)
                    {
                        continue;
                    }

                    if (!other.HasTemporaryValue(property))
                        Raise(numbers, Scope(other, scope), Number(other.GetCurrentValue(property)));
                }
            }

            var scopeValues = Scope(entry, scope);
            var next = checked((numbers.TryGetValue(scopeValues, out var last) ? last : 0) + 1);
            numbers[scopeValues] = next;
            entry.SetStoreGeneratedValue(
                property,
                Convert.ChangeType(next, Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType, CultureInfo.InvariantCulture));
        }

        ThrowIfATemporaryValueIsLeft(entries, pending.Select(item => item.Temporary).ToHashSet());
    }

    // EF writes the number on to the foreign keys that refer to it. Nothing is saved if one still has the
    // temporary value.
    private static void ThrowIfATemporaryValueIsLeft(IEnumerable<IUpdateEntry> entries, HashSet<long> replaced)
    {
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified))
                continue;

            foreach (var property in entry.EntityType.GetProperties().Where(property => property.IsForeignKey()))
            {
                if (entry.GetCurrentValue(property) is int or long or short
                    && replaced.Contains(Number(entry.GetCurrentValue(property))))
                {
                    throw new InvalidOperationException(
                        $"JSONColdStore could not give '{entry.EntityType.DisplayName()}.{property.Name}' the generated "
                        + "key it refers to. Nothing was saved.");
                }
            }
        }
    }

    // The owner key as the text a record name has for it.
    private static object?[] Scope(IUpdateEntry entry, IReadOnlyList<IProperty> scope) =>
        scope.Select(part => (object?)JsonColdStoreKeyDescriptor.CreateRecordIdPart(part.Name, entry.GetCurrentValue(part)))
            .ToArray();

    private static void Raise(Dictionary<object?[], long> numbers, object?[] scope, long number)
    {
        if (!numbers.TryGetValue(scope, out var highest) || number > highest)
            numbers[scope] = number;
    }

    private static long Number(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static int Depth(IEntityType type)
    {
        var depth = 0;
        for (var ownership = type.FindOwnership(); ownership is not null; ownership = ownership.PrincipalEntityType.FindOwnership())
            depth++;

        return depth;
    }
}
