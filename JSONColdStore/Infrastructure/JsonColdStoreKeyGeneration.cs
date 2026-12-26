using System.Globalization;
using JSONColdStore.Storage;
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
// and SaveChanges gives it its number under the writer lock: one more than the highest number ever given to the
// type (the root of its hierarchy), which the store keeps in its counter file. A number is not given again, also
// not after its record was removed or after a transaction was rolled back.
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
            && !property.IsForeignKey()
            // A key the application always sets (ValueGeneratedNever) has no counter and costs nothing.
            && (property.ValueGenerated & ValueGenerated.OnAdd) != 0;
    }

    // Replaces the temporary key values of the added entries. Runs under the writer lock before anything is
    // staged; inside a transaction the store is read as the transaction has left it. The counters are written at
    // once, outside the save's journal: a save that fails or is rolled back leaves a gap.
    internal static async Task AssignAsync(
        JsonColdStoreOptions options,
        IList<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityRecordStore store,
        CancellationToken cancellationToken)
    {
        // Removed records count too: a store without a counter yet must not lose their numbers.
        var keyed = entries
            .Where(entry => entry.EntityState is EntityState.Added or EntityState.Deleted
                && entry.EntityType.FindPrimaryKey() is not null)
            .SelectMany(entry => entry.EntityType.FindPrimaryKey()!.Properties
                .Where(IsGenerated)
                .Select(property => (Entry: entry, Property: property)))
            .ToList();
        if (keyed.Count == 0)
            return;

        var pending = keyed
            .Where(item => item.Entry.EntityState == EntityState.Added && item.Entry.HasTemporaryValue(item.Property))
            .Select(item => (item.Entry, item.Property, Temporary: Number(item.Entry.GetCurrentValue(item.Property))))
            // Owners before their items, whose keys hold the owner's; then the order of adding.
            .OrderBy(item => Depth(item.Entry.EntityType))
            .ThenBy(item => item.Temporary)
            .ToList();
#pragma warning disable EF1001
        var tracked = entries[0].Context.GetService<IStateManager>().Entries.ToList<IUpdateEntry>();
#pragma warning restore EF1001
        var counters = await JsonColdStoreCounters.ReadAsync(options, cancellationToken).ConfigureAwait(false);
        var changed = false;
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entry, property) in keyed.DistinctBy(item => CounterName(item.Property)))
        {
            var name = CounterName(property);
            // Numbers the application set itself, and those of records the context holds.
            var held = tracked
                .Where(other => other.EntityType.GetRootType() == entry.EntityType.GetRootType()
                    && !other.HasTemporaryValue(property))
                .Select(other => Number(other.GetCurrentValue(property)))
                .Append(0L)
                .Max();
            if (!counters.TryGetValue(name, out var counter))
            {
                // No counter yet (a new type, or a store of an older version): the names of all records say.
                var stored = await HighestStoredAsync(model, store, entry, property, cancellationToken)
                    .ConfigureAwait(false);
                counters[name] = (ulong)Math.Max(stored, held);
                listed.Add(name);
                changed = true;
            }
            else if ((ulong)Math.Max(held, 0) > counter)
            {
                counters[name] = (ulong)held;
                changed = true;
            }
        }

        foreach (var (entry, property, _) in pending)
        {
            var name = CounterName(property);
            var next = After((long)counters[name], entry, property);
            // The number is taken after all (a store that an older version wrote to since): read the names.
            if (!listed.Contains(name)
                && await IsTakenAsync(model, store, entry, property, next, cancellationToken).ConfigureAwait(false))
            {
                var stored = await HighestStoredAsync(model, store, entry, property, cancellationToken)
                    .ConfigureAwait(false);
                next = After(Math.Max(next, stored), entry, property);
                listed.Add(name);
            }

            entry.SetStoreGeneratedValue(property, Value(property, next));
            counters[name] = (ulong)next;
            changed = true;
        }

        if (changed)
            await JsonColdStoreCounters.WriteAsync(options, counters, cancellationToken).ConfigureAwait(false);

        ThrowIfATemporaryValueIsLeft(entries, pending.Select(item => item.Temporary).ToHashSet());
    }

    // A removal of records that doesn't come through a save (Repair sets damaged ones aside) would take their
    // numbers with it in a store that has no counter yet. From the record names alone: a damaged record can't be
    // opened. Where the counter file can't be read, nothing is written and the numbers are returned, so that the
    // caller writes them together with the row version once the records are read.
    internal static async Task<IReadOnlyDictionary<string, ulong>?> CreateMissingCountersAsync(
        JsonColdStoreOptions options,
        IModel model,
        JsonColdStoreModelDescriptor descriptors,
        JsonColdStoreDatabaseSession session,
        CancellationToken cancellationToken)
    {
        Dictionary<string, ulong> counters;
        var unreadable = false;
        try
        {
            counters = await JsonColdStoreCounters.ReadAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            counters = new Dictionary<string, ulong>(StringComparer.Ordinal);
            unreadable = true;
        }

        var changed = false;
        foreach (var entityType in model.GetEntityTypes().Where(type => type.BaseType is null))
        {
            foreach (var property in entityType.FindPrimaryKey()?.Properties.Where(IsGenerated) ?? [])
            {
                var name = CounterName(property);
                if (counters.ContainsKey(name))
                    continue;

                var highest = 0L;
                foreach (var type in descriptors.TypesOfHierarchy(descriptors.FindEntity(entityType)))
                {
                    var count = type.Key.PropertyNames.Count;
                    var part = type.Key.PropertyNames.ToList().IndexOf(property.Name);
                    var keyProperty = type.Key.Properties[part];
                    foreach (var recordId in session.Records.ListRecordIds(type.EntityName))
                    {
                        // An exact name holds the key's exact text, of the stored values.
                        string[] parts = !JsonColdStoreNameEncoder.IsExactId(recordId)
                            ? count == 1 ? [recordId] : recordId.Split('\u001F')
                            : JsonColdStoreNameEncoder.TryDecodeExactText(recordId, out var text)
                                ? text.Split('\u001F')
                                : [];
                        if (parts.Length == count && TryReadNumber(keyProperty, parts[part], out var number))
                        {
                            highest = Math.Max(highest, number);
                        }
                    }
                }

                if (highest > 0)
                {
                    counters[name] = (ulong)highest;
                    changed = true;
                }
            }
        }

        if (unreadable)
            return counters;

        if (changed)
            await JsonColdStoreCounters.WriteAsync(options, counters, cancellationToken).ConfigureAwait(false);

        return null;
    }

    // The key's number from its part of a record name. The name of a converted key holds the stored value.
    private static bool TryReadNumber(JsonColdStorePropertyDescriptor property, string text, out long number)
    {
        if (!property.IsConverted)
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

        number = 0;
        try
        {
            var converter = property.Conversion!.Converter;
            var type = Nullable.GetUnderlyingType(converter.ProviderClrType) ?? converter.ProviderClrType;
            object provider = type == typeof(string) ? text
                : type == typeof(byte[]) ? Convert.FromHexString(text)
                : type == typeof(Guid) ? Guid.Parse(text)
                : Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
            number = Number(converter.ConvertFromProvider(provider));
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A name that is not the converter's form says nothing about a number.
            return false;
        }
    }

    // The number after the highest one, or an error that says what to do when the key's type has none.
    private static long After(long highest, IUpdateEntry entry, IProperty property)
    {
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        var end = type == typeof(short) ? short.MaxValue : type == typeof(int) ? int.MaxValue : long.MaxValue;
        if (highest < end)
            return highest + 1;

        var way = type == typeof(long)
            ? "Set the keys in the application (ValueGeneratedNever)."
            : "Use a key of type long, or set the keys in the application (ValueGeneratedNever).";
        throw new InvalidOperationException(
            $"JSONColdStore can't generate a key for '{entry.EntityType.DisplayName()}.{property.Name}': the highest "
            + $"number given or stored is the last one of {type.Name}. {way} Nothing was saved.");
    }

    // A primary key is declared by the root of its hierarchy.
    internal static string CounterName(IReadOnlyProperty property) =>
        $"key:{property.DeclaringType.Name}.{property.Name}";

    private static object Value(IProperty property, long number) =>
        Convert.ChangeType(number, Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType, CultureInfo.InvariantCulture);

    private static async Task<long> HighestStoredAsync(
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityRecordStore store,
        IUpdateEntry entry,
        IProperty property,
        CancellationToken cancellationToken)
    {
        var descriptor = model.FindEntity(entry.EntityType);
        var highest = 0L;
        foreach (var type in model.TypesOfHierarchy(descriptor))
        {
            var part = type.Key.PropertyNames.ToList().IndexOf(property.Name);
            await foreach (var texts in store.ReadKeyTextsAsync(type, cancellationToken).ConfigureAwait(false))
            {
                if (long.TryParse(texts[part], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    highest = Math.Max(highest, number);
            }
        }

        return highest;
    }

    private static async Task<bool> IsTakenAsync(
        JsonColdStoreModelDescriptor model,
        JsonColdStoreEntityRecordStore store,
        IUpdateEntry entry,
        IProperty property,
        long number,
        CancellationToken cancellationToken)
    {
        var keyValues = entry.EntityType.FindPrimaryKey()!.Properties
            .Select(part => part == property ? Value(property, number) : entry.GetCurrentValue(part))
            .ToArray();
        var holding = await store.TypesHoldingKeyAsync(model.FindEntity(entry.EntityType), keyValues, cancellationToken)
            .ConfigureAwait(false);
        return holding.Count > 0;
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

    private static long Number(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static int Depth(IEntityType type)
    {
        var depth = 0;
        for (var ownership = type.FindOwnership(); ownership is not null; ownership = ownership.PrincipalEntityType.FindOwnership())
            depth++;

        return depth;
    }
}
