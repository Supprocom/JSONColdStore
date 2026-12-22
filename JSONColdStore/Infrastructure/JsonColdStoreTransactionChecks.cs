using JSONColdStore.Storage;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The checks of a save inside a transaction, made when the save is made and again, over everything, at commit:
/// one function for both. They run against the store plus what earlier saves of the transaction queued.
/// </summary>
internal static class JsonColdStoreTransactionChecks
{
    internal static async Task CheckAsync(
        JsonColdStoreEntityRecordStore entityStore,
        IReadOnlyList<JsonColdStoreTransactionalOperation> earlier,
        IReadOnlyList<JsonColdStoreTransactionalOperation> incoming,
        CancellationToken cancellationToken)
    {
        // What the transaction does to each record, the last operation winning.
        var state = new Dictionary<string, JsonColdStoreTransactionalOperation>(StringComparer.Ordinal);
        foreach (var operation in earlier)
            state[Name(operation)] = operation;

        // Under the writer lock: a file that holds another key is never written over or deleted.
        await JsonColdStoreKeyCheck.EnsureStoredKeysAsync(
            entityStore,
            JsonColdStoreKeyCheck.Select(
                incoming.Select(JsonColdStoreKeyCheck.FromOperation).OfType<JsonColdStoreKeyedOperation>(),
                () => entityStore.FolderIgnoresCase),
            cancellationToken).ConfigureAwait(false);

        // An insert of a key that is stored or queued is refused, unless the transaction deleted it before.
        foreach (var operation in incoming)
        {
            var name = Name(operation);
            if (operation is JsonColdStoreTransactionalWrite { IsInsert: true })
            {
                // The keys of all types of a hierarchy are one key space.
                foreach (var type in entityStore.TypesOfHierarchy(operation.Descriptor))
                {
                    var exists = state.TryGetValue(NameOf(type, operation.RecordId), out var before)
                        ? before is JsonColdStoreTransactionalWrite
                        : entityStore.RecordExists(type, operation.RecordId);
                    if (exists)
                        throw JsonColdStoreEntityRecordStore.DuplicateKey(operation.Descriptor, operation.Entry);
                }
            }

            state[name] = operation;
        }

        EnsureNoDuplicateUniqueIndexValues(state.Values.OfType<JsonColdStoreTransactionalWrite>().ToArray());

        // Records the transaction writes or deletes no longer hold their stored values.
        var changedByEntity = state.Values
            .GroupBy(operation => operation.Descriptor.EntityName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(operation => operation.RecordId).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        entityStore.PendingDeletedRecordIds = changedByEntity;
        foreach (var write in incoming.OfType<JsonColdStoreTransactionalWrite>())
        {
            if (!ReferenceEquals(state[Name(write)], write))
                continue;

            await entityStore.ValidateUniqueIndexesAsync(
                write,
                changedByEntity[write.Descriptor.EntityName],
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Name(JsonColdStoreTransactionalOperation operation) =>
        NameOf(operation.Descriptor, operation.RecordId);

    private static string NameOf(JsonColdStoreEntityDescriptor descriptor, string recordId) =>
        descriptor.EntityName + "\u001F" + recordId;

    private static void EnsureNoDuplicateUniqueIndexValues(
        IReadOnlyList<JsonColdStoreTransactionalWrite> writes)
    {
        var pendingUniqueKeys = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var write in writes)
        {
            foreach (var indexValue in write.IndexValues.Where(value => value.Index.IsUnique))
            {
                var pendingKey = string.Join(
                    '\u001F',
                    indexValue.Index.DeclaringEntityName,
                    indexValue.Index.StorageName,
                    indexValue.IndexKey);

                if (pendingUniqueKeys.TryGetValue(pendingKey, out var existingRecordId)
                    && !string.Equals(existingRecordId, write.RecordId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The JSONColdStore unique index '{indexValue.Index.StorageName}' for entity "
                        + $"'{write.Descriptor.EntityName}' contains a duplicate value "
                        + "inside the current transaction.");
                }

                pendingUniqueKeys[pendingKey] = write.RecordId;
            }
        }
    }
}
