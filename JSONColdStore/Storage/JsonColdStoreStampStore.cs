using System.Collections.Immutable;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// Size and last-write time of a record file as the library last wrote or took it over.
/// ByHand: the content it took over was not written by the library.
/// </summary>
internal readonly record struct JsonColdStoreFileStamp(long Size, long Ticks, bool ByHand = false)
{
    internal bool Matches(long size, long ticks) => Size == size && Ticks == ticks;
}

/// <summary>
/// Keeps <c>entities/&lt;entity&gt;/stamps.json</c> of a plain store: for each record id the stamp of its file, so
/// that a file changed by somebody else is seen without opening it. It is staged into the same journal entry as
/// the record and written last.
/// </summary>
internal sealed class JsonColdStoreStampStore
{
    private static readonly JsonSerializerOptions StampJsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreJournalBatch _batch;

    internal JsonColdStoreStampStore(JsonColdStoreOptions options, JsonColdStoreJournalBatch batch)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _batch = batch ?? throw new ArgumentNullException(nameof(batch));
    }

    /// <summary>Whether the batch holds a change of the entity's stamps, so that they are not yet what the disk has.</summary>
    internal bool IsStaged(string entityName) => _batch.FindDocument(GetPathSegments(entityName)) is not null;

    /// <summary>The stamps of the entity, and whether there is a stamps document at all.</summary>
    internal async Task<(bool Exists, ImmutableSortedDictionary<string, JsonColdStoreFileStamp> Stamps)> ReadAsync(
        string entityName,
        CancellationToken cancellationToken)
    {
        var segments = GetPathSegments(entityName);
        if (_batch.FindDocument(segments) is JsonColdStoreHeldStamps held)
            return (true, held.Stamps);

        var empty = ImmutableSortedDictionary.Create<string, JsonColdStoreFileStamp>(StringComparer.Ordinal);
        var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, [.. segments]);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(path, "The JSONColdStore stamp document cannot be a reparse point.");
        if (!JsonColdStoreFileSystem.FileExists(path))
            return (false, empty);

        JsonColdStoreDirectoryGuard.ThrowIfLinkInFolders(_options.DatabaseDirectory, segments);

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, path, cancellationToken)
            .ConfigureAwait(false);
        Dictionary<string, long[]>? document;
        try
        {
            document = JsonSerializer.Deserialize<Dictionary<string, long[]>>(bytes, StampJsonOptions);
        }
        catch (JsonException)
        {
            // A damaged document says nothing: every record is compared by its content and written anew.
            return (false, empty);
        }

        var stamps = empty.ToBuilder();
        foreach (var (recordId, values) in document ?? [])
        {
            if (values is { Length: >= 2 })
                stamps[recordId] = new JsonColdStoreFileStamp(values[0], values[1], values.Length > 2 && values[2] != 0);
        }

        return (true, stamps.ToImmutable());
    }

    internal async Task SetAsync(
        string entityName,
        string recordId,
        JsonColdStoreFileStamp stamp,
        CancellationToken cancellationToken)
    {
        var (_, stamps) = await ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
        Stage(entityName, stamps.SetItem(recordId, stamp));
    }

    internal async Task RemoveAsync(string entityName, string recordId, CancellationToken cancellationToken)
    {
        var (_, stamps) = await ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
        if (stamps.ContainsKey(recordId))
            Stage(entityName, stamps.Remove(recordId));
    }

    internal void Stage(string entityName, ImmutableSortedDictionary<string, JsonColdStoreFileStamp> stamps) =>
        _batch.StageTrailingDocument(GetPathSegments(entityName), new JsonColdStoreHeldStamps(stamps));

    internal static byte[] Serialize(ImmutableSortedDictionary<string, JsonColdStoreFileStamp> stamps)
    {
        var document = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var (recordId, stamp) in stamps)
            document[recordId] = stamp.ByHand ? [stamp.Size, stamp.Ticks, 1] : [stamp.Size, stamp.Ticks];

        return JsonSerializer.SerializeToUtf8Bytes(document, StampJsonOptions);
    }

    internal static string[] GetPathSegments(string entityName) =>
    [
        "entities",
        JsonColdStoreNameEncoder.EncodePathSegment(entityName),
        "stamps.json",
    ];
}

/// <summary>A held <c>stamps.json</c>, written once at the commit. Only plain stores have one.</summary>
internal sealed class JsonColdStoreHeldStamps(
    ImmutableSortedDictionary<string, JsonColdStoreFileStamp> stamps) : IJsonColdStoreBatchDocument
{
    internal ImmutableSortedDictionary<string, JsonColdStoreFileStamp> Stamps { get; } = stamps;

    // Only plain stores have stamps, so the bytes are bound to no place.
    public byte[] ToFileBytes(string[] target) => JsonColdStoreStampStore.Serialize(Stamps);
}
