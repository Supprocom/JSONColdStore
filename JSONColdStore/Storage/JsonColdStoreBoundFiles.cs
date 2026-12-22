using System.Diagnostics;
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
/// <c>hashes.json</c> and <c>_heads.json</c>. While a conversion is pending, older files are read too.
/// </summary>
internal sealed class JsonColdStoreFileBinding
{
    internal const int BoundFormat = 2;

    internal const int CheckedFormat = 3;

    internal Guid StoreId { get; set; }

    internal int Format { get; set; } = 1;

    internal bool Pending { get; set; }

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
    }
}

/// <summary>
/// What the last saves wrote. <c>hashes.json</c> of an entity holds the SHA-256 of each record file, and
/// <c>_heads.json</c> the SHA-256 of every <c>hashes.json</c>, index file and <c>_model.json</c>. A file that is
/// not what was saved, or a saved file that is missing, is an error. Only in a store whose files are bound.
/// </summary>
internal static class JsonColdStoreHeads
{
    internal const string FileName = "_heads.json";

    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions DocumentJsonOptions = new()
    {
        WriteIndented = true,
    };

    internal static bool Applies(JsonColdStoreOptions options) => options.Files is { Checked: true };

    /// <summary>Puts the new heads into a save, so they change in the same step as the files.</summary>
    internal static void AddTo(JsonColdStoreOptions options, JsonColdStoreJournalBatch batch)
    {
        if (!Applies(options) || batch.IsEmpty)
            return;

        var document = Load(options);
        foreach (var file in batch.Files)
        {
            if (Covers(file.Target))
                Set(document, file.Target, file.Content);
        }

        batch.Stage([FileName], Encode(options, document));
    }

    /// <summary>For a document written outside a save.</summary>
    internal static async Task UpdateAsync(
        JsonColdStoreOptions options,
        string[] segments,
        byte[]? content,
        CancellationToken cancellationToken)
    {
        if (!Applies(options))
            return;

        var document = Load(options);
        Set(document, segments, content);
        await JsonColdStoreAtomicFileWriter.WriteAsync(options, [FileName], Encode(options, document), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The bytes of a document as the last save wrote it, or null when no save wrote it and it isn't there.</summary>
    internal static byte[]? ReadChecked(JsonColdStoreOptions options, string[] segments)
    {
        var path = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, segments);
        var key = string.Join('/', segments);
        var (read, agrees) = Settled(
            options,
            () => (Bytes: ReadIfExists(path), Expected: Load(options).Files.GetValueOrDefault(key)),
            value => string.Equals(Hash(value.Bytes), value.Expected, StringComparison.Ordinal));
        return agrees ? read.Bytes : throw Changed(path);
    }

    /// <summary>The record hashes of an entity, checked against the heads.</summary>
    internal static Dictionary<string, string> ReadRecordHashes(JsonColdStoreOptions options, string entitySegment)
    {
        string[] segments = ["entities", entitySegment, "hashes.json"];
        var bytes = ReadChecked(options, segments);
        if (bytes is null)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, options, JsonColdStoreFilePath.Of(segments));
        return new Dictionary<string, string>(
            JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [],
            StringComparer.Ordinal);
    }

    internal static byte[]? ReadIfExists(string path)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(path, "The JSONColdStore file cannot be a reparse point.");
        return JsonColdStoreFileSystem.FileExists(path) ? JsonColdStoreFileReader.ReadAllBytesShared(path) : null;
    }

    /// <summary>
    /// Reads until the file and what it is compared with agree. They differ while another process applies a save;
    /// with no save pending and none applied since the read, the difference is real.
    /// </summary>
    internal static (T Value, bool Agrees) Settled<T>(JsonColdStoreOptions options, Func<T> read, Func<T, bool> agrees)
    {
        var watch = Stopwatch.StartNew();
        var delay = InitialRetryDelay;
        var quiet = 0;
        while (true)
        {
            var before = JsonColdStoreCommitSequence.ReadCount(options);
            var value = read();
            if (agrees(value))
                return (value, true);

            quiet = !SavePending(options) && JsonColdStoreCommitSequence.ReadCount(options) == before ? quiet + 1 : 0;
            if (quiet >= 2 || watch.Elapsed >= options.WriterLockTimeout)
                return (value, false);

            Thread.Sleep(delay);
            delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay;
        }
    }

    internal static InvalidDataException Changed(string path) => new(
        $"The JSONColdStore file '{path}' is not what was last saved: it was changed, replaced or removed. "
        + "Restore it from a backup. Nothing was changed.");

    /// <summary>
    /// Writes <c>hashes.json</c> and the heads from the files as they are: at the end of a conversion and in a repair.
    /// </summary>
    internal static async Task RebuildAsync(JsonColdStoreOptions options, CancellationToken cancellationToken)
    {
        var heads = new HeadsDocument();
        var entities = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "entities");
        if (JsonColdStoreFileSystem.DirectoryExists(entities))
        {
            foreach (var entity in Directory.EnumerateDirectories(entities).Order(StringComparer.Ordinal))
            {
                var segment = Path.GetFileName(entity);
                var records = Path.Combine(entity, "records");
                var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
                if (JsonColdStoreFileSystem.DirectoryExists(records))
                {
                    foreach (var file in JsonColdStoreRecordFiles.Enumerate(records))
                    {
                        string recordId;
                        try
                        {
                            recordId = JsonColdStoreNameEncoder.DecodeRecordName(Path.GetFileNameWithoutExtension(file));
                        }
                        catch (InvalidDataException)
                        {
                            continue;
                        }

                        hashes[recordId] = Hash(ReadIfExists(file))!;
                    }
                }

                string[] hashesPath = ["entities", segment, "hashes.json"];
                var content = JsonColdStorePayloadCodec.Encode(
                    JsonSerializer.SerializeToUtf8Bytes(hashes, DocumentJsonOptions),
                    options,
                    JsonColdStoreFilePath.Of(hashesPath));
                await JsonColdStoreAtomicFileWriter.WriteAsync(options, hashesPath, content, cancellationToken)
                    .ConfigureAwait(false);
                Set(heads, hashesPath, content);

                var indexes = Path.Combine(entity, "indexes");
                if (!JsonColdStoreFileSystem.DirectoryExists(indexes))
                    continue;

                foreach (var index in Directory.EnumerateFiles(indexes, "*.json"))
                    Set(heads, ["entities", segment, "indexes", Path.GetFileName(index)], ReadIfExists(index));
            }
        }

        var model = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_model.json");
        Set(heads, ["_model.json"], ReadIfExists(model));
        await JsonColdStoreAtomicFileWriter.WriteAsync(options, [FileName], Encode(options, heads), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static string? Hash(byte[]? bytes) => bytes is null ? null : JsonColdStoreHashStore.ComputeHash(bytes);

    private static bool SavePending(JsonColdStoreOptions options)
    {
        var pending = JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, "_transactions", "pending");
        return JsonColdStoreFileSystem.DirectoryExists(pending)
            && Directory.EnumerateFiles(pending, "*.json").Any();
    }

    private static bool Covers(IReadOnlyList<string> target) =>
        (target.Count == 1 && target[0] == "_model.json")
        || (target.Count == 3 && target[0] == "entities" && target[2] == "hashes.json")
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
        var bytes = ReadIfExists(JsonColdStorePathValidator.GetSafeChildPath(options.DatabaseDirectory, FileName));
        if (bytes is null)
            return new HeadsDocument();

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
