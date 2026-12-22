using System.Buffers.Binary;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

// A save that changes or deletes a record is refused when the record isn't stored, and, for a type with
// concurrency tokens (IsConcurrencyToken, IsRowVersion), when the stored record no longer has the token values
// that the context read. In a plain store a save is also refused, with or without tokens, when somebody changed the
// record's file by hand since the context read it.
internal static class JsonColdStoreConcurrencyTokens
{
    // IsRowVersion: the provider gives the property a new value at every save.
    internal static bool IsGenerated(IReadOnlyProperty property) =>
        property.IsConcurrencyToken && property.ValueGenerated == ValueGenerated.OnAddOrUpdate;

    // Runs under the writer lock before anything is staged: every entry is compared first, so that a
    // conflict leaves the store (and a transaction) as it was. Then the row versions get their new values.
    internal static async Task ApplyAsync(
        JsonColdStoreOptions options,
        IList<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        CancellationToken cancellationToken)
    {
        var records = new Dictionary<IUpdateEntry, object>();
        var conflicts = new List<IUpdateEntry>();
        var described = new List<string>();
        foreach (var entry in entries)
        {
            // An owned object replaced by another with the same key is an Added entry; the values that were
            // read are with the Deleted entry it shares the identity with.
            var read = entry.EntityState switch
            {
                EntityState.Modified or EntityState.Deleted => entry,
                EntityState.Added => entry.SharedIdentityEntry,
                _ => null,
            };
            if (read is null)
                continue;

            var tokens = read.EntityType.GetFlattenedProperties().Where(property => property.IsConcurrencyToken).ToArray();
            var descriptor = modelDescriptor.FindEntity(read.EntityType);
            var instance = read.ToEntityEntry().Entity;
            var key = descriptor.Key.GetKeyValues(instance, read);
            var handEdited = entityStore.TracksHandEdits
                && JsonColdStoreReadState.TryGet(instance, out var readHash)
                && await entityStore.IsChangedByHandSinceAsync(
                        descriptor,
                        key,
                        readHash!,
                        entry.EntityState == EntityState.Deleted,
                        cancellationToken)
                    .ConfigureAwait(false);
            if (tokens.Length == 0 && !handEdited)
            {
                // Only that it is there: a record that can't be read can still be replaced or removed.
                if (await entityStore.IsStoredAsync(descriptor, key, cancellationToken)
                        .ConfigureAwait(false))
                {
                    continue;
                }

                conflicts.Add(entry);
                described.Add($"'{descriptor.EntityName}' with key {descriptor.Key.DescribeKey(key)}"
                    + await entityStore.DescribeNameHolderAsync(descriptor, key, cancellationToken).ConfigureAwait(false));
                continue;
            }

            object? record;
            try
            {
                record = await entityStore.ReadOwnEntityAsync(
                        descriptor,
                        key.Length == 1 ? key[0]! : key,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException) when (handEdited)
            {
                record = null;
            }

            // A hand edit that left every value as this context has it (only the layout changed, or the context
            // read the values again) loses nothing.
            if (record is not null
                && tokens.All(token => Unchanged(descriptor, record, token, read.GetOriginalValue(token)))
                && (!handEdited || read.EntityType.GetFlattenedProperties()
                    .All(property => Unchanged(descriptor, record, property, read.GetOriginalValue(property)))))
            {
                records[entry] = record;
                continue;
            }

            conflicts.Add(entry);
            described.Add($"'{descriptor.EntityName}' with key {descriptor.Key.DescribeKey(key)}");
        }

        if (conflicts.Count > 0)
        {
            throw new DbUpdateConcurrencyException(
                "The JSONColdStore records were changed or deleted since they were read: "
                + string.Join(", ", described) + ". Nothing was saved.",
                conflicts);
        }

        // The stored row versions of the records this save changes or deletes: the new number is above them,
        // and above the number of every record that was deleted before.
        var seen = 0UL;
        var numbered = false;
        foreach (var (entry, record) in records)
        {
            var type = entry.EntityType;
            foreach (var property in type.GetProperties().Where(IsGenerated))
            {
                var number = NumberOf(ReadStored(modelDescriptor.FindEntity(type), record, property));
                seen = Math.Max(seen, number);
                numbered |= number > 0;
            }
        }

        var generated = entries
            .Where(entry => entry.EntityState is EntityState.Added or EntityState.Modified)
            .SelectMany(entry => entry.EntityType.GetProperties().Where(IsGenerated).Select(property => (entry, property)))
            .ToList();
        foreach (var (_, property) in generated)
        {
            ThrowIfNotSupported(property.ClrType);
            numbered |= (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) != typeof(Guid);
        }

        var next = numbered
            ? await JsonColdStoreCounters.IssueRowVersionAsync(options, seen, cancellationToken).ConfigureAwait(false)
            : 0UL;
        foreach (var (entry, property) in generated)
            entry.SetStoreGeneratedValue(property, Version(property.ClrType, next));
    }

    // The number a stored row version stands for; 0 for none, and for a Guid.
    internal static ulong NumberOf(object? version) =>
        version switch
        {
            ulong number => number,
            long number and > 0 => (ulong)number,
            byte[] { Length: 8 } bytes => BinaryPrimitives.ReadUInt64BigEndian(bytes),
            _ => 0UL,
        };

    // byte[8] (big endian), ulong and long hold the number; a Guid is a new one.
    internal static object Version(Type clrType, ulong number)
    {
        ThrowIfNotSupported(clrType);
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (type == typeof(Guid))
            return Guid.NewGuid();
        if (type == typeof(ulong))
            return number;
        if (type == typeof(long))
            return checked((long)number);

        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, number);
        return bytes;
    }

    private static void ThrowIfNotSupported(Type clrType)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (type != typeof(Guid) && type != typeof(ulong) && type != typeof(long) && type != typeof(byte[]))
        {
            throw new NotSupportedException(
                $"JSONColdStore EF provider support is incomplete: a row version of type {type.Name} is not supported. "
                + "Use byte[], ulong, long or Guid, or a concurrency token that the application sets itself.");
        }
    }

    // ExecuteUpdate: as a database does it, a changed row has a new row version.
    internal static async Task RenewAsync(
        JsonColdStoreOptions options,
        IReadOnlyList<(object Entity, JsonColdStoreEntityDescriptor Descriptor)> rows,
        CancellationToken cancellationToken)
    {
        var versions = rows
            .SelectMany(row => row.Descriptor.Properties
                .Where(property => property.Metadata is { } metadata && IsGenerated(metadata))
                .Select(property => (row.Entity, property)))
            .ToList();
        if (versions.Count == 0)
            return;

        foreach (var (_, property) in versions)
            ThrowIfNotSupported(property.ClrType);

        var seen = versions.Max(version => NumberOf(version.property.GetValue(version.Entity)));
        var next = await JsonColdStoreCounters.IssueRowVersionAsync(options, seen, cancellationToken).ConfigureAwait(false);
        foreach (var (entity, property) in versions)
            property.SetValue(entity, Version(property.ClrType, next));
    }

    // The value read back equals the one the context has, or both are stored as the same value: a converter may
    // round or otherwise change a value on the way, and the context still holds what it saved.
    private static bool Unchanged(JsonColdStoreEntityDescriptor descriptor, object record, IProperty token, object? original)
    {
        var stored = ReadStored(descriptor, record, token);
        if (Same(token, stored, original))
            return true;

        if (token.DeclaringType is IComplexType || descriptor.FindProperty(token.Name) is not { IsConverted: true } property)
            return false;

        var left = property.ToStored(stored);
        var right = property.ToStored(original);
        return left is byte[] bytes && right is byte[] others
            ? bytes.AsSpan().SequenceEqual(others)
            : Equals(left, right);
    }

    private static object? ReadStored(JsonColdStoreEntityDescriptor descriptor, object record, IProperty property) =>
        property.DeclaringType is IComplexType complex
            ? ReadMember(ReadComplex(record, complex), property)
            : descriptor.FindProperty(property.Name).GetValue(record);

    private static object? ReadComplex(object record, IComplexType complex)
    {
        var declaring = complex.ComplexProperty.DeclaringType;
        var owner = declaring is IComplexType outer ? ReadComplex(record, outer) : record;
        return ReadMember(owner, complex.ComplexProperty);
    }

    private static object? ReadMember(object? instance, IPropertyBase member) =>
        instance is null ? null
        : member.PropertyInfo is { } property ? property.GetValue(instance)
        : member.FieldInfo?.GetValue(instance);

    private static bool Same(IProperty property, object? stored, object? read) =>
        stored is byte[] left && read is byte[] right
            ? left.AsSpan().SequenceEqual(right)
            : property.GetValueComparer().Equals(stored, read);
}
