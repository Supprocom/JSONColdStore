using System.Buffers.Binary;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

// Concurrency tokens (IsConcurrencyToken, IsRowVersion): a save that changes or deletes a record is refused when
// the stored record no longer has the token values that the context read.
internal static class JsonColdStoreConcurrencyTokens
{
    // IsRowVersion: the provider gives the property a new value at every save.
    internal static bool IsGenerated(IReadOnlyProperty property) =>
        property.IsConcurrencyToken && property.ValueGenerated == ValueGenerated.OnAddOrUpdate;

    // Runs under the writer lock before anything is staged: every entry is compared first, so that a
    // conflict leaves the store (and a transaction) as it was. Then the row versions get their new values.
    internal static async Task ApplyAsync(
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
            if (tokens.Length == 0)
                continue;

            var descriptor = modelDescriptor.FindEntity(read.EntityType);
            var key = descriptor.Key.GetKeyValues(read.ToEntityEntry().Entity, read);
            var record = await entityStore.ReadOwnEntityAsync(
                    descriptor,
                    key.Length == 1 ? key[0]! : key,
                    cancellationToken)
                .ConfigureAwait(false);
            if (record is not null
                && tokens.All(token => Same(token, ReadStored(descriptor, record, token), read.GetOriginalValue(token))))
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

        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified))
                continue;

            foreach (var property in entry.EntityType.GetProperties().Where(IsGenerated))
            {
                var current = records.TryGetValue(entry, out var record)
                    ? ReadStored(modelDescriptor.FindEntity(entry.EntityType), record, property)
                    : null;
                entry.SetStoreGeneratedValue(property, NextVersion(property.ClrType, current));
            }
        }
    }

    // byte[8] (big endian), ulong and long count up from the stored number; a Guid is a new one.
    internal static object NextVersion(Type clrType, object? current)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (type == typeof(Guid))
            return Guid.NewGuid();
        if (type == typeof(ulong))
            return unchecked((current is ulong number ? number : 0UL) + 1);
        if (type == typeof(long))
            return unchecked((current is long number ? number : 0L) + 1);
        if (type == typeof(byte[]))
        {
            var next = new byte[8];
            var number = current is byte[] { Length: 8 } bytes ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : 0UL;
            BinaryPrimitives.WriteUInt64BigEndian(next, unchecked(number + 1));
            return next;
        }

        throw new NotSupportedException(
            $"JSONColdStore EF provider support is incomplete: a row version of type {type.Name} is not supported. "
            + "Use byte[], ulong, long or Guid, or a concurrency token that the application sets itself.");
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
