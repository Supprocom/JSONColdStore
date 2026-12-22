using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace JSONColdStore.Storage;

/// <summary>
/// What this process knows about record files that may have been changed by hand, per store folder. It only says
/// where to look: whether a record was changed is decided from the file and the stamps every time.
/// </summary>
internal sealed class JsonColdStoreRecordWatch
{
    /// <summary>
    /// Up to this many record files, every use of an entity looks at all of them and no watcher is relied on.
    /// Looking at names, sizes and times took 51 ms for 1,000 files on a loaded 4-core machine (259 ms for
    /// 10,000, 3.8 s for 100,000): about 10 ms at this size, at once and without a notification that can be lost.
    /// </summary>
    internal const int LookEveryTimeUpTo = 200;

    /// <summary>For tests: another limit, so that a few records are watched.</summary>
    internal static readonly AsyncLocal<int?> LimitForTests = new();

    /// <summary>For tests: the entity name of every look at a folder's records.</summary>
    internal static readonly AsyncLocal<List<string>?> LooksForTests = new();

    private static readonly ConcurrentDictionary<string, JsonColdStoreRecordWatch> Stores = new(StringComparer.Ordinal);

    private readonly string _entitiesDirectory;
    private readonly ConcurrentDictionary<string, Folder> _folders = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private JsonColdStoreFolderIdentity? _watched;

    private JsonColdStoreRecordWatch(string databaseDirectory) =>
        _entitiesDirectory = Path.Combine(databaseDirectory, "entities");

    internal static int Limit => LimitForTests.Value ?? LookEveryTimeUpTo;

    internal static JsonColdStoreRecordWatch For(string databaseDirectory) =>
        Stores.GetOrAdd(Path.GetFullPath(databaseDirectory), directory => new JsonColdStoreRecordWatch(directory));

    /// <summary>Drops what is known of a store that is being deleted.</summary>
    internal static void Forget(string databaseDirectory)
    {
        if (Stores.TryRemove(Path.GetFullPath(databaseDirectory), out var watch))
            watch.Stop();
    }

    internal Folder Entity(string folderName) => _folders.GetOrAdd(folderName, _ => new Folder());

    internal bool IsWatching
    {
        get
        {
            lock (_gate)
            {
                StopIfReplacedLocked();
                return _watcher is not null;
            }
        }
    }

    /// <summary>False where the system gives no watcher (for example its limit is reached): then look every time.</summary>
    internal bool TryStart()
    {
        lock (_gate)
        {
            StopIfReplacedLocked();
            if (_watcher is not null)
                return true;

            // Asked before the watcher starts: a folder swapped in between is then seen as another one.
            var folder = JsonColdStoreFolderIdentity.Of(_entitiesDirectory);
            if (folder is null)
                return false;

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(_entitiesDirectory)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                watcher.Changed += (_, change) => Notice(change.FullPath, directoriesCount: false);
                watcher.Created += (_, change) => Notice(change.FullPath, directoriesCount: true);
                watcher.Deleted += (_, change) => Notice(change.FullPath, directoriesCount: true);
                watcher.Renamed += (_, change) =>
                {
                    Notice(change.OldFullPath, directoriesCount: true);
                    Notice(change.FullPath, directoriesCount: true);
                };
                // A lost notification or a broken watcher: everything is looked at again, with a new watcher.
                watcher.Error += (_, _) => Stop();
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
                _watched = folder;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
                return false;
            }
        }
    }

    internal void Stop()
    {
        lock (_gate)
            StopLocked();
    }

    // The store folder was renamed away, say, and a backup put under its name: the watcher follows the old one.
    private void StopIfReplacedLocked()
    {
        if (_watcher is not null && JsonColdStoreFolderIdentity.Of(_entitiesDirectory) != _watched)
            StopLocked();
    }

    private void StopLocked()
    {
        _watcher?.Dispose();
        _watcher = null;
        foreach (var folder in _folders.Values)
            folder.Invalidate();
    }

    private void Notice(string fullPath, bool directoriesCount)
    {
        var parts = Path.GetRelativePath(_entitiesDirectory, fullPath).Split(Path.DirectorySeparatorChar);
        if (parts.Length == 3 && parts[1] == "records")
        {
            if (JsonColdStoreRecordFiles.IsRecordFileName(parts[2]))
                Entity(parts[0]).Notice(parts[2]);
        }
        else if (directoriesCount && (parts.Length == 1 || (parts.Length == 2 && parts[1] == "records")))
        {
            // A whole folder came, went or was renamed: its files raise no events of their own.
            Entity(parts[0]).Invalidate();
        }
    }

    internal sealed class Folder
    {
        private long _sequence;
        private long _generation = 1;
        private long _lookedAt;

        internal ConcurrentDictionary<string, Suspect> Suspects { get; } = new(StringComparer.Ordinal);

        /// <summary>Files with another size or time than their stamp whose content is what the library wrote.</summary>
        internal ConcurrentDictionary<string, (long Size, long Ticks, string FileName)> Accepted { get; } =
            new(StringComparer.Ordinal);

        /// <summary>Files in the records folder whose name is no record name.</summary>
        internal ConcurrentDictionary<string, byte> Unnamed { get; } = new(StringComparer.Ordinal);

        internal long Generation => Interlocked.Read(ref _generation);

        /// <summary>Whether everything was looked at and every change since then is among the suspects.</summary>
        internal bool IsCurrent => Interlocked.Read(ref _lookedAt) == Generation;

        internal void Invalidate() => Interlocked.Increment(ref _generation);

        /// <param name="generation">The generation at the start of the look: one lost since then keeps it not current.</param>
        internal void MarkLooked(long generation) => Interlocked.Exchange(ref _lookedAt, generation);

        /// <summary>The records folder as it was when everything in it was looked at.</summary>
        internal StrongBox<JsonColdStoreFolderIdentity?> Records { get; set; } = new();

        internal Suspect Add(string recordId, string? fileName) =>
            Suspects[recordId] = new Suspect(Interlocked.Increment(ref _sequence), fileName);

        internal void Notice(string fileName)
        {
            try
            {
                Add(JsonColdStoreNameEncoder.DecodeRecordName(Path.GetFileNameWithoutExtension(fileName)), fileName);
            }
            catch (InvalidDataException)
            {
                Unnamed[fileName] = 0;
            }
        }
    }

    internal sealed record Suspect(long Sequence, string? FileName);
}
