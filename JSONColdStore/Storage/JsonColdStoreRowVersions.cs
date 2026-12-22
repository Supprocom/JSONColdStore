using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The numbers of the row versions, one rising sequence for the whole store in <c>_transactions/rowversion.json</c>,
/// so that no record gets a number twice: not after it was deleted and added again, not after a restart and not
/// after a transaction that was rolled back. The commit counter can't serve for that: it does not rise between the
/// saves of one transaction. The writer lock must be held.
/// </summary>
internal static class JsonColdStoreRowVersions
{
    /// <summary>A number above every number issued before and above <paramref name="seen"/>.</summary>
    internal static async Task<ulong> IssueAsync(
        JsonColdStoreOptions options,
        ulong seen,
        CancellationToken cancellationToken)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(
            options.DatabaseDirectory,
            "_transactions",
            "rowversion.json");
        var last = 0UL;
        // A file that can't be read is an error, never a start from 0.
        if (JsonColdStoreFileSystem.FileExists(path))
        {
            JsonColdStoreFileGuard.ThrowIfReparsePoint(path, "The JSONColdStore row version counter cannot be a reparse point.");
            last = (JsonSerializer.Deserialize<Counter>(JsonColdStoreFileReader.ReadAllBytesShared(path))
                ?? throw new InvalidDataException($"The JSONColdStore row version counter '{path}' holds no number.")).Last;
        }

        var next = checked(Math.Max(last, seen) + 1);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            options,
            ["_transactions", "rowversion.json"],
            JsonSerializer.SerializeToUtf8Bytes(new Counter(next)),
            cancellationToken).ConfigureAwait(false);
        return next;
    }

    private sealed record Counter(ulong Last);
}
