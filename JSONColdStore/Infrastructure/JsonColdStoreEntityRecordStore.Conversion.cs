using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Storage;

namespace JSONColdStore.Infrastructure;

internal sealed partial class JsonColdStoreEntityRecordStore
{
    private sealed record ConvertedRecord(
        JsonColdStoreEntityDescriptor Descriptor,
        string OldRecordId,
        JsonObject Document,
        object?[] Key,
        object?[][] IndexValues);

    // Says for every converted property whether the files already hold its provider values. It runs when the
    // store object is made, before any record name or index key is built from a value.
    private void ResolveStoredForms()
    {
        var stored = _batch.TryGet(JsonColdStoreModelCatalog.ModelFileSegments, out var staged) && staged is not null
            ? _modelCatalog.ReadStaged(staged)
            : Task.Run(() => _modelCatalog.ReadStoredAsync()).GetAwaiter().GetResult();

        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var recorded = stored?.Model.Entities.FirstOrDefault(entity =>
                string.Equals(entity.EntityName, descriptor.EntityName, StringComparison.Ordinal));
            bool? hasRecords = null;
            foreach (var property in descriptor.Properties)
            {
                if (property.Conversion is null)
                    continue;

                if (recorded?.Properties.Any(candidate => candidate.Converted
                    && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)) == true)
                {
                    property.Conversion.Applied = true;
                    continue;
                }

                hasRecords ??= _session.Records.EntityHasRecords(descriptor.EntityName)
                    || _session.LegacyRecords.EntityHasRecords(descriptor);
                property.Conversion.Applied = !hasRecords.Value;
            }
        }
    }

    // A property whose stored values are converted can't be read without its converter.
    private void ThrowIfConvertedValuesLostTheirConverter(JsonColdStoreModelSnapshot stored)
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var recorded = stored.Entities.FirstOrDefault(entity =>
                string.Equals(entity.EntityName, descriptor.EntityName, StringComparison.Ordinal));
            var lost = recorded?.Properties.FirstOrDefault(candidate => candidate.Converted
                && descriptor.Properties.Any(property => property.Conversion is null
                    && string.Equals(property.Name, candidate.Name, StringComparison.Ordinal)));
            if (lost is not null
                && (_session.Records.EntityHasRecords(descriptor.EntityName)))
            {
                throw new InvalidOperationException(
                    $"The stored values of '{descriptor.EntityName}.{lost.Name}' are converted, but the model has no "
                    + "value converter for the property now, or marks it to be stored without one. "
                    + "Configure the converter again. Nothing was changed.");
            }
        }
    }

    /// <summary>
    /// Converts the records written before converters were applied: every record of every affected type, its
    /// name, hashes and indexes, and <c>_model.json</c>, in one journal entry of its own. A kill leaves either
    /// nothing of it or all of it. Anything that can't be converted stops it before a file changes.
    /// </summary>
    internal async Task ConvertStoredValuesAsync(CancellationToken cancellationToken)
    {
        if (await BuildConversionBatchAsync(cancellationToken) is { } converted)
            await _session.Records.Journal.CommitAsync(converted, cancellationToken);
    }

    /// <summary>The whole conversion as one journal batch, or null when nothing is to convert.</summary>
    internal async Task<JsonColdStoreJournalBatch?> BuildConversionBatchAsync(CancellationToken cancellationToken)
    {
        var pending = _modelDescriptor.Entities
            .Where(entity => entity.Properties.Any(property => property.Conversion is { Applied: false }))
            .ToArray();
        if (pending.Length == 0)
            return null;

        var records = new List<ConvertedRecord>();
        foreach (var descriptor in pending)
        {
            if (_session.LegacyRecords.EntityHasRecords(descriptor))
            {
                throw new NotSupportedException(
                    $"JSONColdStore can't convert the values of '{descriptor.EntityName}' while it has records in the "
                    + "old folder layout. Nothing was changed.");
            }

            await foreach (var record in _session.Records.ReadAllNamedRecordsAsync(descriptor.EntityName, cancellationToken))
            {
                try
                {
                    records.Add(ReadForConversion(descriptor, record));
                }
                catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException)
                {
                    throw new InvalidOperationException(
                        $"The record '{record.RecordId}' of '{descriptor.EntityName}' can't be converted: "
                        + $"{exception.Message} Nothing was changed.",
                        exception);
                }
            }
        }

        // From here on every value is turned into its provider form.
        foreach (var property in pending.SelectMany(entity => entity.Properties))
        {
            if (property.Conversion is not null)
                property.Conversion.Applied = true;
        }

        var batch = new JsonColdStoreJournalBatch();
        var encrypted = _session.Metadata.Policy.EncryptionEnabled;
        var indexStore = new JsonColdStoreIndexStore(_session.Options, encrypted, batch);
        var hashStore = new JsonColdStoreHashStore(_session.Options, encrypted, batch);
        var newIds = NewRecordIds(records, pending);

        for (var index = 0; index < records.Count; index++)
        {
            if (!string.Equals(records[index].OldRecordId, newIds[index], StringComparison.Ordinal))
            {
                _session.Records.StageRecordDelete(
                    batch,
                    records[index].Descriptor.EntityName,
                    records[index].OldRecordId);
            }
        }

        foreach (var descriptor in pending)
        {
            var own = Enumerable.Range(0, records.Count)
                .Where(index => ReferenceEquals(records[index].Descriptor, descriptor))
                .ToArray();
            var hashes = await hashStore.ReadAllAsync(descriptor.EntityName, cancellationToken);
            foreach (var index in own)
                hashes.Remove(records[index].OldRecordId);

            foreach (var index in own)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(records[index].Document, EntityWriteJsonOptions);
                hashes[newIds[index]] = _session.Records.StageRecordWrite(
                    batch,
                    descriptor.EntityName,
                    newIds[index],
                    payload);
            }

            await hashStore.WriteAllAsync(descriptor.EntityName, hashes, cancellationToken);

            for (var position = 0; position < descriptor.Indexes.Count; position++)
            {
                var definition = descriptor.Indexes[position];
                var buckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var index in own)
                {
                    var key = definition.CreateIndexKeyFromValues(records[index].IndexValues[position]);
                    if (!buckets.TryGetValue(key, out var ids))
                        buckets[key] = ids = [];
                    ids.Add(newIds[index]);
                    if (definition.IsUnique && ids.Count > 1 && records[index].IndexValues[position].All(value => value is not null))
                    {
                        throw new InvalidOperationException(
                            $"Converting the values of '{descriptor.EntityName}' would put two records under one value of the "
                            + $"unique index on {string.Join(", ", definition.PropertyNames)}. Nothing was changed.");
                    }
                }

                await indexStore.ReplaceAsync(
                    descriptor.EntityName,
                    definition.StorageName,
                    buckets.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal),
                    cancellationToken);
            }
        }

        var stored = await _modelCatalog.ReadStoredAsync(cancellationToken);
        batch.Stage(
            JsonColdStoreModelCatalog.ModelFileSegments,
            _modelCatalog.CreateDocumentBytes(
                JsonColdStoreModelSnapshot.FromDescriptor(_modelDescriptor),
                stored?.CreatedAt));
        if (FolderIgnoresCase)
            JsonColdStoreKeyCheck.ThrowIfPathsDifferOnlyInCase(batch.Files);

        return batch;
    }

    // Reads one record into its model values, and puts the provider values into the document.
    private static ConvertedRecord ReadForConversion(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreRecord record)
    {
        using var parsed = JsonDocument.Parse(
            JsonColdStorePlainRecord.ToUtf8Text(record.Payload),
            JsonColdStorePlainRecord.ReadOptions);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var document = new JsonObject();
        foreach (var member in parsed.RootElement.EnumerateObject())
        {
            var property = descriptor.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase));
            if (property is null)
            {
                document[member.Name] = JsonNode.Parse(member.Value.GetRawText());
                continue;
            }

            // Applied is false for the values to convert: they are read as they are.
            var value = property.FromStored(member.Value, descriptor.EntityName);
            values[property.Name] = value;
            if (property.Conversion is { Applied: false } conversion)
            {
                var provider = conversion.ToProvider(value);
                document[property.Name] = provider is null
                    ? null
                    : JsonSerializer.SerializeToNode(provider, provider.GetType(), EntityWriteJsonOptions);
            }
            else
            {
                document[property.Name] = JsonNode.Parse(member.Value.GetRawText());
            }
        }

        return new ConvertedRecord(
            descriptor,
            record.RecordId,
            document,
            descriptor.Key.Properties.Select(property => values.GetValueOrDefault(property.Name)).ToArray(),
            descriptor.Indexes
                .Select(index => index.Properties.Select(property => values.GetValueOrDefault(property.Name)).ToArray())
                .ToArray());
    }

    // Two keys of one hierarchy that become one key through the conversion stop it, and both are named.
    private string[] NewRecordIds(
        IReadOnlyList<ConvertedRecord> records,
        IReadOnlyList<JsonColdStoreEntityDescriptor> pending)
    {
        var ids = new string[records.Count];
        var taken = new Dictionary<(string Root, string Id), int>();
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            ids[index] = record.Descriptor.Key.CreateRecordIdFromValues(record.Key);
            var types = _modelDescriptor.TypesOfHierarchy(record.Descriptor);
            var root = types.Select(type => type.EntityName).Order(StringComparer.Ordinal).First();
            if (taken.TryGetValue((root, ids[index]), out var other))
                throw KeysBecomeOne(record.Descriptor, records[other].Key, record.Key);

            taken[(root, ids[index])] = index;
            foreach (var type in types)
            {
                if (!pending.Contains(type) && _session.Records.RecordExists(type.EntityName, ids[index]))
                    throw KeysBecomeOne(record.Descriptor, record.Key, record.Key);
            }
        }

        return ids;
    }

    private static InvalidOperationException KeysBecomeOne(
        JsonColdStoreEntityDescriptor descriptor,
        object?[] first,
        object?[] second)
    {
        static string Text(object?[] key) => string.Join(
            ", ",
            key.Select(value => value is byte[] bytes
                ? Convert.ToHexString(bytes)
                : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)));

        return new InvalidOperationException(
            $"Converting the keys of '{descriptor.EntityName}' would make the keys ({Text(first)}) and ({Text(second)}) "
            + "one key. Nothing was changed. Change or delete one of the two records first.");
    }
}
