using System.Text.Json;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreIndexStore
{
    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly bool _protectDocuments;
    private readonly JsonColdStoreJournalBatch? _batch;

    /// <summary>
    /// With a <paramref name="batch"/> the documents are staged into it instead of written, and reads
    /// see the batch's pending version of a document first.
    /// </summary>
    internal JsonColdStoreIndexStore(
        JsonColdStoreOptions options,
        bool protectDocuments,
        JsonColdStoreJournalBatch? batch = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protectDocuments = protectDocuments;
        _batch = batch;
    }

    internal async Task UpsertAsync(
        string entityName,
        string indexName,
        string indexKey,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        ValidateIndexNameAndRecordId(indexName, recordId);

        if (_batch is { KeepsDocuments: true })
        {
            var held = await HoldAsync(entityName, indexName, cancellationToken);
            _batch.StageDocument(GetIndexPathSegments(entityName, indexName), held.With(indexKey, recordId));
            return;
        }

        var document = await ReadDocumentAsync(entityName, indexName, cancellationToken);
        RemoveRecordId(document, recordId);

        if (!document.Buckets.TryGetValue(indexKey, out var bucket))
        {
            bucket = [];
            document.Buckets[indexKey] = bucket;
        }

        if (!bucket.Contains(recordId, StringComparer.Ordinal))
            bucket.Add(recordId);

        await WriteDocumentAsync(entityName, indexName, Normalize(document), cancellationToken);
    }

    internal async Task RemoveAsync(
        string entityName,
        string indexName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));
        if (string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("A record id is required.", nameof(recordId));

        if (_batch is { KeepsDocuments: true })
        {
            var held = await HoldAsync(entityName, indexName, cancellationToken);
            _batch.StageDocument(GetIndexPathSegments(entityName, indexName), held.Without(recordId));
            return;
        }

        var document = await ReadDocumentAsync(entityName, indexName, cancellationToken);
        RemoveRecordId(document, recordId);
        await WriteDocumentAsync(entityName, indexName, Normalize(document), cancellationToken);
    }

    internal async Task ReplaceAsync(
        string entityName,
        string indexName,
        IReadOnlyDictionary<string, IReadOnlyList<string>> buckets,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));
        ArgumentNullException.ThrowIfNull(buckets);

        var document = new JsonColdStoreIndexDocument(
            buckets.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToList(),
                StringComparer.Ordinal));

        if (_batch is { KeepsDocuments: true })
        {
            _batch.StageDocument(
                GetIndexPathSegments(entityName, indexName),
                JsonColdStoreHeldIndex.From(this, Normalize(document)));
            return;
        }

        await WriteDocumentAsync(entityName, indexName, Normalize(document), cancellationToken);
    }

    internal async Task<IReadOnlyList<string>> ReadRecordIdsAsync(
        string entityName,
        string indexName,
        string indexKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));

        if (Held(entityName, indexName) is { } held)
            return held.RecordIds(indexKey);

        var document = await ReadDocumentAsync(entityName, indexName, cancellationToken);
        return document.Buckets.TryGetValue(indexKey, out var bucket)
            ? bucket.Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    internal bool DocumentExists(string entityName, string indexName)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));

        // Asked at every save: a held document is there, and is not written out to answer this.
        if (Held(entityName, indexName) is not null)
            return true;

        if (_batch is not null && _batch.TryGet(GetIndexPathSegments(entityName, indexName), out var pending))
            return pending is not null;

        var path = GetIndexPath(entityName, indexName);
        return IndexDocumentFileExists(entityName, indexName, path);
    }

    internal async Task<IReadOnlyList<string>> ReadAllRecordIdsAsync(
        string entityName,
        string indexName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));

        var document = await ReadDocumentAsync(entityName, indexName, cancellationToken);
        return document.Buckets.Values
            .SelectMany(recordIds => recordIds)
            .Where(recordId => !string.IsNullOrWhiteSpace(recordId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    internal async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadBucketsAsync(
        string entityName,
        string indexName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));

        var document = Normalize(await ReadDocumentAsync(entityName, indexName, cancellationToken));
        return document.Buckets.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value,
            StringComparer.Ordinal);
    }

    private JsonColdStoreHeldIndex? Held(string entityName, string indexName) =>
        _batch?.FindDocument(GetIndexPathSegments(entityName, indexName)) as JsonColdStoreHeldIndex;

    // The document the batch holds, or else the one on disk (or staged as bytes), not yet held.
    private async Task<JsonColdStoreHeldIndex> HoldAsync(
        string entityName,
        string indexName,
        CancellationToken cancellationToken) =>
        Held(entityName, indexName)
        ?? JsonColdStoreHeldIndex.From(this, await ReadDocumentAsync(entityName, indexName, cancellationToken));

    private async Task<JsonColdStoreIndexDocument> ReadDocumentAsync(
        string entityName,
        string indexName,
        CancellationToken cancellationToken)
    {
        if (Held(entityName, indexName) is { } held)
            return held.ToDocument();

        byte[] bytes;
        if (_batch is not null && _batch.TryGet(GetIndexPathSegments(entityName, indexName), out var pending))
        {
            if (pending is null)
                return new JsonColdStoreIndexDocument(new Dictionary<string, List<string>>(StringComparer.Ordinal));

            bytes = pending;
        }
        else
        {
            var path = GetIndexPath(entityName, indexName);
            var checkedBytes = JsonColdStoreHeads.Applies(_options)
                ? JsonColdStoreHeads.ReadChecked(_options, GetIndexPathSegments(entityName, indexName))
                : null;
            if (checkedBytes is null && !JsonColdStoreFileSystem.FileOrLinkExists(path))
                return new JsonColdStoreIndexDocument(new Dictionary<string, List<string>>(StringComparer.Ordinal));

            bytes = checkedBytes ?? await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken);
            // With RequireEncryptedStore a plain index file is not one the store wrote. Rebuild replaces it unread.
            if (_options.Encryption?.RequireEncryptedStore == true
                && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
            {
                throw new InvalidOperationException(
                    $"The JSONColdStore index file '{path}' is not encrypted, and the store requires encrypted payloads. "
                    + "It was not used. Rebuild the JSONColdStore indexes to replace it.");
            }
        }

        var json = JsonColdStorePayloadCodec.DecodeDocument(
            bytes,
            _options,
            JsonColdStoreFilePath.Of(GetIndexPathSegments(entityName, indexName)));
        var document = JsonSerializer.Deserialize<JsonColdStoreIndexDocument>(
            json,
            IndexJsonOptions);

        // Taken as an empty index, or one with an empty bucket, it would answer queries with too few records.
        if (document is null || document.Buckets is null || document.Buckets.Values.Any(bucket => bucket is null))
        {
            throw new InvalidDataException(
                $"The JSONColdStore index file '{GetIndexPath(entityName, indexName)}' is damaged: it holds null "
                + "where record ids belong. It was not used. Rebuild the JSONColdStore indexes to replace it.");
        }

        return document;
    }

    private async Task WriteDocumentAsync(
        string entityName,
        string indexName,
        JsonColdStoreIndexDocument document,
        CancellationToken cancellationToken)
    {
        var bytes = Serialize(GetIndexPathSegments(entityName, indexName), document);
        if (_batch is not null)
        {
            _batch.Stage(GetIndexPathSegments(entityName, indexName), bytes);
            return;
        }

        if (JsonColdStoreHeads.Applies(_options))
        {
            await JsonColdStoreHeads.CommitAsync(
                _options, _protectDocuments, GetIndexPathSegments(entityName, indexName), bytes, cancellationToken);
            return;
        }

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            GetIndexPathSegments(entityName, indexName),
            bytes,
            cancellationToken);
    }

    /// <summary>The file bytes of an index document.</summary>
    internal byte[] Serialize(string[] segments, JsonColdStoreIndexDocument document)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document, IndexJsonOptions);
        return _protectDocuments || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(json, _options, JsonColdStoreFilePath.Of(segments))
            : json.ToArray();
    }

    private static void RemoveRecordId(JsonColdStoreIndexDocument document, string recordId)
    {
        foreach (var key in document.Buckets.Keys.ToArray())
        {
            document.Buckets[key] = document.Buckets[key]
                .Where(existing => !string.Equals(existing, recordId, StringComparison.Ordinal))
                .ToList();

            if (document.Buckets[key].Count == 0)
                document.Buckets.Remove(key);
        }
    }

    private static JsonColdStoreIndexDocument Normalize(JsonColdStoreIndexDocument document)
    {
        var buckets = document.Buckets
            .Where(pair => pair.Value.Count > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);

        return new JsonColdStoreIndexDocument(buckets);
    }

    private string GetIndexPath(string entityName, string indexName) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            [.. GetIndexPathSegments(entityName, indexName)]);

    private bool IndexDocumentFileExists(string entityName, string indexName, string path)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            path,
            "The JSONColdStore index document cannot be a reparse point.");
        if (!JsonColdStoreFileSystem.FileExists(path))
            return false;

        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(
            _options.DatabaseDirectory,
            GetIndexPathSegments(entityName, indexName));
        return true;
    }

    private static string[] GetIndexPathSegments(string entityName, string indexName) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "indexes",
        JsonColdStoreNameEncoder.EncodePathSegment(indexName) + ".json",
    ];

    private static void ValidateIndexNameAndRecordId(string indexName, string recordId)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));
        if (string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("A record id is required.", nameof(recordId));
    }
}

internal sealed record JsonColdStoreIndexDocument(Dictionary<string, List<string>> Buckets);
