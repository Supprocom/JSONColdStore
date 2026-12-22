using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// A save that counted, was applied in part, and then lost the content of a later step is set aside in
/// <c>_transactions/failed/</c> (its manifest <c>&lt;id&gt;.json</c> and its staged files in <c>&lt;id&gt;/</c>). The store holds some of its
/// records new and some old. The note <c>&lt;id&gt;.note</c> is written BEFORE the save is set aside, with the atomic writer: a kill in
/// between leaves the manifest pending, so the next start sets it aside again and writes the note again. A note that can't be read
/// counts as "partly in place" too (its name is the id), never as an error of its own. As long as a note lies in failed/, Verify
/// fails and names the save, and every start of a writer warns. A Repair rebuilds the indexes over what is there and moves the save
/// to <c>_transactions/handled/</c>, so that it is kept but no longer reported. In a store with <c>_heads.json</c> the files
/// are not what was saved, so only a Repair that is asked to take them does that; a plain one stops before it changes anything.
/// </summary>
internal static class JsonColdStorePartialSaves
{
    internal const string NoteSuffix = ".note";

    /// <summary>What to do about a partly applied save in a store with <c>_heads.json</c>.</summary>
    internal const string TakeOrRestore =
        "To go on, call RepairJsonColdStoreAsync(takeFilesAsTheyAre: true) to keep the files as they are now, "
        + "or restore the whole store from a backup.";

    internal static bool HasHeads(JsonColdStoreOptions options) =>
        JsonColdStoreFileSystem.FileExists(
            JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, JsonColdStoreHeads.FileName));

    private static readonly JsonSerializerOptions NoteJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    internal static async Task WriteNoteAsync(
        JsonColdStoreOptions options,
        string id,
        JsonColdStoreJournalContentMissingException exception,
        CancellationToken cancellationToken)
    {
        if (exception.Done.Count == 0)
            return;

        var note = new PartialSaveNote(id, exception.Done.ToArray(), exception.Missing.ToArray(), exception.NotApplied.ToArray(), exception.Message);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            options,
            ["_transactions", "failed", id + NoteSuffix],
            JsonSerializer.SerializeToUtf8Bytes(note, NoteJsonOptions),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The notes of saves that lie partly applied in failed/.</summary>
    internal static IReadOnlyList<PartialSaveNote> Find(JsonColdStoreOptions options)
    {
        var failed = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_transactions", "failed");
        if (!JsonColdStoreFileSystem.DirectoryExists(failed))
            return [];

        var notes = new List<PartialSaveNote>();
        foreach (var path in Directory.EnumerateFiles(failed, "*" + NoteSuffix).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(path)[..^NoteSuffix.Length];
            PartialSaveNote? note = null;
            try
            {
                note = JsonSerializer.Deserialize<PartialSaveNote>(JsonColdStoreSafeFiles.ReadAllBytes(options.RootDirectory, path), NoteJsonOptions);
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                // Cut by a kill, or not readable: the save is still only partly in place.
            }

            // The file's name says which save it is; a note without one of its lists counts as unreadable.
            notes.Add(note is { Done: not null, Missing: not null, NotApplied: not null }
                ? note with { Id = id }
                : new PartialSaveNote(id, [], [], [], "The note of this save can't be read."));
        }

        return notes;
    }

    internal static void ThrowIfAny(JsonColdStoreOptions options)
    {
        var notes = Find(options);
        if (notes.Count == 0)
            return;

        throw new InvalidDataException(
            $"{notes.Count} save(s) that counted are only partly in the store, so some records are new and some are old: "
            + string.Join(" ", notes.Select(note => note.Done.Length == 0 && note.Missing.Length == 0
                ? $"[{note.Id}] (its note can't be read; see the files in the folder)."
                : $"[{note.Id}] done: {string.Join(", ", note.Done)}; missing: {string.Join(", ", note.Missing)}; "
                    + $"not applied: {(note.NotApplied.Length == 0 ? "none" : string.Join(", ", note.NotApplied))}."))
            + " What was replaced can't be restored, and the content of the missing files is gone. "
            + $"Their files are in '{Path.Combine(options.DatabaseDirectory, "_transactions", "failed")}'. "
            + (HasHeads(options)
                ? TakeOrRestore
                : "Run Repair to rebuild the indexes over what is there; it moves the save to _transactions/handled."));
    }

    /// <summary>After a repair has rebuilt the indexes: the partly applied saves are kept in handled/ and no longer reported.</summary>
    internal static int MarkHandled(JsonColdStoreOptions options)
    {
        var notes = Find(options);
        foreach (var note in notes)
        {
            var failed = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_transactions", "failed");
            var handled = JsonColdStoreDirectoryGuard.CreateDirectory(options, "_transactions", "handled");
            if (JsonColdStoreFileSystem.DirectoryExists(Path.Combine(failed, note.Id)))
                JsonColdStoreSafeFiles.Move(
                    options.RootDirectory, Path.Combine(failed, note.Id), Path.Combine(handled, note.Id), overwrite: false);

            var manifest = Path.Combine(failed, note.Id + ".json");
            if (JsonColdStoreFileSystem.FileExists(manifest))
                JsonColdStoreSafeFiles.Move(
                    options.RootDirectory, manifest, Path.Combine(handled, note.Id + ".json"), overwrite: true);

            JsonColdStoreSafeFiles.Move(
                options.RootDirectory,
                Path.Combine(failed, note.Id + NoteSuffix),
                Path.Combine(handled, note.Id + NoteSuffix),
                overwrite: true);
        }

        return notes.Count;
    }

    internal sealed record PartialSaveNote(string Id, string[] Done, string[] Missing, string[] NotApplied, string Message);
}
