using System.Security.Cryptography;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// Keeps <c>entities/&lt;entity&gt;/hashes.json</c>: for each record id, the lowercase hex SHA-256 of
/// the exact bytes written to the record file. With a batch the document is staged into the
/// same journal entry as the record, and reads see the batch's pending version.
/// </summary>
internal sealed class JsonColdStoreHashStore
{
    private static readonly JsonSerializerOptions HashJsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly bool _protectDocuments;
    private readonly JsonColdStoreJournalBatch? _batch;

    internal JsonColdStoreHashStore(
        JsonColdStoreOptions options,
        bool protectDocuments,
        JsonColdStoreJournalBatch? batch = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protectDocuments = protectDocuments;
        _batch = batch;
    }

    internal static string ComputeHash(ReadOnlySpan<byte> recordFileBytes) =>
        Convert.ToHexStringLower(SHA256.HashData(recordFileBytes));

    /// <summary>The stored hash for a record id, or null when none is stored.</summary>
    internal async Task<string?> ReadHashAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        var hashes = await ReadDocumentAsync(entityName, cancellationToken).ConfigureAwait(false);
        return hashes.TryGetValue(recordId, out var hash) ? hash : null;
    }

    internal async Task SetAsync(
        string entityName,
        string recordId,
        string hash,
        CancellationToken cancellationToken = default)
    {
        var hashes = await ReadDocumentAsync(entityName, cancellationToken).ConfigureAwait(false);
        hashes[recordId] = hash;
        await WriteDocumentAsync(entityName, hashes, cancellationToken).ConfigureAwait(false);
    }

    internal async Task RemoveAsync(
        string entityName,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        var hashes = await ReadDocumentAsync(entityName, cancellationToken).ConfigureAwait(false);
        if (hashes.Remove(recordId))
            await WriteDocumentAsync(entityName, hashes, cancellationToken).ConfigureAwait(false);
    }

    internal Task<Dictionary<string, string>> ReadAllAsync(
        string entityName,
        CancellationToken cancellationToken = default) =>
        ReadDocumentAsync(entityName, cancellationToken);

    internal Task WriteAllAsync(
        string entityName,
        Dictionary<string, string> hashes,
        CancellationToken cancellationToken = default) =>
        WriteDocumentAsync(entityName, hashes, cancellationToken);

    private async Task<Dictionary<string, string>> ReadDocumentAsync(
        string entityName,
        CancellationToken cancellationToken)
    {
        var segments = GetPathSegments(entityName);
        byte[] bytes;
        if (_batch is not null && _batch.TryGet(segments, out var pending))
        {
            if (pending is null)
                return new Dictionary<string, string>(StringComparer.Ordinal);

            bytes = pending;
        }
        else
        {
            var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. segments]);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(
                path,
                "The JSONColdStore hash document cannot be a reparse point.");
            var checkedBytes = JsonColdStoreHeads.Applies(_options)
                ? JsonColdStoreHeads.ReadChecked(_options, segments)
                : null;
            if (checkedBytes is null && !JsonColdStoreFileSystem.FileExists(path))
                return new Dictionary<string, string>(StringComparer.Ordinal);

            bytes = checkedBytes
                ?? await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
                    .ConfigureAwait(false);
        }

        // The content decides: a store being encrypted holds plain and protected documents side by side.
        var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, _options, JsonColdStoreFilePath.Of(segments));
        var document = JsonSerializer.Deserialize<Dictionary<string, string>>(json, HashJsonOptions);
        return document is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(document, StringComparer.Ordinal);
    }

    private async Task WriteDocumentAsync(
        string entityName,
        Dictionary<string, string> hashes,
        CancellationToken cancellationToken)
    {
        var ordered = new SortedDictionary<string, string>(hashes, StringComparer.Ordinal);
        var json = JsonSerializer.SerializeToUtf8Bytes(ordered, HashJsonOptions);
        var segments = GetPathSegments(entityName);
        var bytes = _protectDocuments || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(json, _options, JsonColdStoreFilePath.Of(segments))
            : json;
        if (_batch is not null)
        {
            _batch.Stage(segments, bytes);
            return;
        }

        if (JsonColdStoreHeads.Applies(_options))
        {
            await JsonColdStoreHeads.CommitAsync(_options, _protectDocuments, segments, bytes, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await JsonColdStoreAtomicFileWriter.WriteAsync(_options, segments, bytes, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static string[] GetPathSegments(string entityName) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "hashes.json",
    ];
}
