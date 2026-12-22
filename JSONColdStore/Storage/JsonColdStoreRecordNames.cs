using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The record file names (without extension) of one entity folder, as this store writes and reads them: every
/// place that makes or reads such a name asks here. An encrypted store of format 2 or later uses sealed names,
/// which don't show the key; any other store, names made of the key. While a conversion is pending both are read.
/// </summary>
internal sealed class JsonColdStoreRecordNames
{
    // Deriving the two keys once per store and encryption key.
    private static readonly ConditionalWeakTable<JsonColdStoreEncryptionKey, ConcurrentDictionary<Guid, JsonColdStoreSealedNames>>
        Derived = new();

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreJournalBatch? _batch;
    private readonly JsonColdStoreSealedNames? _sealed;
    private readonly bool _pending;
    // Where the ids of this folder are listed: what a long name can be matched against.
    private readonly string[] _list;
    // The names that don't give their id back, with the ids known for them.
    private Dictionary<string, string>? _longIds;

    private JsonColdStoreRecordNames(
        JsonColdStoreOptions options,
        string folder,
        JsonColdStoreJournalBatch? batch,
        string[]? list = null)
    {
        _list = list ?? ["entities", folder, "hashes.json"];
        _options = options;
        _batch = batch;
        Folder = folder;
        if (options is { Encryption: { } encryption, Files: { Encrypted: true, Format: >= JsonColdStoreFileBinding.BoundFormat } files })
        {
            _sealed = SealedFor(encryption.Key, files.StoreId);
            _pending = files.Pending;
        }
    }

    internal string Folder { get; }

    internal bool Sealed => _sealed is not null;

    /// <summary>With a batch, the ids its hash document lists are known too.</summary>
    internal static JsonColdStoreRecordNames For(
        JsonColdStoreOptions options,
        string folder,
        JsonColdStoreJournalBatch? batch = null) => new(options, folder, batch);

    internal static JsonColdStoreRecordNames ForEntity(
        JsonColdStoreOptions options,
        string entityName,
        JsonColdStoreJournalBatch? batch = null) =>
        new(options, JsonColdStoreNameEncoder.EncodePathSegment(entityName), batch);

    /// <summary>For the files of an old-layout folder, which are listed in the folder itself.</summary>
    internal static JsonColdStoreRecordNames ForOldLayout(
        JsonColdStoreOptions options,
        string folder,
        JsonColdStoreJournalBatch? batch = null) =>
        new(options, folder, batch, JsonColdStoreOldLayout.Segments(folder));

    /// <summary>For the files of a records directory.</summary>
    internal static JsonColdStoreRecordNames ForDirectory(
        JsonColdStoreOptions options,
        string recordsDirectory,
        JsonColdStoreJournalBatch? batch = null) =>
        new(options, Path.GetFileName(Path.GetDirectoryName(recordsDirectory))!, batch);

    /// <summary>The name a write gives the record.</summary>
    internal string Name(string recordId) =>
        _sealed?.Name(Folder, recordId) ?? JsonColdStoreNameEncoder.EncodeRecordName(recordId);

    /// <summary>The names a lookup tries, in read order.</summary>
    internal IEnumerable<string> LookupNames(string recordId)
    {
        if (_sealed is not null)
        {
            yield return _sealed.Name(Folder, recordId);
            if (!_pending)
                yield break;
        }

        foreach (var name in KeyNames(recordId))
            yield return name;
    }

    /// <summary>Every name a file of this record can have, also one a lookup no longer tries: what a write removes.</summary>
    internal IEnumerable<string> AllNames(string recordId) =>
        _sealed is null ? KeyNames(recordId) : KeyNames(recordId).Prepend(_sealed.Name(Folder, recordId));

    /// <summary>The names made of the key: the readable one first, where the id has one, then the encoded one.</summary>
    internal static IEnumerable<string> KeyNames(string recordId)
    {
        if (JsonColdStoreNameEncoder.IsExactId(recordId))
        {
            yield return recordId[1..];
            yield break;
        }

        if (JsonColdStoreNameEncoder.TryGetReadableRecordName(recordId) is { } readable)
            yield return readable;

        yield return JsonColdStoreNameEncoder.EncodePathSegment(recordId);
    }

    /// <summary>
    /// The record id of a file name. A name that is none, a sealed name that is not this store's and folder's,
    /// and a long sealed name whose id isn't known are an <see cref="InvalidDataException"/>.
    /// </summary>
    internal string Id(string name)
    {
        if (_sealed is not null)
        {
            if (JsonColdStoreSealedNames.IsSealed(name))
                return _sealed.ReadId(Folder, name);

            if (JsonColdStoreSealedNames.IsLong(name))
            {
                return LongIds().TryGetValue(name, out var id)
                    ? id
                    : throw new InvalidDataException(
                        $"The record file '{Folder}/records/{name}' can't be named: hashes.json doesn't list its key.");
            }
        }

        // Also in a sealed store: a file that still has the name of its key is seen, not passed over.
        return JsonColdStoreNameEncoder.DecodeRecordName(name);
    }

    internal string? TryId(string name)
    {
        try
        {
            return Id(name);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The file name of a record of the old layout, which is the id itself where names aren't sealed.</summary>
    internal string OldLayoutName(string recordId) => _sealed?.Name(Folder, recordId) ?? recordId;

    /// <summary>The id of an old-layout file name. Any text can be a key there, also one that looks sealed.</summary>
    internal string OldLayoutId(string name)
    {
        if (_sealed is not null && JsonColdStoreSealedNames.IsLong(name))
            return LongIds().GetValueOrDefault(name, name);

        if (_sealed is null || !JsonColdStoreSealedNames.IsSealed(name))
            return name;

        try
        {
            return _sealed.ReadId(Folder, name);
        }
        catch (InvalidDataException)
        {
            return name;
        }
    }

    /// <summary>Makes an id known that a long name can't give back. A name it isn't the id of is not changed.</summary>
    internal void Learn(string recordId) => Add(LongIds(), recordId);

    private Dictionary<string, string> LongIds()
    {
        if (_longIds is not null)
            return _longIds;

        _longIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var recordId in ListedIds())
            Add(_longIds, recordId);

        return _longIds;
    }

    // The name is computed from the id, so a wrong list can't give a file a wrong id.
    private void Add(Dictionary<string, string> names, string recordId)
    {
        if (_sealed is not null && Encoding.UTF8.GetByteCount(recordId) > JsonColdStoreSealedNames.MaxSealedIdBytes)
            names[_sealed.Name(Folder, recordId)] = recordId;
    }

    // What the list of the folder names, on disk and in the batch. A document that can't be read lists nothing; it is
    // reported where it is checked.
    private IEnumerable<string> ListedIds()
    {
        var segments = _list;
        var ids = new List<string>();
        var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, segments);
        ids.AddRange(Read(JsonColdStoreHeads.ReadIfExists(_options, path), segments));
        if (_batch?.FindDocument(segments) is JsonColdStoreHeldHashes held)
            ids.AddRange(held.Hashes.Keys);
        else if (_batch is not null && _batch.TryGet(segments, out var staged))
            ids.AddRange(Read(staged, segments));

        return ids;
    }

    private IEnumerable<string> Read(byte[]? bytes, string[] segments)
    {
        if (bytes is null)
            return [];

        try
        {
            var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, _options, JsonColdStoreFilePath.Of(segments));
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)?.Keys.ToArray() ?? [];
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException or JsonException
            or InvalidOperationException)
        {
            return [];
        }
    }

    private static JsonColdStoreSealedNames SealedFor(JsonColdStoreEncryptionKey key, Guid storeId) =>
        Derived.GetValue(key, static _ => new()).GetOrAdd(
            storeId,
            static (id, encryptionKey) =>
            {
                var bytes = encryptionKey.CopyBytes();
                try
                {
                    return new JsonColdStoreSealedNames(bytes, id);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            },
            key);
}
