using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The numbers of the store that may not be given twice, by name, in <c>_transactions/counters.json</c>: the row
/// versions under <c>rowversion</c> (one rising sequence for the whole store), and whatever else needs the highest
/// number ever given. A number is written before the save that uses it and is never rolled back. The file is not
/// part of the journal, so recovery leaves it alone; a snapshot holds a copy of it; it is not encrypted, as it
/// holds numbers and type names that the folder names show anyway. The writer lock must be held from the read to
/// the write.
/// </summary>
internal static class JsonColdStoreCounters
{
    private const string FileName = "counters.json";
    internal const string RowVersion = "rowversion";

    /// <summary>
    /// All counters; empty without a file. A file that can't be read is an <see cref="InvalidDataException"/>,
    /// never a start from 0.
    /// </summary>
    internal static Task<Dictionary<string, ulong>> ReadAsync(
        JsonColdStoreOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_transactions", FileName);
        if (!JsonColdStoreFileSystem.FileExists(path))
            return Task.FromResult(new Dictionary<string, ulong>(StringComparer.Ordinal));

        JsonColdStoreFileGuard.ThrowIfReparsePoint(path, "The JSONColdStore counter file cannot be a reparse point.");
        try
        {
            return Task.FromResult(
                JsonSerializer.Deserialize<Dictionary<string, ulong>>(JsonColdStoreFileReader.ReadAllBytesShared(path))
                    ?? throw Unreadable(path, null));
        }
        catch (JsonException exception)
        {
            throw Unreadable(path, exception);
        }
    }

    private static InvalidDataException Unreadable(string path, Exception? inner) =>
        new(
            $"The JSONColdStore counter file '{path}' can't be read: it is cut off, empty or not the JSON that was written. "
            + "Run RepairJsonColdStoreAsync, or delete the file: row versions then go on from the present time and "
            + "generated keys from the highest stored number.",
            inner);

    /// <summary>Replaces the file, so <paramref name="counters"/> must be all of them, as read and then raised.</summary>
    internal static Task WriteAsync(
        JsonColdStoreOptions options,
        IReadOnlyDictionary<string, ulong> counters,
        CancellationToken cancellationToken) =>
        JsonColdStoreAtomicFileWriter.WriteAsync(
            options,
            ["_transactions", FileName],
            JsonSerializer.SerializeToUtf8Bytes(counters),
            cancellationToken);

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
