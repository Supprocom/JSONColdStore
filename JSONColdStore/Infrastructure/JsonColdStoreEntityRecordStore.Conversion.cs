using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Storage;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

internal sealed partial class JsonColdStoreEntityRecordStore
{
    private sealed record ConvertedRecord(
        JsonColdStoreEntityDescriptor Descriptor,
        string OldRecordId,
        JsonObject Document,
        object?[] Key,
        object?[][] IndexValues);

    // The marks of the _model.json this store object started from.
    private IReadOnlyList<JsonColdStoreConvertedProperty> _storedMarks = [];

    // Says for every converted property whether the files already hold its provider values. It runs when the
    // store object is made, before any record name or index key is built from a value. A read makes a new store
    // object each time it is repeated, so the answer and the records it reads come from the same commit.
    private void ResolveStoredForms()
    {
        var stored = _batch.TryGet(JsonColdStoreModelCatalog.ModelFileSegments, out var staged) && staged is not null
            ? _modelCatalog.ReadStaged(staged)
            : Task.Run(() => _modelCatalog.ReadStoredAsync()).GetAwaiter().GetResult();
        _storedMarks = stored?.ConvertedProperties ?? [];

        var unknown = new List<string>();
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            bool? hasRecords = null;
            foreach (var property in descriptor.Properties)
            {
                if (property.Conversion is not { } conversion)
                    continue;

                if (_storedMarks.Any(mark => IsMarkOf(mark, descriptor, property.Name)))
                {
                    conversion.Applied = true;
                    continue;
                }

                if (stored is not null)
                {
                    hasRecords ??= _session.Records.EntityHasRecords(descriptor.EntityName)
                        || _session.LegacyRecords.EntityHasRecords(descriptor);
                    conversion.Applied = !hasRecords.Value;
                    continue;
                }

                // Without _model.json nobody can tell what current records hold. Records that are only in the
                // old folder layout were written before converters were applied.
                if (!_session.Records.EntityHasRecords(descriptor.EntityName))
                    conversion.Applied = !_session.LegacyRecords.EntityHasRecords(descriptor);
                else if (conversion.StatedConverted is { } converted)
                    conversion.Applied = converted;
                else
                    unknown.Add(descriptor.EntityName + "." + property.Name);
            }
        }

        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                "_model.json is missing while records are stored, so nothing says whether these values are stored "
                + "converted:\n  " + string.Join("\n  ", unknown)
                + "\nNothing was changed. Restore _model.json from a copy of the store, or state it on each property: "
                + ".HasAnnotation(\"" + JsonColdStorePropertyConversion.StoredAnnotationName + "\", true) when the stored "
                + "values are already converted, false when they are not yet. Remove the line once the store has "
                + "saved again.");
        }
    }

    private static bool IsMarkOf(
        JsonColdStoreConvertedProperty mark,
        JsonColdStoreEntityDescriptor descriptor,
        string propertyName) =>
        string.Equals(mark.Entity, descriptor.EntityName, StringComparison.Ordinal)
        && string.Equals(mark.Property, propertyName, StringComparison.OrdinalIgnoreCase);

    // The marks a new _model.json gets: those it had, and those of the model. A mark goes only when the model
    // stores the property unconverted now, which is allowed only while its type has no record.
    private IReadOnlyList<JsonColdStoreConvertedProperty> MarksToWrite(JsonColdStoreModelDocument? stored)
    {
        var marks = (stored?.ConvertedProperties ?? []).Concat(_storedMarks)
            .Where(mark => !_modelDescriptor.Entities.Any(descriptor => descriptor.Properties.Any(property =>
                property.Conversion is null && IsMarkOf(mark, descriptor, property.Name))))
            .ToHashSet();
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            foreach (var property in descriptor.Properties.Where(property => property.IsConverted))
            {
                if (!marks.Any(mark => IsMarkOf(mark, descriptor, property.Name)))
                    marks.Add(new JsonColdStoreConvertedProperty(descriptor.EntityName, property.Name));
            }
        }

        return marks.ToArray();
    }

    // A property whose stored values are converted can't be read without its converter.
    private void ThrowIfConvertedValuesLostTheirConverter(JsonColdStoreModelDocument stored)
    {
        foreach (var descriptor in _modelDescriptor.Entities)
        {
            var lost = descriptor.Properties.FirstOrDefault(property => property.Conversion is null
                && (stored.ConvertedProperties ?? []).Any(mark => IsMarkOf(mark, descriptor, property.Name)));
            if (lost is not null && _session.Records.EntityHasRecords(descriptor.EntityName))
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
        var pending = UnconvertedProperties();
        if (await BuildConversionBatchAsync(cancellationToken) is not { } converted)
            return;

        var affected = _modelDescriptor.Entities
            .Where(entity => entity.Properties.Any(property => pending.Contains(property)))
            .ToArray();
        var exactNames = converted.TryGet([JsonColdStoreCatalog.StoreFileName], out _);
        await _session.Records.Journal.CommitAsync(converted, cancellationToken);
        // What is written from the session's metadata next keeps the number that the conversion gave the store.
        if (exactNames)
            _session.Metadata = _session.Metadata with { FormatVersion = JsonColdStoreCatalog.ExactNamesFormatVersion };
        foreach (var property in pending)
            property.Conversion!.Applied = true;

        WarnAboutReadableCopies(affected);
    }

    // Values can't be converted while their type has records in the old folder layout.
    internal bool ConversionWaitsForImport =>
        _modelDescriptor.Entities.Any(entity =>
            entity.Properties.Any(property => property.Conversion is { Applied: false })
            && _session.LegacyRecords.EntityHasRecords(entity));

    private JsonColdStorePropertyDescriptor[] UnconvertedProperties() =>
        _modelDescriptor.Entities
            .SelectMany(entity => entity.Properties)
            .Where(property => property.Conversion is { Applied: false })
            .ToArray();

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
                    + "old folder layout. Nothing was changed. Call Database.EnsureCreated() once: it moves them "
                    + "into the current layout as they are. Then save again.");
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
                        $"The record '{FileName(descriptor.EntityName, record.RecordId)}' of '{descriptor.EntityName}' can't be converted: "
                        + $"{exception.Message} Nothing was changed.",
                        exception);
                }
            }
        }

        // The batch is built as the store will be after it. The descriptor goes back to what the files hold
        // now, whether building fails or not: only the commit changes it.
        var unconverted = UnconvertedProperties();
        foreach (var property in unconverted)
            property.Conversion!.Applied = true;
        try
        {
            return await StageConversionAsync(records, pending, cancellationToken);
        }
        finally
        {
            foreach (var property in unconverted)
                property.Conversion!.Applied = false;
        }
    }

    private async Task<JsonColdStoreJournalBatch> StageConversionAsync(
        List<ConvertedRecord> records,
        JsonColdStoreEntityDescriptor[] pending,
        CancellationToken cancellationToken)
    {
        var batch = new JsonColdStoreJournalBatch();
        var encrypted = _session.Metadata.Policy.EncryptionEnabled;
        var indexStore = new JsonColdStoreIndexStore(_session.Options, encrypted, batch);
        var hashStore = new JsonColdStoreHashStore(_session.Options, encrypted, batch);
        var newIds = await NewRecordIdsAsync(records, pending, cancellationToken);

        if (newIds.Any(JsonColdStoreNameEncoder.IsExactId))
            StageExactNamesFormat(batch);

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

        var uniqueValues = new HashSet<(string Entity, string Index, string Value)>();
        foreach (var descriptor in pending)
        {
            var own = Enumerable.Range(0, records.Count)
                .Where(index => ReferenceEquals(records[index].Descriptor, descriptor))
                .ToArray();
            var hashes = await hashStore.ReadAllAsync(descriptor.EntityName, cancellationToken);
            foreach (var index in own)
                hashes.Remove(records[index].OldRecordId);

            // Every record of the type is written anew, so these are all its stamps.
            var stamps = NoStamps.ToBuilder();

            foreach (var index in own)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(records[index].Document, EntityWriteJsonOptions);
                hashes[newIds[index]] = _session.Records.StageRecordWrite(
                    batch,
                    descriptor.EntityName,
                    newIds[index],
                    payload,
                    out var stamp);
                stamps[newIds[index]] = stamp;
            }

            if (TracksHandEdits)
                new JsonColdStoreStampStore(_session.Options, batch).Stage(descriptor.EntityName, stamps.ToImmutable());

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
                    if (definition.IsUnique && records[index].IndexValues[position].All(value => value is not null)
                        && !uniqueValues.Add((definition.DeclaringEntityName, definition.StorageName, key)))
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
                stored?.CreatedAt,
                MarksToWrite(stored)));
        if (FolderIgnoresCase)
            JsonColdStoreKeyCheck.ThrowIfPathsDifferOnlyInCase(batch.Files);

        return batch;
    }

    private static readonly EventId ReadableOldValues = new(63041, "JsonColdStore.ReadableOldValues");

    // The conversion rewrites the store, not its snapshots and quarantine: records there stay as they were.
    private void WarnAboutReadableCopies(IReadOnlyList<JsonColdStoreEntityDescriptor> converted)
    {
        var root = _session.Options.DatabaseDirectory;
        var (folders, files) = CountReadableCopies(root, converted);
        if (files == 0 || _session.Logger is not { } logger)
            return;

        JsonColdStoreWarnings.Warn(
            logger,
            ReadableOldValues,
            "{Detail}",
            root,
            $"The stored values were converted. {files} record files in these folders still hold them as they were: "
            + string.Join(", ", folders)
            + ". Delete them if the values must not stay readable. Backups made outside the store hold them too.",
            afterCommit: true);
    }

    internal static (IReadOnlyList<string> Folders, int Files) CountReadableCopies(
        string root,
        IReadOnlyList<JsonColdStoreEntityDescriptor> converted)
    {
        var names = converted
            .Select(entity => JsonColdStoreNameEncoder.EncodePathSegment(entity.EntityName))
            .ToHashSet(StringComparer.Ordinal);
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        var files = 0;
        var walk = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var top in new[] { "_snapshots", "_quarantine" })
        {
            var directory = Path.Combine(root, top);
            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.EnumerateFiles(directory, "*", walk))
            {
                // _snapshots/<name>/entities/<type>/records/<file>; _quarantine/<kind>/<type>/<file>
                var parts = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
                var holds = top == "_snapshots"
                    ? parts.Length >= 6
                        && parts[2] == "entities" && names.Contains(parts[3]) && parts[4] == "records"
                    : parts.Length >= 4 && names.Contains(parts[2])
                        && !file.EndsWith(JsonColdStoreRecordStore.QuarantineNoteExtension, StringComparison.Ordinal);
                if (!holds)
                    continue;

                files++;
                folders.Add(Path.GetDirectoryName(file)!);
            }
        }

        return (folders.ToArray(), files);
    }

    // Reads one record into its model values, and puts the provider values into the document.
    private static ConvertedRecord ReadForConversion(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreRecord record)
    {
        using var parsed = JsonDocument.Parse(
            JsonColdStorePlainRecord.ToUtf8Text(
                record.Payload,
                record.PlainFilePath ?? record.EnvelopeFilePath ?? record.RecordId),
            JsonColdStorePlainRecord.ReadOptions);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var document = new JsonObject();
        foreach (var member in parsed.RootElement.EnumerateObject())
        {
            var property = descriptor.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase));
            if (property is null)
            {
                document[member.Name] = JsonNode.Parse(
                    member.Value.GetRawText(), documentOptions: JsonColdStorePlainRecord.ReadOptions);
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
                document[property.Name] = JsonNode.Parse(
                    member.Value.GetRawText(), documentOptions: JsonColdStorePlainRecord.ReadOptions);
            }
        }

        // The index values are those of the entity as it reads: a property that the file doesn't hold has what the
        // class gives it, as a later save writes it.
        var entity = DeserializeEntity(record, descriptor, checkFileName: false)
            ?? throw new InvalidDataException(
                $"The JSONColdStore record for '{descriptor.EntityName}' deserialized to null.");
        return new ConvertedRecord(
            descriptor,
            record.RecordId,
            document,
            descriptor.Key.Properties.Select(property => values.GetValueOrDefault(property.Name)).ToArray(),
            descriptor.Indexes
                .Select(index => index.Properties.Select(property => property.GetValue(entity)).ToArray())
                .ToArray());
    }

    // The new names, as a save would give them: the text of the stored key, or its exact form where that text is
    // not exact, too long or taken. Two keys of one hierarchy with one exact form are one key: that stops the
    // conversion, and both are named.
    private async Task<string[]> NewRecordIdsAsync(
        IReadOnlyList<ConvertedRecord> records,
        IReadOnlyList<JsonColdStoreEntityDescriptor> pending,
        CancellationToken cancellationToken)
    {
        var ids = new string[records.Count];
        var keys = new Dictionary<(string Root, string Key), int>();
        var taken = new HashSet<(string Entity, string Name)>();
        // On a folder that ignores case a new name must not differ only in case from a file the batch removes.
        var oldNames = records
            .Select(record => (record.Descriptor.EntityName, Name: JsonColdStoreNameEncoder.EncodeRecordName(record.OldRecordId)))
            .ToHashSet();
        var oldNamesIgnoringCase = oldNames
            .Select(old => (old.EntityName, Name: old.Name.ToUpperInvariant()))
            .ToHashSet();
        bool DiffersOnlyInCase(JsonColdStoreEntityDescriptor descriptor, string recordId)
        {
            var name = JsonColdStoreNameEncoder.EncodeRecordName(recordId);
            return FolderIgnoresCase
                && !oldNames.Contains((descriptor.EntityName, name))
                && oldNamesIgnoringCase.Contains((descriptor.EntityName, name.ToUpperInvariant()));
        }

        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            var types = _modelDescriptor.TypesOfHierarchy(record.Descriptor);
            var root = types.Select(type => type.EntityName).Order(StringComparer.Ordinal).First();
            var identity = JsonColdStoreKeyNames.ExactText(record.Descriptor.Key, record.Key);
            if (!keys.TryAdd((root, identity), index))
                throw KeysBecomeOne(record.Descriptor, records[keys[(root, identity)]].Key, record.Key);

            foreach (var type in types.Where(type => !pending.Contains(type)))
            {
                if ((await FindRecordIdAsync(type, record.Key, cancellationToken)).RecordId is not null)
                    throw KeysBecomeOne(record.Descriptor, record.Key, record.Key);
            }

            var names = JsonColdStoreKeyNames.For(record.Descriptor.Key, record.Key);
            ids[index] = names.OldIsExact && !DiffersOnlyInCase(record.Descriptor, names.OldId!)
                && taken.Add(ClaimedName(record.Descriptor, names.OldId!))
                ? names.OldId!
                : names.ExactId;
        }

        return ids;
    }

    private static InvalidOperationException KeysBecomeOne(
        JsonColdStoreEntityDescriptor descriptor,
        object?[] first,
        object?[] second)
    {
        var keys = descriptor.Key.ShowsValues
            ? $"the keys {descriptor.Key.ShowPlainKey(first)} and {descriptor.Key.ShowPlainKey(second)}"
            : "two keys " + descriptor.Key.ShowPlainKey(first);
        return new InvalidOperationException(
            $"Converting the keys of '{descriptor.EntityName}' would make {keys} "
            + "one key. Nothing was changed. Change or delete one of the two records first.");
    }
}
