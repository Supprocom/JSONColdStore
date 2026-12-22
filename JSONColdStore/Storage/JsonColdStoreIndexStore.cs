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

    // With a batch, documents are staged into it and reads see what it holds.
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

        var document = await ReadDocumentAsync(entityName, indexName, cancellationToken);
        return document.Buckets.TryGetValue(indexKey, out var bucket)
            ? bucket.Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    internal bool DocumentExists(string entityName, string indexName)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("An index name is required.", nameof(indexName));

        if (_batch is not null && _batch.TryGet(GetIndexPathSegments(entityName, indexName), out var staged))
            return staged is not null;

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

    private async Task<JsonColdStoreIndexDocument> ReadDocumentAsync(
        string entityName,
        string indexName,
        CancellationToken cancellationToken)
    {
        var path = GetIndexPath(entityName, indexName);
        var segments = GetIndexPathSegments(entityName, indexName);
        byte[]? bytes = null;
        if (_batch is not null && _batch.TryGet(segments, out var staged))
        {
            bytes = staged;
        }
        else if (IndexDocumentFileExists(entityName, indexName, path) || JsonColdStoreHeads.Applies(_options))
        {
            // With heads, a document that was saved has to be there, as it was saved.
            bytes = JsonColdStoreHeads.Applies(_options)
                ? JsonColdStoreHeads.ReadChecked(_options, segments)
                : await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken);
        }

        if (bytes is null)
            return new JsonColdStoreIndexDocument(new Dictionary<string, List<string>>(StringComparer.Ordinal));

        // With RequireEncryptedStore a plain index file is not one the store wrote. Rebuild replaces it unread.
        if (_options.Encryption?.RequireEncryptedStore == true
            && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
        {
            throw new InvalidOperationException(
                $"The JSONColdStore index file '{path}' is not encrypted, and the store requires encrypted payloads. "
                + "It was not used. Rebuild the JSONColdStore indexes to replace it.");
        }

        var json = DecodeDocument(bytes, JsonColdStoreFilePath.Of([.. GetIndexPathSegments(entityName, indexName)]));
        var document = JsonSerializer.Deserialize<JsonColdStoreIndexDocument>(
            json,
            IndexJsonOptions);

        // Taken as an empty index, or one with an empty bucket, it would answer queries with too few records.
        if (document is null || document.Buckets is null || document.Buckets.Values.Any(bucket => bucket is null))
        {
            throw new InvalidDataException(
                $"The JSONColdStore index file '{path}' is damaged: it holds null where record ids belong. "
                + "It was not used. Rebuild the JSONColdStore indexes to replace it.");
        }

        return document;
    }

    private async Task WriteDocumentAsync(
        string entityName,
        string indexName,
        JsonColdStoreIndexDocument document,
        CancellationToken cancellationToken)
    {
        var segments = GetIndexPathSegments(entityName, indexName);
        var bytes = Serialize(segments, document);
        if (_batch is not null)
        {
            _batch.Stage(segments, bytes);
            return;
        }

        if (JsonColdStoreHeads.Applies(_options))
        {
            await JsonColdStoreHeads.CommitAsync(_options, _protectDocuments, segments, bytes, cancellationToken);
            return;
        }

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            segments,
            bytes,
            cancellationToken);
    }

    internal byte[] Serialize(string[] target, JsonColdStoreIndexDocument document) =>
        EncodeDocument(
            JsonSerializer.SerializeToUtf8Bytes(document, IndexJsonOptions),
            JsonColdStoreFilePath.Of(target));

    // In a store whose files are bound, a document is an envelope with either key.
    private byte[] EncodeDocument(ReadOnlySpan<byte> json, JsonColdStoreFilePath place) =>
        _protectDocuments || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(json, _options, place)
            : json.ToArray();

    private byte[] DecodeDocument(ReadOnlySpan<byte> bytes, JsonColdStoreFilePath place)
    {
        // An encrypted or bound envelope is also read by a reader that opened before the store was switched.
        if ((_protectDocuments && JsonColdStorePayloadCodec.IsEnvelope(bytes))
            || JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes)
            || JsonColdStorePayloadCodec.IsBoundEnvelope(bytes))
        {
            return JsonColdStorePayloadCodec.Decode(bytes, _options, place);
        }

        if (_options.Files is { Strict: true })
            throw new InvalidDataException($"The JSONColdStore index file '{place.Value}' is plain, and the store's files are not.");

        return bytes.ToArray();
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
        if (!File.Exists(path))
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
