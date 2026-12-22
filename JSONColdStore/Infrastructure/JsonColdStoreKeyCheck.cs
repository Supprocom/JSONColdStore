using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal enum JsonColdStoreKeyedKind
{
    Insert,
    Update,
    Delete,
}

/// <summary>One change whose key may share its record name with another key (see NeedsCheck).</summary>
internal sealed record JsonColdStoreKeyedOperation(
    JsonColdStoreEntityDescriptor Descriptor,
    string RecordId,
    IReadOnlyList<object?> KeyValues,
    JsonColdStoreKeyedKind Kind,
    IUpdateEntry? Entry);

/// <summary>
/// Two different keys can have one record name (the key's text). A save never mixes them up: it throws
/// before anything is written. Keys whose text is exact (the allow-list in the key descriptor) never get here.
/// </summary>
internal static class JsonColdStoreKeyCheck
{
    internal static List<JsonColdStoreKeyedOperation> Collect(
        IEnumerable<IUpdateEntry> entries,
        JsonColdStoreModelDescriptor modelDescriptor)
    {
        var operations = new List<JsonColdStoreKeyedOperation>();
        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var descriptor = modelDescriptor.FindEntity(entry.EntityType);
            var operation = Create(
                descriptor,
                entry.ToEntityEntry().Entity,
                entry,
                entry.EntityState switch
                {
                    EntityState.Added => JsonColdStoreKeyedKind.Insert,
                    EntityState.Deleted => JsonColdStoreKeyedKind.Delete,
                    _ => JsonColdStoreKeyedKind.Update,
                });
            if (operation is not null)
                operations.Add(operation);
        }

        return operations;
    }

    // Null for a key that needs no check, and nothing is computed for it.
    internal static JsonColdStoreKeyedOperation? Create(
        JsonColdStoreEntityDescriptor descriptor,
        object entity,
        IUpdateEntry? entry,
        JsonColdStoreKeyedKind kind)
    {
        if (!descriptor.Key.CanNeedCheck)
            return null;

        var keyValues = descriptor.Key.GetKeyValues(entity, entry);
        return descriptor.Key.NeedsCheck(keyValues)
            ? new JsonColdStoreKeyedOperation(
                descriptor,
                descriptor.Key.CreateRecordIdFromValues(keyValues),
                keyValues,
                kind,
                entry)
            : null;
    }

    internal static JsonColdStoreKeyedOperation? FromOperation(JsonColdStoreTransactionalOperation operation) =>
        operation.KeyValues is null
            ? null
            : new JsonColdStoreKeyedOperation(
                operation.Descriptor,
                operation.RecordId,
                operation.KeyValues,
                operation switch
                {
                    JsonColdStoreTransactionalWrite { IsInsert: true } => JsonColdStoreKeyedKind.Insert,
                    JsonColdStoreTransactionalWrite => JsonColdStoreKeyedKind.Update,
                    _ => JsonColdStoreKeyedKind.Delete,
                },
                operation.Entry);

    // Different keys with one record name in the same save, or the same transaction: no I/O.
    // Only the operations from firstOfThisSave on belong to the save being made; the others are named
    // by key alone, because their entries are from earlier saves.
    internal static void ThrowIfNameIsShared(
        IReadOnlyList<JsonColdStoreKeyedOperation> operations,
        int firstOfThisSave = 0)
    {
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            var name = operation.Descriptor.EntityName + "\u001F" + operation.RecordId;
            if (!first.TryGetValue(name, out var firstIndex))
            {
                first[name] = index;
                continue;
            }

            var other = operations[firstIndex];
            if (operation.Descriptor.Key.KeysEqual(operation.KeyValues, other.KeyValues))
                continue;

            if (index < firstOfThisSave)
                continue;

            var entries = new List<IUpdateEntry>();
            if (firstIndex >= firstOfThisSave && other.Entry is not null)
                entries.Add(other.Entry);
            if (operation.Entry is not null)
                entries.Add(operation.Entry);

            throw new DbUpdateException(
                $"The JSONColdStore entity '{operation.Descriptor.EntityName}': key "
                + $"{other.Descriptor.Key.DescribeKey(other.KeyValues)} and key "
                + $"{operation.Descriptor.Key.DescribeKey(operation.KeyValues)} would share one file. "
                + "Nothing was saved.",
                entries);
        }
    }

    // Under the writer lock, before anything is written: the file for a key holds that key or nothing.
    // An update or delete of a key whose file holds another key is a concurrency failure, as with
    // EF Core's InMemory provider. An insert of it is refused with the reason.
    internal static async Task EnsureStoredKeysAsync(
        JsonColdStoreEntityRecordStore entityStore,
        IEnumerable<JsonColdStoreKeyedOperation> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stored = await entityStore
                .ReadStoredKeysAsync(operation.Descriptor, operation.RecordId, cancellationToken)
                .ConfigureAwait(false);
            foreach (var storedKey in stored)
            {
                if (JsonColdStoreEntityRecordStore.IsKey(operation.Descriptor, storedKey, operation.KeyValues))
                    continue;

                var requested = operation.Descriptor.Key.DescribeKey(operation.KeyValues);
                var holds = operation.Descriptor.Key.ReadsBackExactly()
                    ? operation.Descriptor.Key.DescribeKey(storedKey.Values)
                    : "(" + string.Join(", ", storedKey.Json) + ")";
                IReadOnlyList<IUpdateEntry> entries = operation.Entry is null ? [] : [operation.Entry];
                if (operation.Kind == JsonColdStoreKeyedKind.Insert)
                {
                    throw new DbUpdateException(
                        $"The JSONColdStore entity '{operation.Descriptor.EntityName}': the added key {requested} "
                        + $"would share one file with the stored key {holds}. Nothing was saved.",
                        entries);
                }

                throw new DbUpdateConcurrencyException(
                    $"The JSONColdStore entity '{operation.Descriptor.EntityName}' has no record with key "
                    + $"{requested}: the file for that key holds key {holds}. Nothing was saved.",
                    entries);
            }
        }
    }
}
