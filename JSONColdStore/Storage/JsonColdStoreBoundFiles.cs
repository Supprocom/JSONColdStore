using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>Where a file lives in its store: the path segments below the store's folder, joined by '/'.</summary>
internal readonly record struct JsonColdStoreFilePath(string Value)
{
    internal static JsonColdStoreFilePath Of(params string[] segments) => new(string.Join('/', segments));

    internal static JsonColdStoreFilePath In(string databaseDirectory, string fullPath) =>
        Of(Path.GetRelativePath(JsonColdStorePathValidator.GetSafeChildPath(databaseDirectory), fullPath)
            .Split(Path.DirectorySeparatorChar));
}

/// <summary>
/// What the store file says about the store's other files, shared by everything that reads and writes them.
/// Format 2 binds a file to its store and its place; format 3 also writes down what was saved, in
/// <c>hashes.json</c>, <c>_old-hashes.json</c> and <c>_heads.json</c>. While a conversion is pending, older files are read too.
/// </summary>
internal sealed class JsonColdStoreFileBinding
{
    internal const int BoundFormat = 2;

    internal const int CheckedFormat = 3;

    internal Guid StoreId { get; set; }

    internal int Format { get; set; } = 1;

    internal bool Pending { get; set; }

    /// <summary>Whether the store is an encrypted one, whose record file names don't show the key.</summary>
    internal bool Encrypted { get; set; }

    /// <summary>Whether every file carries a keyed checksum.</summary>
    internal bool Keyed { get; set; }

    /// <summary>Whether only bound files are accepted.</summary>
    internal bool Strict => Format >= BoundFormat && !Pending;

    /// <summary>Whether records and documents are compared with what was saved.</summary>
    internal bool Checked => Format >= CheckedFormat && !Pending;

    internal void Take(JsonColdStoreStoreMetadata metadata)
    {
        StoreId = metadata.StoreId;
        Format = Math.Max(1, metadata.FileFormat);
        Pending = metadata.FileFormatPending || metadata.EncryptionPending;
        Keyed = metadata.KeyedChecksums;
        Encrypted = metadata.Policy.EncryptionEnabled;
    }
}

/// <summary>
/// What the last saves wrote. <c>hashes.json</c> of an entity holds the SHA-256 of each record file,
/// <c>_old-hashes.json</c> of an old-layout folder that of each of its record files, and <c>_heads.json</c> the
/// SHA-256 of each of those lists, of every index file and of <c>_model.json</c>. A file that is
/// not what was saved, or a saved file that is missing, is an error. Only in a store whose files are bound.
/// </summary>
internal static class JsonColdStoreHeads
{
    internal const string FileName = "_heads.json";

    private static readonly JsonSerializerOptions DocumentJsonOptions = new()
    {
        WriteIndented = true,
    };

    // hashes.json per store folder and entity, kept until the store's commit counter changes.
    private static readonly ConcurrentDictionary<(string Store, string Entity), (long Commits, Dictionary<string, string> Hashes)>
        Kept = new();

    internal static bool Applies(JsonColdStoreOptions options) => options.Files is { Checked: true };

    /// <summary>
    /// Puts the new heads into a save, so they change in the same step as the files. A batch that already holds
    /// them, as a rebuild does, is left as it is.
    /// </summary>
    internal static void AddTo(JsonColdStoreOptions options, JsonColdStoreJournalBatch batch)
    {
        if (!Applies(options) || batch.IsEmpty || batch.TryGet([FileName], out _))
            return;

        var covered = batch.Files.Where(file => Covers(file.Target)).ToArray();
        if (covered.Length == 0)
            return;

        var document = Load(options);
        foreach (var file in covered)
            Set(document, file.Target, file.Content);

        batch.Stage([FileName], Encode(options, document));
    }

    /// <summary>Writes one document through the journal, so that it and the heads change together.</summary>
    internal static async Task CommitAsync(
        JsonColdStoreOptions options,
        bool protectManifests,
        string[] segments,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var batch = new JsonColdStoreJournalBatch();
        batch.Stage(segments, content);
        await CommitAsync(options, protectManifests, batch, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CommitAsync(
        JsonColdStoreOptions options,
        bool protectManifests,
        JsonColdStoreJournalBatch batch,
        CancellationToken cancellationToken)
    {
        var journal = new JsonColdStoreJournal(options, protectManifests);
        await journal.CommitAsync(batch, cancellationToken).ConfigureAwait(false);
        journal.ThrowIfUnfinished();
    }

    /// <summary>The bytes of a document as the last save wrote it, or null when no save wrote it and it isn't there.</summary>
    internal static byte[]? ReadChecked(JsonColdStoreOptions options, string[] segments)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, segments);
        var bytes = ReadIfExists(options.DatabaseDirectory, path);
        var expected = Load(options).Files.GetValueOrDefault(string.Join('/', segments));
        if (string.Equals(Hash(bytes), expected, StringComparison.Ordinal))
            return bytes;

        // Where encryption is required, a plain file in the document's place is reported as that. The counter file
        // is always plain.
        if (bytes is not null && !segments.SequenceEqual(JsonColdStoreCounters.Segments))
        {
            var kind = segments[^1] switch
            {
                "_model.json" => "model catalog",
                "hashes.json" or JsonColdStoreOldLayout.FileName => "hash",
                _ => "index",
            };
            JsonColdStorePayloadCodec.ThrowIfNotEncryptedWhereRequired(bytes, options, kind, path);
        }

        throw Changed(options, path);
    }

    /// <summary>
    /// The record hashes of an entity. They are kept for the commit they were read at; with
    /// <paramref name="reload"/>, as after a file that doesn't agree with them, they are read again.
    /// </summary>
    internal static Dictionary<string, string> RecordHashes(JsonColdStoreOptions options, string entitySegment, bool reload) =>
        KeptHashes(options, entitySegment, ["entities", entitySegment, "hashes.json"], reload);

    /// <summary>The same for the record files of an old-layout folder, as its <c>_old-hashes.json</c> lists them.</summary>
    internal static Dictionary<string, string> OldLayoutHashes(JsonColdStoreOptions options, string folder, bool reload) =>
        KeptHashes(options, folder + "/" + JsonColdStoreOldLayout.FileName, JsonColdStoreOldLayout.Segments(folder), reload);

    private static Dictionary<string, string> KeptHashes(
        JsonColdStoreOptions options,
        string name,
        string[] segments,
        bool reload)
    {
        var key = (options.DatabaseDirectory, name);
        // Nothing is kept of a read made while a save was being applied.
        var pending = JsonColdStoreCommitSequence.HasPendingManifest(options);
        var commits = JsonColdStoreCommitSequence.ReadCount(options);
        if (!reload && !pending && Kept.TryGetValue(key, out var kept) && kept.Commits == commits)
            return kept.Hashes;

        var hashes = ReadList(options, segments);
        if (!pending
            && !JsonColdStoreCommitSequence.HasPendingManifest(options)
            && JsonColdStoreCommitSequence.ReadCount(options) == commits)
        {
            Kept[key] = (commits, hashes);
        }

        return hashes;
    }

    /// <summary>The record hashes of an entity as <c>hashes.json</c> has them, checked against the heads.</summary>
    internal static Dictionary<string, string> ReadRecordHashes(JsonColdStoreOptions options, string entitySegment) =>
        ReadList(options, ["entities", entitySegment, "hashes.json"]);

    private static Dictionary<string, string> ReadList(JsonColdStoreOptions options, string[] segments)
    {
        var bytes = ReadChecked(options, segments);
        return bytes is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : DecodeHashes(options, segments, bytes);
    }

    internal static byte[]? ReadIfExists(string root, string path) =>
        JsonColdStoreFileSystem.FileExists(path) ? JsonColdStoreSafeFiles.ReadAllBytes(root, path) : null;

    // A read that runs beside a writer is repeated as a whole by ReadConsistentAsync, so nothing waits here.
    internal static InvalidDataException Changed(JsonColdStoreOptions options, string path) => new(
        JsonColdStoreCommitSequence.HasPendingManifest(options)
            ? $"The JSONColdStore file '{path}' can't be checked: a save was interrupted and is still waiting to be "
                + "finished, which this process may not be able to do. Open the store once with a process that may "
                + "write to it. Nothing was changed."
            : $"The JSONColdStore file '{path}' is not what was last saved: it was changed, replaced or removed. "
                + "Restore the whole store from a backup, or call RepairJsonColdStoreAsync(takeFilesAsTheyAre: true) "
                + "to keep the files as they are now. Nothing was changed.");

    /// <summary>
    /// Writes <c>hashes.json</c>, the lists of the old-layout folders and the heads from the files as they are, in
    /// one save: at the end of a conversion and in a repair that was asked to take the files as they are.
    /// </summary>
    internal static async Task RebuildAsync(
        JsonColdStoreOptions options,
        bool protectManifests,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? oldFolders,
        Func<string, byte[], IEnumerable<string>>? findIds = null)
    {
        var batch = new JsonColdStoreJournalBatch();
        var heads = new HeadsDocument();
        var unnamed = new List<string>();
        foreach (var entity in EntityDirectories(options))
        {
            var segment = Path.GetFileName(entity);
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var names = JsonColdStoreRecordNames.For(options, segment);
            foreach (var (recordId, file) in RecordFiles(options, entity, names, findIds))
            {
                if (recordId is not null)
                    hashes[recordId] = Hash(ReadIfExists(options.DatabaseDirectory, file))!;
                // A record whose long name can't be named would drop out of the list.
                else if (names.Sealed && JsonColdStoreSealedNames.IsLong(Path.GetFileNameWithoutExtension(file)))
                    unnamed.Add(file);
            }

            string[] hashesPath = ["entities", segment, "hashes.json"];
            var content = EncodeList(options, hashesPath, hashes);
            batch.Stage(hashesPath, content);
            Set(heads, hashesPath, content);

            foreach (var index in IndexFiles(entity))
                Set(heads, ["entities", segment, "indexes", Path.GetFileName(index)], ReadIfExists(options.DatabaseDirectory, index));
        }

        foreach (var folder in oldFolders ?? [])
        {
            var names = JsonColdStoreRecordNames.ForOldLayout(options, folder);
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (recordId, file) in JsonColdStoreOldLayout.Files(options, folder, names, findIds))
            {
                // Without an id, or a second file of one record.
                if (recordId is null || !hashes.TryAdd(recordId, Hash(ReadIfExists(options.DatabaseDirectory, file))!))
                    unnamed.Add(file);
            }

            var listPath = JsonColdStoreOldLayout.Segments(folder);
            if (hashes.Count > 0)
            {
                var content = EncodeList(options, listPath, hashes);
                batch.Stage(listPath, content);
                Set(heads, listPath, content);
            }
            else if (JsonColdStoreFileSystem.FileExists(
                JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, listPath)))
            {
                batch.Delete(listPath);
            }
        }

        if (unnamed.Count > 0)
            throw CantBeTaken(unnamed);

        // A list of a folder the model doesn't know stays as it is.
        foreach (var folder in JsonColdStoreOldLayout.ListedFolders(options))
        {
            var listPath = JsonColdStoreOldLayout.Segments(folder);
            if (!batch.TryGet(listPath, out _))
                Set(heads, listPath, ReadIfExists(options.DatabaseDirectory, JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, listPath)));
        }

        Set(heads, ["_model.json"], ReadIfExists(options.DatabaseDirectory, ModelPath(options)));
        Set(heads, JsonColdStoreCounters.Segments, ReadIfExists(options.DatabaseDirectory, CountersPath(options)));
        batch.Stage([FileName], Encode(options, heads));
        await CommitAsync(options, protectManifests, batch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the files as they are now as what was saved, when every record and the model can be read at its own
    /// place with the store's keys; otherwise nothing is changed. Returns what differs from what was last saved.
    /// </summary>
    internal static async Task<JsonColdStoreTakenFiles> TakeAsTheyAreAsync(
        JsonColdStoreOptions options,
        bool protectManifests,
        Func<string, byte[], IEnumerable<string>> findIds,
        IReadOnlyCollection<string> oldFolders,
        CancellationToken cancellationToken)
    {
        var verify = options with
        {
            Integrity = options.Integrity with { VerifyOnRead = options.Integrity.EnableChecksums },
        };
        var unreadable = new List<string>();
        foreach (var entity in EntityDirectories(options))
        {
            var records = Path.Combine(entity, "records");
            if (!JsonColdStoreFileSystem.DirectoryExists(records))
                continue;

            var names = JsonColdStoreRecordNames.ForDirectory(options, records);
            unreadable.AddRange(Directory.EnumerateFiles(records, "*.jcs")
                .Where(file => !CanBeRead(verify, file) || RecordId(verify, names, file, findIds) is null));
        }

        foreach (var folder in oldFolders)
        {
            var names = JsonColdStoreRecordNames.ForOldLayout(options, folder);
            unreadable.AddRange(JsonColdStoreOldLayout.Files(verify, folder, names, findIds)
                .Where(found => found.RecordId is null || !JsonColdStoreOldLayout.CanBeRead(verify, found.Path))
                .Select(found => found.Path));
        }

        var model = ModelPath(options);
        if (JsonColdStoreFileSystem.FileExists(model) && !CanBeRead(verify, model))
            unreadable.Add(model);
        if (unreadable.Count > 0)
            throw CantBeTaken(unreadable);

        var taken = Compare(options, findIds, oldFolders);
        await RebuildAsync(options, protectManifests, cancellationToken, oldFolders, findIds).ConfigureAwait(false);
        return taken;
    }

    internal static string? Hash(byte[]? bytes) => bytes is null ? null : JsonColdStoreHashStore.ComputeHash(bytes);

    private static InvalidOperationException CantBeTaken(IEnumerable<string> files) => new(
        "These files can't be read and named with the store's keys at their own place, so nothing was changed: "
        + string.Join(", ", files.Order(StringComparer.Ordinal).Select(path => $"'{path}'"))
        + ". Restore them from a backup or move them out of the store, then repair again.");

    // The record id of a file, or null when its name gives none. A long sealed name that hashes.json doesn't list
    // is named from the record's own key: findIds gives the ids that key can have, and the one whose name is the
    // file's is taken.
    private static string? RecordId(
        JsonColdStoreOptions options,
        JsonColdStoreRecordNames names,
        string file,
        Func<string, byte[], IEnumerable<string>>? findIds)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        if (names.TryId(name) is { } known)
            return known;

        if (findIds is null || !names.Sealed || !JsonColdStoreSealedNames.IsLong(name))
            return null;

        byte[] record;
        try
        {
            record = JsonColdStorePayloadCodec.Decode(
                ReadIfExists(options.DatabaseDirectory, file),
                options,
                JsonColdStoreFilePath.In(options.DatabaseDirectory, file));
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
        {
            return null;
        }

        foreach (var recordId in findIds(names.Folder, record))
            names.Learn(recordId);

        return names.TryId(name);
    }

    private static bool CanBeRead(JsonColdStoreOptions options, string path)
    {
        try
        {
            _ = JsonColdStorePayloadCodec.Decode(
                ReadIfExists(options.DatabaseDirectory, path),
                options,
                JsonColdStoreFilePath.In(options.DatabaseDirectory, path));
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
        {
            return false;
        }
    }

    // What differs between the files and what was last saved. Where the record of that is itself damaged or gone,
    // it is named and what it listed can't be compared.
    private static JsonColdStoreTakenFiles Compare(
        JsonColdStoreOptions options,
        Func<string, byte[], IEnumerable<string>> findIds,
        IReadOnlyCollection<string> oldFolders)
    {
        var taken = new JsonColdStoreTakenFiles([], [], []);
        var root = options.DatabaseDirectory;
        string PathOf(string key) => JsonColdStorePathValidator.GetSafeChildPath(root, key.Split('/'));

        var headsPath = JsonColdStorePathValidator.GetSafeChildPath(root, FileName);
        HeadsDocument? heads = null;
        try
        {
            if (JsonColdStoreFileSystem.FileExists(headsPath))
                heads = Load(options);
            else
                taken.Missing.Add(headsPath);
        }
        catch (Exception exception) when (IsDamage(exception))
        {
            taken.Changed.Add(headsPath);
        }

        var documents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in EntityDirectories(options))
        {
            var segment = Path.GetFileName(entity);
            string[] hashesPath = ["entities", segment, "hashes.json"];
            documents.Add(string.Join('/', hashesPath));
            foreach (var index in IndexFiles(entity))
                documents.Add($"entities/{segment}/indexes/{Path.GetFileName(index)}");

            Dictionary<string, string> saved;
            try
            {
                var bytes = ReadIfExists(options.DatabaseDirectory, PathOf(string.Join('/', hashesPath)));
                if (bytes is null)
                    continue;

                saved = DecodeHashes(options, hashesPath, bytes);
            }
            catch (Exception exception) when (IsDamage(exception))
            {
                if (heads is null)
                    taken.Changed.Add(PathOf(string.Join('/', hashesPath)));

                continue;
            }

            var names = JsonColdStoreRecordNames.For(options, segment);
            foreach (var (recordId, file) in RecordFiles(options, entity, names, findIds))
            {
                if (recordId is null)
                    continue;

                if (!saved.Remove(recordId, out var expected))
                    taken.Added.Add(file);
                else if (!string.Equals(Hash(ReadIfExists(options.DatabaseDirectory, file)), expected, StringComparison.OrdinalIgnoreCase))
                    taken.Changed.Add(file);
            }

            taken.Missing.AddRange(saved.Keys.Order(StringComparer.Ordinal).Select(recordId => Path.Combine(
                entity,
                "records",
                names.Name(recordId) + ".jcs")));
        }

        foreach (var folder in oldFolders.Union(JsonColdStoreOldLayout.ListedFolders(options), StringComparer.Ordinal).ToArray())
        {
            var listPath = JsonColdStoreOldLayout.Segments(folder);
            var key = string.Join('/', listPath);
            var saved = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var bytes = ReadIfExists(options.DatabaseDirectory, PathOf(key));
                if (bytes is not null)
                {
                    documents.Add(key);
                    saved = DecodeHashes(options, listPath, bytes);
                }
            }
            catch (Exception exception) when (IsDamage(exception))
            {
                if (heads is null)
                    taken.Changed.Add(PathOf(key));

                continue;
            }

            // Only the folders the model knows are read as records.
            if (!oldFolders.Contains(folder))
                continue;

            var names = JsonColdStoreRecordNames.ForOldLayout(options, folder);
            foreach (var (recordId, file) in JsonColdStoreOldLayout.Files(options, folder, names, findIds))
            {
                if (recordId is null)
                    continue;

                if (!saved.Remove(recordId, out var expected))
                    taken.Added.Add(file);
                else if (!string.Equals(Hash(ReadIfExists(options.DatabaseDirectory, file)), expected, StringComparison.OrdinalIgnoreCase))
                    taken.Changed.Add(file);
            }

            taken.Missing.AddRange(saved.Keys.Order(StringComparer.Ordinal)
                .Select(recordId => JsonColdStoreOldLayout.PathOf(options, folder, names, recordId)));
        }

        if (JsonColdStoreFileSystem.FileExists(ModelPath(options)))
            documents.Add("_model.json");
        if (JsonColdStoreFileSystem.FileExists(CountersPath(options)))
            documents.Add(string.Join('/', JsonColdStoreCounters.Segments));

        if (heads is null)
            return taken;

        foreach (var key in documents.Union(heads.Files.Keys).Order(StringComparer.Ordinal))
        {
            var path = PathOf(key);
            var actual = Hash(ReadIfExists(options.DatabaseDirectory, path));
            if (!heads.Files.TryGetValue(key, out var expected))
            {
                if (actual is not null)
                    taken.Added.Add(path);
            }
            else if (actual is null)
            {
                taken.Missing.Add(path);
            }
            else if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                taken.Changed.Add(path);
            }
        }

        return taken;
    }

    private static bool IsDamage(Exception exception) =>
        exception is InvalidDataException or CryptographicException or JsonException or InvalidOperationException;

    private static IEnumerable<string> EntityDirectories(JsonColdStoreOptions options)
    {
        var entities = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "entities");
        if (!JsonColdStoreFileSystem.DirectoryExists(entities))
            return [];

        // Behind a link, files outside the store would be hashed and taken for its own.
        JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(entities);
        var directories = Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal).ToArray();
        foreach (var directory in directories)
        {
            JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(directory);
            foreach (var child in Directory.EnumerateDirectories(directory))
                JsonColdStoreDirectoryGuard.ThrowIfReparsePoint(child);
        }

        return directories;
    }

    // The record files a read would take, each with its record id, or null where the name gives none.
    private static IEnumerable<(string? RecordId, string Path)> RecordFiles(
        JsonColdStoreOptions options,
        string entityDirectory,
        JsonColdStoreRecordNames names,
        Func<string, byte[], IEnumerable<string>>? findIds)
    {
        var records = Path.Combine(entityDirectory, "records");
        if (!JsonColdStoreFileSystem.DirectoryExists(records))
            yield break;

        foreach (var file in names.ListFiles(records))
            yield return (RecordId(options, names, file, findIds), file);
    }

    private static IEnumerable<string> IndexFiles(string entityDirectory)
    {
        var indexes = Path.Combine(entityDirectory, "indexes");
        return JsonColdStoreFileSystem.DirectoryExists(indexes)
            ? Directory.EnumerateFiles(indexes, "*.json")
            : [];
    }

    private static string ModelPath(JsonColdStoreOptions options) =>
        JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_model.json");

    private static string CountersPath(JsonColdStoreOptions options) =>
        JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, JsonColdStoreCounters.Segments);

    /// <summary>The file bytes of a list of record hashes.</summary>
    internal static byte[] EncodeList(
        JsonColdStoreOptions options,
        string[] segments,
        SortedDictionary<string, string> hashes) =>
        JsonColdStorePayloadCodec.Encode(
            JsonSerializer.SerializeToUtf8Bytes(hashes, DocumentJsonOptions),
            options,
            JsonColdStoreFilePath.Of(segments));

    internal static Dictionary<string, string> DecodeHashes(JsonColdStoreOptions options, string[] segments, byte[] bytes)
    {
        var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, options, JsonColdStoreFilePath.Of(segments));
        return new Dictionary<string, string>(
            JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [],
            StringComparer.Ordinal);
    }

    private static bool Covers(IReadOnlyList<string> target) =>
        (target.Count == 1 && target[0] == "_model.json")
        || target.SequenceEqual(JsonColdStoreCounters.Segments)
        || (target.Count == 3 && target[0] == "entities" && target[2] == "hashes.json")
        || (target.Count == 2 && target[1] == JsonColdStoreOldLayout.FileName)
        || (target.Count == 4 && target[0] == "entities" && target[2] == "indexes");

    private static void Set(HeadsDocument document, IReadOnlyList<string> target, byte[]? content)
    {
        var key = string.Join('/', target);
        if (content is null)
            document.Files.Remove(key);
        else
            document.Files[key] = Hash(content)!;
    }

    // A missing heads file reads as empty: every document that is there then differs from it.
    private static HeadsDocument Load(JsonColdStoreOptions options)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, FileName);
        var bytes = ReadIfExists(options.DatabaseDirectory, path);
        if (bytes is null)
            return new HeadsDocument();

        JsonColdStorePayloadCodec.ThrowIfNotEncryptedWhereRequired(bytes, options, "heads", path);
        var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, options, JsonColdStoreFilePath.Of(FileName));
        return JsonSerializer.Deserialize<HeadsDocument>(json)
            ?? throw new InvalidDataException("The JSONColdStore heads file is empty.");
    }

    private static byte[] Encode(JsonColdStoreOptions options, HeadsDocument document)
    {
        document.Saves++;
        return JsonColdStorePayloadCodec.Encode(
            JsonSerializer.SerializeToUtf8Bytes(document, DocumentJsonOptions),
            options,
            JsonColdStoreFilePath.Of(FileName));
    }

    private sealed class HeadsDocument
    {
        public long Saves { get; set; }

        public SortedDictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
    }
}

/// <summary>What differed from what was last saved when a repair took the files as they are; full paths.</summary>
internal sealed record JsonColdStoreTakenFiles(List<string> Changed, List<string> Added, List<string> Missing);
