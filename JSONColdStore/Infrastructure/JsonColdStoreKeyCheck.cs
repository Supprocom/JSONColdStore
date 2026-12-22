using JSONColdStore.Storage;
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
        if (!descriptor.Key.CanNeedCheck && descriptor.Key.NeverEncodedName)
            return null;

        // A key with an encoded name is kept too: on a folder that ignores case it is checked (Select).
        var keyValues = descriptor.Key.GetKeyValues(entity, entry);
        return descriptor.Key.NeedsCheck(keyValues) || !JsonColdStoreNameEncoder.IsReadableRecordName(descriptor.Key.CreateRecordIdFromValues(keyValues))
            ? new JsonColdStoreKeyedOperation(
                descriptor,
                descriptor.Key.CreateRecordIdFromValues(keyValues),
                keyValues,
                kind,
                entry)
            : null;
    }

    private static readonly AsyncLocal<bool?> IgnoresCaseOverride = new();

    /// <summary>Tests: this folder ignores case (or not) whatever its file system says.</summary>
    internal static IDisposable PretendFolderIgnoresCase(bool ignoresCase = true)
    {
        IgnoresCaseOverride.Value = ignoresCase;
        return new Reset();
    }

    private sealed class Reset : IDisposable
    {
        public void Dispose() => IgnoresCaseOverride.Value = null;
    }

    // Whether the store's folder ignores case: _store.json (which a writer session has made) also exists
    // as _STORE.JSON. Asked of the folder itself, one File.Exists, no file of its own.
    internal static bool FolderIgnoresCase(JsonColdStoreOptions options)
    {
        if (IgnoresCaseOverride.Value is { } pretended)
            return pretended;

        var store = Path.Combine(options.DatabaseDirectory, JsonColdStoreCatalog.StoreFileName);
        return JsonColdStoreFileSystem.FileExists(store)
            && JsonColdStoreFileSystem.FileExists(Path.Combine(options.DatabaseDirectory, JsonColdStoreCatalog.StoreFileName.ToUpperInvariant()));
    }

    // The operations whose key goes through the check: a key that may share its record name, and on a
    // folder that ignores case every key with an encoded name (base64 is case-sensitive).
    internal static IEnumerable<JsonColdStoreKeyedOperation> Select(
        IEnumerable<JsonColdStoreKeyedOperation> operations,
        Func<bool> ignoresCase) =>
        operations.Where(operation =>
            operation.Descriptor.Key.NeedsCheck(operation.KeyValues)
            || (!JsonColdStoreNameEncoder.IsReadableRecordName(operation.RecordId) && ignoresCase()));

    // Two paths of one save that differ only in case are one file on a folder that ignores case.
    // Every name the store forms is ASCII (A-Z a-z 0-9 - _ .), so OrdinalIgnoreCase is the file system's rule.
    internal static void ThrowIfPathsDifferOnlyInCase(IReadOnlyList<JsonColdStoreJournalPlannedFile> files)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var path = string.Join('/', file.Target);
            if (!seen.TryGetValue(path, out var other))
            {
                seen[path] = path;
                continue;
            }

            if (string.Equals(other, path, StringComparison.Ordinal))
                continue;

            throw new DbUpdateException(
                $"The JSONColdStore folder ignores case, so {Describe(other)} and {Describe(path)} "
                + "would share one file. Nothing was saved.");
        }
    }

    private static string Describe(string path)
    {
        var segments = path.Split('/');
        if (segments.Length == 4 && segments[0] == "entities" && segments[2] == "records")
        {
            var stem = Path.GetFileNameWithoutExtension(segments[3]);
            try
            {
                return $"the record with key \"{JsonColdStoreNameEncoder.DecodeRecordName(stem).Replace("\u001F", "\\u001F", StringComparison.Ordinal)}\"";
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or FormatException)
            {
                return "the file " + path;
            }
        }

        return "the file " + path;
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
            ThrowIfRecordCannotTellTheKey(operation);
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

    // A key type of one's own whose JSON is empty (a struct with only fields or private members) leaves
    // no trace of the key in the record: every key of the type would look like every other. Never stored.
    private static void ThrowIfRecordCannotTellTheKey(JsonColdStoreKeyedOperation operation)
    {
        if (operation.Descriptor.Key.ReadsBackExactly())
            return;

        for (var index = 0; index < operation.KeyValues.Count; index++)
        {
            if (operation.KeyValues[index] is { } value
                && !JsonColdStoreKeyDescriptor.ReadsBackExactly(value.GetType())
                && JsonColdStoreEntityRecordStore.ToJson(value) is "{}" or "[]")
            {
                throw new DbUpdateException(
                    $"The JSONColdStore entity '{operation.Descriptor.EntityName}' has a key of type "
                    + $"'{value.GetType().FullName}' whose JSON holds nothing of the key, so the record could "
                    + "not tell which key it holds. Nothing was saved. Give the key type public properties "
                    + "that hold its value, or use a key of a built-in type.",
                    operation.Entry is null ? [] : [operation.Entry]);
            }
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
