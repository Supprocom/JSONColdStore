using System.Globalization;

namespace JSONColdStore.Storage;

/// <summary>What the quarantine folders of a store hold.</summary>
internal readonly record struct JsonColdStoreQuarantineSummary(int Count, long Bytes, DateTimeOffset? Oldest);

internal static class JsonColdStoreQuarantineNotice
{
    private static readonly string[] Folders = ["records", "kept"];

    /// <summary>
    /// Counts the record files in <c>_quarantine/records</c> and <c>_quarantine/kept</c>. Links are not followed;
    /// <paramref name="onUnsafePath"/> gets each one that was skipped.
    /// </summary>
    internal static JsonColdStoreQuarantineSummary Summarize(string databaseDirectory, Action<string>? onUnsafePath = null)
    {
        var count = 0;
        long bytes = 0;
        DateTime? oldest = null;
        foreach (var folder in Folders)
        {
            var directory = JsonColdStorePathValidator.GetSafeChildPath(databaseDirectory, "_quarantine", folder);
            if (!Directory.Exists(directory))
                continue;

            if (JsonColdStoreDirectoryWalker.IsReparsePoint(directory))
            {
                onUnsafePath?.Invoke(directory);
                continue;
            }

            try
            {
                // 0.2.0 wrote the files flat; from 0.2.1 they are in one folder per entity.
                var files = Directory.EnumerateFiles(directory)
                    .Concat(Directory.EnumerateDirectories(directory)
                        .Where(sub =>
                        {
                            if (!JsonColdStoreDirectoryWalker.IsReparsePoint(sub))
                                return true;

                            onUnsafePath?.Invoke(sub);
                            return false;
                        })
                        .SelectMany(sub => Directory.EnumerateFiles(sub)));
                foreach (var file in files.Where(JsonColdStoreRecordFiles.IsRecordFileName))
                {
                    if (JsonColdStoreDirectoryWalker.IsReparsePoint(file))
                    {
                        onUnsafePath?.Invoke(file);
                        continue;
                    }

                    var info = new FileInfo(file);
                    count++;
                    bytes += info.Length;
                    var written = info.LastWriteTimeUtc;
                    if (oldest is null || written < oldest)
                        oldest = written;
                }
            }
            catch (IOException)
            {
                onUnsafePath?.Invoke(directory);
            }
            catch (UnauthorizedAccessException)
            {
                onUnsafePath?.Invoke(directory);
            }
        }

        return new JsonColdStoreQuarantineSummary(
            count,
            bytes,
            oldest is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null);
    }

    /// <summary>
    /// The warning for a writer that opens a store with quarantined files, or null when there is nothing to say.
    /// Without a <c>_quarantine</c> folder it costs one existence check.
    /// To be called once when a writer opens the store.
    /// </summary>
    internal static string? Describe(string databaseDirectory)
    {
        var quarantine = Path.Combine(databaseDirectory, "_quarantine");
        if (!Directory.Exists(quarantine))
            return null;

        var summary = Summarize(databaseDirectory);
        if (summary.Count == 0)
            return null;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"The store holds {summary.Count} quarantined {(summary.Count == 1 ? "file" : "files")} "
            + $"({summary.Bytes} bytes), the oldest from {summary.Oldest!.Value.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z, "
            + $"in '{quarantine}'. The library never deletes them; look at them and delete what is not needed.");
    }
}
