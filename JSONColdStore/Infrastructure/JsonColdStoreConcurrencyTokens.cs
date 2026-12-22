using System.Buffers.Binary;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

// Concurrency tokens (IsConcurrencyToken, IsRowVersion): a save that changes or deletes a record is refused when
// the record isn't stored any more, or no longer has the token values that the context read.
internal static class JsonColdStoreConcurrencyTokens
{
    // IsRowVersion: the provider gives the property a new value at every save.
    internal static bool IsGenerated(IReadOnlyProperty property) =>
        property.IsConcurrencyToken && property.ValueGenerated == ValueGenerated.OnAddOrUpdate;

    internal static bool AreAnyIn(IList<IUpdateEntry> entries) =>
        entries.Any(entry => entry.EntityType.GetProperties().Any(property => property.IsConcurrencyToken));

    // Runs under the writer lock before anything is staged: every entry is compared first, so that a
    // conflict leaves the store (and a transaction) as it was. Then the row versions get their new values.
    // In a transaction, a record that an earlier save of it queued is compared as that save left it.
    internal static async Task ApplyAsync(
        JsonColdStoreOptions options,
        IList<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor,
        JsonColdStoreEntityRecordStore entityStore,
        JsonColdStoreTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var records = new Dictionary<IUpdateEntry, object>();
        var conflicts = new List<IUpdateEntry>();
        var described = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Modified or EntityState.Deleted))
                continue;

            var tokens = entry.EntityType.GetProperties().Where(property => property.IsConcurrencyToken).ToArray();
            if (tokens.Length == 0)
                continue;

            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var entity = entry.ToEntityEntry().Entity;
            var key = descriptor.Key.Properties.Select(property => property.GetValue(entity, entry)).ToArray();
            object? record;
            if (transaction?.FindQueued(descriptor.EntityName, descriptor.CreateRecordIdFromEntity(entity, entry))
                is { } queued)
            {
                record = queued is JsonColdStoreTransactionalWrite write
                    ? JsonColdStoreEntityRecordStore.DeserializeEntity(write.Payload, descriptor)
                    : null;
            }
            else
            {
                record = await entityStore.ReadEntityAsync(
                        descriptor,
                        key.Length == 1 ? key[0]! : key,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (record is not null
                && tokens.All(token => Same(token, ReadStored(descriptor, record, token), entry.GetOriginalValue(token))))
            {
                records[entry] = record;
                continue;
            }

            conflicts.Add(entry);
            described.Add($"'{descriptor.EntityName}' with key " + (JsonColdStoreSensitiveData.IsShown(entry.ToEntityEntry().Context)
                ? string.Join(", ", key)
                : "{'" + string.Join("', '", descriptor.Key.PropertyNames) + "'} (EnableSensitiveDataLogging shows the value)"));
        }

        if (conflicts.Count > 0)
        {
            throw new DbUpdateConcurrencyException(
                "The JSONColdStore records were changed or deleted since they were read: "
                + string.Join("; ", described) + ". Nothing was saved.",
                conflicts);
        }

        // The stored row versions of the records this save changes or deletes: the new number is above them,
        // and above the number of every record that was deleted before.
        var seen = 0UL;
        var numbered = false;
        foreach (var (entry, record) in records)
        {
            foreach (var property in entry.EntityType.GetProperties().Where(IsGenerated))
            {
                var number = NumberOf(ReadStored(modelDescriptor.FindEntity(entry.EntityType), record, property));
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

    // ExecuteUpdate: as a database does it, a changed row has a new row version.
    internal static async Task RenewAsync(
        JsonColdStoreOptions options,
        IReadOnlyList<object> entities,
        JsonColdStoreEntityDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var versions = descriptor.Properties
            .Where(property => property.Metadata is { } metadata && IsGenerated(metadata))
            .ToArray();
        if (versions.Length == 0 || entities.Count == 0)
            return;

        foreach (var property in versions)
            ThrowIfNotSupported(property.ClrType);

        var seen = entities.Max(entity => versions.Max(property => NumberOf(property.GetValue(entity))));
        var next = await JsonColdStoreCounters.IssueRowVersionAsync(options, seen, cancellationToken).ConfigureAwait(false);
        foreach (var entity in entities)
        {
            foreach (var property in versions)
                property.SetValue(entity, Version(property.ClrType, next));
        }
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
    private static object Version(Type clrType, ulong number)
    {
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

    private static object? ReadStored(JsonColdStoreEntityDescriptor descriptor, object record, IProperty property) =>
        descriptor.FindProperty(property.Name).GetValue(record);

    private static bool Same(IProperty property, object? stored, object? read) =>
        stored is byte[] left && read is byte[] right
            ? left.AsSpan().SequenceEqual(right)
            : property.GetValueComparer().Equals(stored, read);
}
