using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The numbers of the store that may not be given twice, by name, in <c>_transactions/counters.json</c>: the row
/// versions under <c>rowversion</c> (one rising sequence for the whole store), and whatever else needs the highest
/// number ever given, whose entries are kept as they are. A number is written before the save that uses it and is
/// never rolled back. In a store with <c>_heads.json</c> it is written through the journal together with the heads;
/// elsewhere recovery leaves it alone. A snapshot holds a copy of
/// it; it is not encrypted, as it holds numbers and type names that the folder names show anyway. The writer lock
/// must be held from the read to the write.
/// </summary>
internal static class JsonColdStoreCounters
{
    private const string FileName = "counters.json";
    internal static readonly string[] Segments = ["_transactions", FileName];
    internal const string RowVersion = "rowversion";

    /// <summary>
    /// All counters; empty without a file. A file that can't be read is an <see cref="InvalidDataException"/>,
    /// never a start from 0.
    /// </summary>
    internal static async Task<Dictionary<string, ulong>> ReadAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_transactions", FileName);
        if (!File.Exists(path))
        {
            ThrowIfNotAsSaved(options);
            return new Dictionary<string, ulong>(StringComparer.Ordinal);
        }

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(options, path, cancellationToken)
            .ConfigureAwait(false);
        Dictionary<string, ulong> counters;
        try
        {
            counters = JsonSerializer.Deserialize<Dictionary<string, ulong>>(bytes) ?? throw Unreadable(path, null);
        }
        catch (JsonException exception)
        {
            throw Unreadable(path, exception);
        }

        ThrowIfNotAsSaved(options);
        return counters;
    }

    // Not an InvalidDataException: that is a file that can't be read, which a repair writes anew. A file that reads
    // well and is not the one last saved is taken only by a repair that is asked to take the files.
    private static void ThrowIfNotAsSaved(JsonColdStoreOptions options)
    {
        if (!JsonColdStoreHeads.Applies(options))
            return;

        try
        {
            _ = JsonColdStoreHeads.ReadChecked(options, Segments);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
    }

    private static InvalidDataException Unreadable(string path, Exception? inner) =>
        new(
            $"The JSONColdStore counter file '{path}' can't be read: it is cut off, empty or not the JSON that was written. "
            + "Run RepairJsonColdStoreAsync, or delete the file: row versions then go on from the present time.",
            inner);

    /// <summary>Replaces the file, so <paramref name="counters"/> must be all of them, as read and then raised.</summary>
    internal static Task WriteAsync(
        JsonColdStoreOptions options,
        IReadOnlyDictionary<string, ulong> counters,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(counters);
        return JsonColdStoreHeads.Applies(options)
            ? JsonColdStoreHeads.CommitAsync(options, options.Encryption is not null, Segments, bytes, cancellationToken)
            : JsonColdStoreAtomicFileWriter.WriteAsync(options, Segments, bytes, cancellationToken);
    }

    /// <summary>
    /// A row version number above every number issued before and above <paramref name="seen"/>. It is also at least
    /// the present time in ticks: a restored snapshot brings back an older counter, and the records that got a
    /// number since then may be gone with it.
    /// </summary>
    internal static async Task<ulong> IssueRowVersionAsync(
        JsonColdStoreOptions options,
        ulong seen,
        CancellationToken cancellationToken)
    {
        var counters = await ReadAsync(options, cancellationToken).ConfigureAwait(false);
        var above = checked(Math.Max(counters.GetValueOrDefault(RowVersion), seen) + 1);
        var next = Math.Max(above, (ulong)DateTime.UtcNow.Ticks);
        counters[RowVersion] = next;
        await WriteAsync(options, counters, cancellationToken).ConfigureAwait(false);
        return next;
    }
}
