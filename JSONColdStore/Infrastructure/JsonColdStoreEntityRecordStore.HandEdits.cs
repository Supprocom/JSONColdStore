using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

// Record files of a plain store that were changed by hand. stamps.json has the size and time of every file as
// the library left it; a file that differs, and whose content differs from hashes.json, is a hand edit. Reading
// writes nothing: a query by index evaluates such records by their current value. The next save brings indexes,
// hashes and stamps in line, in its own journal entry.
internal sealed partial class JsonColdStoreEntityRecordStore
{
    private static readonly EventId HandEditNotTaken = new(63051, "JsonColdStore.HandEditNotIndexed");

    private static readonly ImmutableSortedDictionary<string, JsonColdStoreFileStamp> NoStamps =
        ImmutableSortedDictionary.Create<string, JsonColdStoreFileStamp>(StringComparer.Ordinal);

    // Changed records that no index of this save holds: they can't be read, or their file has a name the library
    // would not give them. A unique check looks at them.
    private readonly Dictionary<string, List<UnindexedRecord>> _unindexed = new(StringComparer.Ordinal);

    private readonly List<(object Instance, string Hash)> _written = [];

    // One look per entity for the queries of this object: a query that looks up many values looks once.
    private readonly Dictionary<string, QueryLook> _queryLooks = new(StringComparer.Ordinal);

    /// <summary>What this store instance wrote, to be remembered once it is committed.</summary>
    internal IReadOnlyList<(object Instance, string Hash)> Written => _written;

    /// <summary>
    /// Only plain stores: without encryption, integrity key and envelope. In the others a file changed by hand
    /// stays an error.
    /// </summary>
    internal static bool TracksHandEditsOf(JsonColdStoreDatabaseSession session) =>
        !session.Metadata.Policy.EncryptionEnabled
        && session.Options.Encryption is null
        && session.Options.Integrity.Key is null
        && !JsonColdStoreRecordFiles.UsesEnvelope(session.Options);

    internal bool TracksHandEdits => TracksHandEditsOf(_session);

    private enum Look
    {
        Query,
        Save,
        Everything,
    }

    private sealed record UnindexedRecord(string RecordId, object? Entity, Exception? Problem);

    private sealed record ChangedRecord(string RecordId, string Path, long Size, long Ticks);

    private sealed class HandEdits
    {
        internal List<ChangedRecord> Changed { get; } = [];

        internal List<string> Deleted { get; } = [];

        internal List<(string RecordId, long Size, long Ticks)> Restamp { get; } = [];

        internal List<string> UnnamedFiles { get; } = [];
    }

    // What a look found, the changed records read since, and the batch version it holds for.
    private sealed record QueryLook(long BatchVersion, HandEdits Edits)
    {
        internal Dictionary<string, string> Changed { get; } = Edits.Changed
            .ToDictionary(record => record.RecordId, record => record.Path, StringComparer.Ordinal);

        internal Dictionary<string, JsonColdStoreRecord> Read { get; } = new(StringComparer.Ordinal);
    }

    // Which records to look at, then what each of them is.
    private async Task<HandEdits> FindHandEditsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        Look look,
        CancellationToken cancellationToken)
    {
        var entityName = descriptor.EntityName;
        JsonColdStoreRecordWatch.LooksForTests.Value?.Add(entityName);
        var edits = new HandEdits();
        var watch = JsonColdStoreRecordWatch.For(_session.Options.DatabaseDirectory);
        var folder = watch.Entity(JsonColdStoreNameEncoder.EncodePathSegment(entityName));
        var directory = _session.Records.GetRecordsDirectory(entityName);
        var candidates = new Dictionary<string, JsonColdStoreRecordWatch.Suspect>(StringComparer.Ordinal);
        (bool Exists, ImmutableSortedDictionary<string, JsonColdStoreFileStamp> Stamps)? stampDocument = null;
        Dictionary<string, string>? hashDocument = null;

        var watching = look != Look.Everything && watch.IsWatching && folder.IsCurrent;
        // A records folder swapped for another raises a notification, but it may still be on its way.
        if (watching && JsonColdStoreFolderIdentity.Of(directory) != folder.Records.Value)
        {
            watch.Stop();
            watching = false;
        }

        if (watching)
        {
            foreach (var (recordId, suspect) in folder.Suspects)
                candidates[recordId] = suspect;

            if (look == Look.Save)
            {
                foreach (var (recordId, accepted) in folder.Accepted)
                    candidates.TryAdd(recordId, new JsonColdStoreRecordWatch.Suspect(0, accepted.FileName));
            }

            edits.UnnamedFiles.AddRange(folder.Unnamed.Keys
                .Select(name => Path.Combine(directory, name))
                .Where(JsonColdStoreFileSystem.FileExists));
        }
        else
        {
            var generation = folder.Generation;
            var recordsFolder = JsonColdStoreFolderIdentity.Of(directory);
            var files = _session.Records.ListStoredRecordFiles(entityName);
            // The watcher starts before the files are looked at, so that nothing is missed in between.
            var watched = look != Look.Everything
                && files.Length > JsonColdStoreRecordWatch.Limit
                && watch.TryStart();
            if (watched)
            {
                // Starting it may have stopped an old one, which counts a new generation.
                generation = folder.Generation;
                files = _session.Records.ListStoredRecordFiles(entityName);
            }

            var unnamed = new List<string>();
            var found = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var file in JsonColdStoreRecordFiles.Enumerate(
                files,
                JsonColdStoreRecordNames.ForDirectory(_session.Options, directory)))
            {
                try
                {
                    var recordId = JsonColdStoreNameEncoder.DecodeRecordName(Path.GetFileNameWithoutExtension(file));
                    found[recordId] = Path.GetFileName(file);
                }
                catch (InvalidDataException)
                {
                    unnamed.Add(file);
                }
            }

            // And the records the library knows: one of them without a file was deleted.
            stampDocument = await _stampStore.ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
            if (!stampDocument.Value.Exists)
                hashDocument = await _hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false);

            foreach (var recordId in stampDocument.Value.Exists ? stampDocument.Value.Stamps.Keys : hashDocument!.Keys)
                found.TryAdd(recordId, null);

            foreach (var (recordId, fileName) in found)
            {
                candidates[recordId] = watched
                    ? folder.Add(recordId, fileName)
                    : new JsonColdStoreRecordWatch.Suspect(0, fileName);
            }

            edits.UnnamedFiles.AddRange(unnamed);
            if (watched)
            {
                foreach (var file in unnamed)
                    folder.Unnamed[Path.GetFileName(file)] = 0;

                folder.Records = new StrongBox<JsonColdStoreFolderIdentity?>(recordsFolder);
                folder.MarkLooked(generation);
            }
        }

        if (candidates.Count == 0)
            return edits;

        stampDocument ??= await _stampStore.ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
        var (stampsExist, stamps) = stampDocument.Value;
        // A verdict against staged stamps is not one about the disk: nothing is forgotten on it.
        var mayForget = look != Look.Everything && !_stampStore.IsStaged(entityName);
        var reverseIndexes = new Dictionary<JsonColdStoreIndexDescriptor, ILookup<string, string>>();

        foreach (var (recordId, suspect) in candidates.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // What this batch writes or deletes is the library's own.
            if (_session.Records.IsStaged(entityName, recordId, _batch))
                continue;

            var path = _session.Records.FindRecordFile(entityName, recordId);
            if (path is null && suspect.FileName is not null)
            {
                var named = Path.Combine(directory, suspect.FileName);
                if (JsonColdStoreFileSystem.FileExists(named))
                    path = named;
            }

            var info = path is null ? null : new FileInfo(path);
            if (info is null || !info.Exists)
            {
                if (stamps.ContainsKey(recordId)
                    || (!stampsExist && (hashDocument ??= await _hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false)).ContainsKey(recordId)))
                {
                    edits.Deleted.Add(recordId);
                }
                else
                {
                    Forget(recordId, suspect);
                }

                continue;
            }

            var size = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;
            var stamped = stamps.TryGetValue(recordId, out var stamp);
            if (stamped && stamp.Matches(size, ticks))
            {
                Forget(recordId, suspect);
                continue;
            }

            if (folder.Accepted.TryGetValue(recordId, out var accepted) && accepted.Size == size && accepted.Ticks == ticks)
            {
                edits.Restamp.Add((recordId, size, ticks));
                if (mayForget)
                    RemoveSuspect(recordId, suspect);

                continue;
            }

            hashDocument ??= await _hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false);
            var unchanged = false;
            if (hashDocument.TryGetValue(recordId, out var storedHash))
            {
                try
                {
                    var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_session.Options, path!, cancellationToken)
                        .ConfigureAwait(false);
                    unchanged = JsonColdStoreHashStore.ComputeHash(bytes) == storedHash
                        // Without a stamp (a store of an older version) the index entries are compared too.
                        && (stamped || await IndexesHoldAsync(descriptor, recordId, bytes, path!, reverseIndexes, cancellationToken)
                            .ConfigureAwait(false));
                }
                catch (IOException)
                {
                    // Held or just gone: it counts as changed and is read again by whoever needs it.
                }
            }

            if (unchanged)
            {
                edits.Restamp.Add((recordId, size, ticks));
                folder.Accepted[recordId] = (size, ticks, Path.GetFileName(path!));
                if (mayForget)
                    RemoveSuspect(recordId, suspect);
            }
            else
            {
                edits.Changed.Add(new ChangedRecord(recordId, path!, size, ticks));
            }
        }

        return edits;

        void RemoveSuspect(string recordId, JsonColdStoreRecordWatch.Suspect suspect) =>
            folder.Suspects.TryRemove(new KeyValuePair<string, JsonColdStoreRecordWatch.Suspect>(recordId, suspect));

        void Forget(string recordId, JsonColdStoreRecordWatch.Suspect suspect)
        {
            if (!mayForget)
                return;

            folder.Accepted.TryRemove(recordId, out _);
            RemoveSuspect(recordId, suspect);
        }
    }

    // Whether every index has the record under its current value and nowhere else.
    private async Task<bool> IndexesHoldAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        byte[] bytes,
        string path,
        Dictionary<JsonColdStoreIndexDescriptor, ILookup<string, string>> reverseIndexes,
        CancellationToken cancellationToken)
    {
        if (descriptor.Indexes.Count == 0)
            return true;

        object? entity;
        try
        {
            entity = DeserializeEntity(
                new JsonColdStoreRecord(recordId, JsonColdStorePlainRecord.Read(bytes, path), path),
                descriptor);
        }
        catch (Exception exception) when (JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
        {
            return false;
        }

        if (entity is null)
            return false;

        foreach (var index in descriptor.Indexes)
        {
            if (!reverseIndexes.TryGetValue(index, out var keys))
            {
                if (!_indexStore.DocumentExists(descriptor.EntityName, index.StorageName))
                    continue;

                var buckets = await _indexStore.ReadBucketsAsync(descriptor.EntityName, index.StorageName, cancellationToken)
                    .ConfigureAwait(false);
                keys = reverseIndexes[index] = buckets
                    .SelectMany(bucket => bucket.Value.Select(id => (Id: id, bucket.Key)))
                    .ToLookup(entry => entry.Id, entry => entry.Key, StringComparer.Ordinal);
            }

            var held = keys[recordId].ToArray();
            if (held.Length != 1 || !string.Equals(held[0], index.CreateIndexKeyFromEntity(entity), StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    // For a query by index: the ids of the index plus the changed records, which are read by their files. The
    // filters then judge the current values.
    private async Task<(IReadOnlyList<string> RecordIds, QueryLook? Look)> WithHandEditsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<string> indexRecordIds,
        CancellationToken cancellationToken)
    {
        if (!TracksHandEdits)
            return (indexRecordIds, null);

        if (!_queryLooks.TryGetValue(descriptor.EntityName, out var look) || look.BatchVersion != _batch.Version)
        {
            var edits = await FindHandEditsAsync(descriptor, Look.Query, cancellationToken).ConfigureAwait(false);
            _queryLooks[descriptor.EntityName] = look = new QueryLook(_batch.Version, edits);
        }

        if (look.Edits.UnnamedFiles.Count > 0)
        {
            // As a scan says it: a record is never left out without a word.
            throw new InvalidDataException(
                $"Record file '{look.Edits.UnnamedFiles[0]}': the file name is not a valid record name.");
        }

        return look.Changed.Count == 0
            ? (indexRecordIds, look)
            : (indexRecordIds.Union(look.Changed.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), look);
    }

    private async Task<JsonColdStoreRecord?> ReadIndexedRecordAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        QueryLook? look,
        CancellationToken cancellationToken)
    {
        if (look is not null && look.Changed.TryGetValue(recordId, out var path))
        {
            if (look.Read.TryGetValue(recordId, out var read))
                return read;

            try
            {
                return look.Read[recordId] =
                    await _session.Records.ReadFileAsync(recordId, path, cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        return _session.Records.RecordExists(descriptor.EntityName, recordId)
            ? await _session.Records.ReadNamedRecordAsync(descriptor.EntityName, recordId, cancellationToken)
                .ConfigureAwait(false)
            : null;
    }

    private async Task<bool> HasSavedDocumentsAsync(string entityName, CancellationToken cancellationToken) =>
        (await _stampStore.ReadAsync(entityName, cancellationToken).ConfigureAwait(false)).Exists
        || (await _hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false)).Count > 0;

    /// <summary>
    /// Run by a save before its own work, under the writer lock: stages indexes, hashes and stamps of every record
    /// that was added, changed or deleted by hand. Only of the types the save works with: those given, the other
    /// types of their hierarchies, and, where told so, the owned types that are read or removed with them. A query
    /// is right for the other types without it, and their own next save takes their edits in.
    /// </summary>
    internal async Task AbsorbHandEditsAsync(
        IEnumerable<(JsonColdStoreEntityDescriptor Type, bool WithOwned)> types,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        CancellationToken cancellationToken)
    {
        if (!TracksHandEdits)
            return;

        var names = new HashSet<string>(StringComparer.Ordinal);
        var withOwned = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(JsonColdStoreEntityDescriptor Type, bool WithOwned)>(types);
        while (pending.TryPop(out var item))
        {
            foreach (var type in _modelDescriptor.TypesOfHierarchy(item.Type))
            {
                names.Add(type.EntityName);
                if (!item.WithOwned || !withOwned.Add(type.EntityName))
                    continue;

                foreach (var navigation in type.OwnedNavigations)
                    pending.Push((_modelDescriptor.FindEntity(navigation.TargetEntityName), true));
            }
        }

        await EnsureModelCatalogAsync(createIfMissing: true, cancellationToken).ConfigureAwait(false);
        foreach (var descriptor in _modelDescriptor.Entities.Where(entity => names.Contains(entity.EntityName)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await AbsorbHandEditsAsync(descriptor, logger, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException)
                && !_modelDescriptor.TypesOfHierarchy(descriptor).Any(type => type.Indexes.Any(index => index.IsUnique)))
            {
                // A unique value can't be judged without these records, so such a type stops the save. Elsewhere a
                // folder of one type that can't be looked at doesn't stop the save of another.
                WarnNotTaken(logger, $"The records of '{descriptor.EntityName}' can't be looked at for changes made by hand: {exception.Message}");
            }
        }
    }

    private async Task AbsorbHandEditsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        CancellationToken cancellationToken)
    {
        var entityName = descriptor.EntityName;
        var edits = await FindHandEditsAsync(descriptor, Look.Save, cancellationToken).ConfigureAwait(false);
        foreach (var file in edits.UnnamedFiles)
            WarnNotTaken(logger, $"Record file '{file}': the file name is not a valid record name.");

        if (edits.Changed.Count == 0 && edits.Deleted.Count == 0 && edits.Restamp.Count == 0)
            return;

        var unindexed = new List<UnindexedRecord>();
        var read = new List<(ChangedRecord File, string Hash, object? Entity)>();
        foreach (var changed in edits.Changed)
        {
            try
            {
                var record = await _session.Records.ReadFileAsync(changed.RecordId, changed.Path, cancellationToken)
                    .ConfigureAwait(false);
                var entity = descriptor.Indexes.Count > 0 ? DeserializeEntity(record, descriptor) : null;
                if (JsonColdStoreRecordStore.IsNameOf(changed.Path, changed.RecordId))
                    read.Add((changed, record.FileHash!, entity));
                else
                    unindexed.Add(new UnindexedRecord(changed.RecordId, entity, null));
            }
            catch (Exception exception) when (exception is IOException || JsonColdStoreRecordStore.IsProblemOfTheRecord(exception))
            {
                unindexed.Add(new UnindexedRecord(changed.RecordId, null, exception));
                WarnNotTaken(logger, exception.Message);
            }
        }

        var indexMissing = descriptor.Indexes.Any(index => !_indexStore.DocumentExists(entityName, index.StorageName));
        if (indexMissing && await HasSavedDocumentsAsync(entityName, cancellationToken).ConfigureAwait(false))
        {
            // A missing index file is built whole by the next save of this type, never started with a few records.
            unindexed.AddRange(read.Select(item => new UnindexedRecord(item.File.RecordId, item.Entity, null)));
            _unindexed[entityName] = unindexed;
            return;
        }

        _unindexed[entityName] = unindexed;
        var gone = read.Select(item => item.File.RecordId)
            .Concat(edits.Deleted)
            .ToHashSet(StringComparer.Ordinal);
        if (gone.Count > 0)
        {
            foreach (var index in descriptor.Indexes)
            {
                var buckets = (await _indexStore.ReadBucketsAsync(entityName, index.StorageName, cancellationToken)
                        .ConfigureAwait(false))
                    .ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value.Where(id => !gone.Contains(id)).ToList(),
                        StringComparer.Ordinal);
                foreach (var (file, _, entity) in read)
                {
                    var key = index.CreateIndexKeyFromEntity(entity!);
                    if (!buckets.TryGetValue(key, out var ids))
                        buckets[key] = ids = [];
                    ids.Add(file.RecordId);
                }

                await _indexStore.ReplaceAsync(
                    entityName,
                    index.StorageName,
                    buckets.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal),
                    cancellationToken).ConfigureAwait(false);
            }

            var hashes = await _hashStore.ReadAllAsync(entityName, cancellationToken).ConfigureAwait(false);
            foreach (var recordId in edits.Deleted)
                hashes.Remove(recordId);
            foreach (var (file, hash, _) in read)
                hashes[file.RecordId] = hash;

            await _hashStore.WriteAllAsync(entityName, hashes, cancellationToken).ConfigureAwait(false);
        }

        var (_, stored) = await _stampStore.ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
        var stamps = stored.ToBuilder();
        foreach (var recordId in edits.Deleted)
            stamps.Remove(recordId);
        foreach (var (file, _, _) in read)
            stamps[file.RecordId] = new JsonColdStoreFileStamp(file.Size, file.Ticks, ByHand: true);
        foreach (var (recordId, size, ticks) in edits.Restamp)
        {
            var byHand = stored.GetValueOrDefault(recordId).ByHand;
            stamps[recordId] = new JsonColdStoreFileStamp(size, ticks, byHand);
        }

        _stampStore.Stage(entityName, stamps.ToImmutable());
    }

    private void WarnNotTaken(IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger, string detail) =>
        JsonColdStoreWarnings.Warn(
            logger,
            HandEditNotTaken,
            "{Detail}",
            _session.Options.DatabaseDirectory,
            "A record file changed by hand was not taken into the indexes. " + detail);

    private void ThrowIfHandEditHoldsValue(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        string recordId,
        IReadOnlySet<string>? ignoredRecordIds)
    {
        if (!_unindexed.TryGetValue(descriptor.EntityName, out var records))
            return;

        foreach (var record in records)
        {
            if (IsSameRecord(record.RecordId, recordId) || IsIgnoredRecord(record.RecordId, ignoredRecordIds))
                continue;

            if (record.Problem is not null)
            {
                throw new InvalidOperationException(
                    $"The JSONColdStore unique index '{index.StorageName}' for entity '{descriptor.EntityName}' can't be "
                    + "checked, because a record changed by hand can't be read. " + record.Problem.Message,
                    record.Problem);
            }

            if (record.Entity is not null
                && string.Equals(index.CreateIndexKeyFromEntity(record.Entity), indexKey, StringComparison.Ordinal))
            {
                ThrowUniqueIndexConflict(descriptor, index);
            }
        }
    }

    /// <summary>
    /// Whether the file of the record of this key was changed by hand since it had the content
    /// <paramref name="readHash"/>. A change this batch itself makes is not one.
    /// </summary>
    internal async Task<bool> IsChangedByHandSinceAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<object?> keyValues,
        string readHash,
        bool deleting,
        CancellationToken cancellationToken)
    {
        await EnsureModelCatalogAsync(createIfMissing: false, cancellationToken).ConfigureAwait(false);
        var entityName = descriptor.EntityName;
        var (recordId, _) = await FindRecordIdAsync(descriptor, keyValues, cancellationToken).ConfigureAwait(false);
        var (_, stamps) = await _stampStore.ReadAsync(entityName, cancellationToken).ConfigureAwait(false);
        if (recordId is null)
        {
            // Deleted by hand: the library removes the stamp with the file. Deleting it again erases nothing.
            if (deleting)
                return false;

            if (descriptor.Key.NeverEncodedName)
                return IsGone(descriptor.Key.CreateRecordIdFromValues(keyValues));

            var names = JsonColdStoreKeyNames.For(descriptor.Key, keyValues);
            return (names.OldId is not null && IsGone(names.OldId)) || IsGone(names.ExactId);
        }

        if (_session.Records.IsStaged(entityName, recordId, _batch))
            return false;

        var path = _session.Records.FindRecordFile(entityName, recordId);
        if (path is null)
            return false;

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_session.Options, path, cancellationToken)
            .ConfigureAwait(false);
        var hash = JsonColdStoreHashStore.ComputeHash(bytes);
        if (hash == readHash)
            return false;

        var stored = await _hashStore.ReadHashAsync(entityName, recordId, cancellationToken).ConfigureAwait(false);
        return stored != hash || stamps.GetValueOrDefault(recordId).ByHand;

        bool IsGone(string id) =>
            stamps.ContainsKey(id) && !_session.Records.IsStaged(entityName, id, _batch);
    }

    // For the one-time rebuild of an old store: it has just dealt with every record file, the unreadable ones too.
    private void StampAll(JsonColdStoreEntityDescriptor descriptor, JsonColdStoreStampStore target)
    {
        var stamps = NoStamps.ToBuilder();
        foreach (var file in JsonColdStoreRecordFiles.Enumerate(
            _session.Records.ListStoredRecordFiles(descriptor.EntityName),
            JsonColdStoreRecordNames.ForEntity(_session.Options, descriptor.EntityName)))
        {
            try
            {
                var recordId = JsonColdStoreNameEncoder.DecodeRecordName(Path.GetFileNameWithoutExtension(file));
                var info = new FileInfo(file);
                stamps[recordId] = new JsonColdStoreFileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            }
            catch (InvalidDataException)
            {
                // Not a record name: nothing to stamp.
            }
        }

        if (stamps.Count > 0)
            target.Stage(descriptor.EntityName, stamps.ToImmutable());
    }

    // Verify: a changed record is not damage, but two records with one unique value are, when a hand made them.
    private async Task VerifyUniqueHandEditsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyList<JsonColdStoreVerifiedEntityRecord> records,
        IReadOnlyDictionary<string, string> paths,
        HashSet<string> changed,
        CancellationToken cancellationToken)
    {
        var (_, stamps) = await _stampStore.ReadAsync(descriptor.EntityName, cancellationToken).ConfigureAwait(false);
        foreach (var index in descriptor.Indexes.Where(index => index.IsUnique))
        {
            foreach (var same in records.GroupBy(record => index.CreateIndexKeyFromEntity(record.Entity), StringComparer.Ordinal))
            {
                if (same.Count() < 2
                    || !same.Any(record => changed.Contains(record.RecordId) || stamps.GetValueOrDefault(record.RecordId).ByHand))
                {
                    continue;
                }

                throw new InvalidDataException(
                    $"The JSONColdStore unique index '{index.StorageName}' of '{descriptor.EntityName}' has one value in "
                    + "two or more record files: "
                    + string.Join(", ", same.Select(record => $"'{paths.GetValueOrDefault(record.RecordId, FileName(descriptor.EntityName, record.RecordId))}'"))
                    + ". Change the value in all but one of them.");
            }
        }
    }
}
