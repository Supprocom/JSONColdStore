using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONColdStore.Storage;

/// <summary>
/// The record file names (without extension) of one entity folder, as this store writes and reads them: every
/// place that makes or reads such a name asks here. An encrypted store of format 3 uses sealed names, which don't
/// show the key; any other store, names made of the key. While a conversion is pending both are read.
/// </summary>
internal sealed class JsonColdStoreRecordNames
{
    // Deriving the two keys once per store and encryption key.
    private static readonly ConditionalWeakTable<JsonColdStoreEncryptionKey, ConcurrentDictionary<Guid, JsonColdStoreSealedNames>>
        Derived = new();

    private readonly JsonColdStoreOptions _options;
    private readonly JsonColdStoreSealedNames? _sealed;
    private readonly bool _pending;
    // Where the ids of this folder are listed: what a long name can be matched against.
    private readonly string[] _list;
    // The names that don't give their id back, with the ids known for them.
    private Dictionary<string, string>? _longIds;

    private JsonColdStoreRecordNames(JsonColdStoreOptions options, string folder, string[]? list = null)
    {
        _list = list ?? ["entities", folder, "hashes.json"];
        _options = options;
        Folder = folder;
        if (options is { Encryption: { } encryption, Files: { Encrypted: true, Format: >= JsonColdStoreFileBinding.CheckedFormat } files })
        {
            _sealed = SealedFor(encryption.Key, files.StoreId);
            _pending = files.Pending;
        }
    }

    internal string Folder { get; }

    internal bool Sealed => _sealed is not null;

    internal static JsonColdStoreRecordNames For(JsonColdStoreOptions options, string folder) => new(options, folder);

    internal static JsonColdStoreRecordNames ForEntity(JsonColdStoreOptions options, string entityName) =>
        new(options, JsonColdStoreNameEncoder.EncodePathSegment(entityName));

    /// <summary>For the files of an old-layout folder, which are listed in the folder itself.</summary>
    internal static JsonColdStoreRecordNames ForOldLayout(JsonColdStoreOptions options, string folder) =>
        new(options, folder, JsonColdStoreOldLayout.Segments(folder));

    /// <summary>For the files of a records directory.</summary>
    internal static JsonColdStoreRecordNames ForDirectory(JsonColdStoreOptions options, string recordsDirectory) =>
        new(options, Path.GetFileName(Path.GetDirectoryName(recordsDirectory))!);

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

        yield return JsonColdStoreNameEncoder.EncodeRecordName(recordId);
    }

    /// <summary>Every name a file of this record can have, also one a lookup no longer tries: what a write removes.</summary>
    internal IEnumerable<string> AllNames(string recordId)
    {
        if (_sealed is not null)
            yield return _sealed.Name(Folder, recordId);

        yield return JsonColdStoreNameEncoder.EncodeRecordName(recordId);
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

    /// <summary>
    /// The record files of this folder in name order. When one record exists under a sealed name and under the
    /// name of its key, only the sealed one is listed.
    /// </summary>
    internal IEnumerable<string> ListFiles(string recordsDirectory)
    {
        var files = Directory.EnumerateFiles(recordsDirectory, "*.jcs").Order(StringComparer.Ordinal);
        if (_sealed is null)
            return files;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return files
            .OrderBy(IsUnsealed)
            .Where(path => seen.Add(TryId(Path.GetFileNameWithoutExtension(path)) ?? path))
            .ToArray()
            .Order(StringComparer.Ordinal);

        static bool IsUnsealed(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return !JsonColdStoreSealedNames.IsSealed(name) && !JsonColdStoreSealedNames.IsLong(name);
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

    // What the list of the folder names. A document that can't be read lists nothing; it is reported where it is checked.
    private IEnumerable<string> ListedIds()
    {
        var segments = _list;
        try
        {
            var path = JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, segments);
            if (JsonColdStoreHeads.ReadIfExists(_options.DatabaseDirectory, path) is not { } bytes)
                return [];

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
