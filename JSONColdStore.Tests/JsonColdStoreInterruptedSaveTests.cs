using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using static JSONColdStore.Tests.JsonColdStoreInterruptedSaveTests;

namespace JSONColdStore.Tests;

/// <summary>
/// A save that stopped between two of its steps is finished by the next writer: the record, its indexes and the
/// old-layout file of its key end up as after a whole save. A store with a key is put together the way 0.1.3.1
/// wrote it (no file format, no journal, a pending file of one save), so that the first opening also converts it.
/// </summary>
public sealed class JsonColdStoreInterruptedSaveTests
{
    public enum Change { Add, Update, Delete, DeleteWithOldFile }

    public enum Stop { RecordNotInPlace, RecordInPlace, IndexWritten }

    public enum Mode { Plain, Encrypted, IntegrityKey }

    public static TheoryData<Change, Stop, Mode> Cases()
    {
        var cases = new TheoryData<Change, Stop, Mode>();
        foreach (var change in Enum.GetValues<Change>())
            foreach (var stop in Enum.GetValues<Stop>())
                foreach (var mode in Enum.GetValues<Mode>())
                    cases.Add(change, stop, mode);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheNextWriterFinishesTheSave(Change change, Stop stop, Mode mode) =>
        await Finish(change, stop, mode, mode);

    // ----- the check ---------------------------------------------------------------------------

    internal static async Task Finish(Change change, Stop stop, Mode saved, Mode reopened)
    {
        var directory = NewDirectory();
        var pending = await Prepare(directory, change, stop, saved);

        await SaveNote(directory, reopened);

        await AssertFinished(directory, change, stop, reopened);
        if (pending.OldFile is not null)
            Assert.False(File.Exists(Path.Combine(directory, pending.OldFile)));
    }

    // A query of a context: it reads beside writers, so it is the reader that meets the pending file.
    internal static async Task ReadPeople(string directory, Mode mode)
    {
        await using var reader = new InterruptedContext(directory, mode);
        _ = await reader.People.AsNoTracking().ToListAsync();
    }

    internal static async Task AssertFinished(string directory, Change change, Stop stop, Mode mode)
    {
        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Empty(FilesUnder(directory, "_transactions", "failed"));
        if (mode != Mode.Plain)
        {
            // Converted: heads are kept and the records are bound to their places (envelope version 2).
            Assert.True(File.Exists(Path.Combine(directory, "_heads.json")));
            Assert.All(
                FilesUnder(directory, "entities").Where(path => path.EndsWith(".jcs", StringComparison.Ordinal)),
                path => Assert.Equal(2, File.ReadAllBytes(path)[4]));
        }

        await using var context = new InterruptedContext(directory, mode);
        await context.Database.VerifyJsonColdStoreAsync();
        var people = await context.People.ToListAsync();

        // An update whose record never took its place did not happen; every other save is finished.
        var expected = change switch
        {
            Change.Add => new[] { "kept:same", "target:old", "added:new" },
            Change.Update when stop == Stop.RecordNotInPlace => ["kept:same", "target:old"],
            Change.Update => ["kept:same", "target:new"],
            _ => ["kept:same"],
        };
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            people.Select(person => person.Id + ":" + person.Name).Order(StringComparer.Ordinal));

        foreach (var name in new[] { "same", "old", "new", "legacy" })
        {
            var indexed = await context.Database.ReadJsonColdStoreIndexAsync<Person>(nameof(Person.Name), name);
            Assert.Equal(
                people.Where(person => person.Name == name).Select(person => person.Id).Order(StringComparer.Ordinal),
                indexed.Select(person => person.Id).Order(StringComparer.Ordinal));
        }
    }

    // ----- the state a stopped save leaves -----------------------------------------------------

    internal sealed record Pending(Guid ManifestId, string Record, string? OldFile);

    // The whole save is made once for each change; every case puts its state together in a copy of that store.
    private sealed record Built(string Directory, Dictionary<string, byte[]> Before, Dictionary<string, byte[]> After, string? OldFile);

    private static readonly ConcurrentDictionary<Change, Lazy<Task<Built>>> Saves = new();

    private static async Task<Built> MakeSave(Change change)
    {
        var directory = NewDirectory();
        // The saves are made without a key: such a store has the files and names 0.1.3.1 used. With a key they are
        // wrapped afterwards, see AsWrittenBy0131.
        await using (var context = new InterruptedContext(directory, Mode.Plain))
        {
            context.People.Add(new Person { Id = "kept", Name = "same" });
            context.People.Add(new Person { Id = "target", Name = "old" });
            await context.SaveChangesAsync();
        }

        string? oldFile = null;
        if (change == Change.DeleteWithOldFile)
        {
            oldFile = Path.Combine(nameof(Person), "target.json");
            Directory.CreateDirectory(Path.Combine(directory, nameof(Person)));
            await File.WriteAllTextAsync(Path.Combine(directory, oldFile), """{"Id":"target","Name":"legacy"}""");
        }

        var before = Snapshot(directory);
        await using (var context = new InterruptedContext(directory, Mode.Plain))
        {
            if (change == Change.Add)
            {
                context.People.Add(new Person { Id = "added", Name = "new" });
            }
            else
            {
                var target = new Person { Id = "target", Name = "old" };
                context.People.Attach(target);
                if (change == Change.Update)
                    target.Name = "new";
                else
                    context.People.Remove(target);
            }

            await context.SaveChangesAsync();
        }

        return new Built(directory, before, Snapshot(directory), oldFile);
    }

    internal static async Task<Pending> Prepare(string directory, Change change, Stop stop, Mode mode)
    {
        var built = await Saves.GetOrAdd(change, kind => new Lazy<Task<Built>>(() => MakeSave(kind))).Value;
        var (_, before, after, oldFile) = built;
        JsonColdStoreStoreCopies.Copy(built.Directory, directory);
        var record = Assert.Single(before.Keys.Union(after.Keys), path =>
            path.EndsWith(".jcs", StringComparison.Ordinal)
            && !(before.TryGetValue(path, out var left)
                && after.TryGetValue(path, out var right)
                && left.AsSpan().SequenceEqual(right)));
        var segments = record.Split(Path.DirectorySeparatorChar);
        var delete = change is Change.Delete or Change.DeleteWithOldFile;
        var manifest = delete
            ? JsonColdStoreWriteManifest.CreateDelete(segments)
            : JsonColdStoreWriteManifest.CreateStagedWrite(segments, after[record].Length);

        var state = stop == Stop.IndexWritten
            ? new Dictionary<string, byte[]>(after)
            : new Dictionary<string, byte[]>(before);
        if (stop == Stop.IndexWritten && oldFile is not null)
            state[oldFile] = before[oldFile];
        if (stop == Stop.RecordInPlace)
        {
            if (delete)
                state.Remove(record);
            else
                state[record] = after[record];
        }

        if (stop == Stop.RecordNotInPlace && !delete)
            state[Path.Combine(manifest.StagedPathSegments!)] = after[record];

        Restore(directory, state);
        await WritePending(directory, manifest);
        AsWrittenBy0131(directory, mode);
        return new Pending(manifest.ManifestId, record, oldFile);
    }

    internal static async Task WritePending(string directory, JsonColdStoreWriteManifest manifest)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(
            manifest,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var path = Path.Combine([directory, .. JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId)]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, json);
    }

    // What 0.1.3.1 wrote with a key, made from the files of the same store without one. Envelopes of version 1
    // and no file format in _store.json. With an encryption key every file is encrypted (the store file says so);
    // with only an integrity key the records carry a keyed checksum and the other files stay plain.
    internal static void AsWrittenBy0131(string directory, Mode mode)
    {
        if (mode == Mode.Plain)
            return;

        var builder = new JsonColdStoreOptionsBuilder(directory);
        Configure(builder, mode);
        var keyed = builder.Build();
        var plain = new JsonColdStoreOptionsBuilder(directory).Build();
        // The event log isn't needed for what is checked here.
        var events = Path.Combine(directory, "_events");
        if (Directory.Exists(events))
            Directory.Delete(events, recursive: true);

        foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetRelativePath(directory, path).StartsWith("_locks", StringComparison.Ordinal))
                continue;

            var extension = Path.GetExtension(path);
            if (extension == ".jcs")
            {
                var record = JsonColdStorePayloadCodec.Decode(File.ReadAllBytes(path), plain);
                File.WriteAllBytes(path, JsonColdStorePayloadCodec.Encode(record, keyed));
            }
            else if (extension == ".json" && mode == Mode.Encrypted)
            {
                var json = File.ReadAllBytes(path);
                if (Path.GetFileName(path) == "_store.json")
                {
                    var metadata = JsonNode.Parse(json)!;
                    metadata["policy"]!["encryptionEnabled"] = true;
                    json = Encoding.UTF8.GetBytes(metadata.ToJsonString());
                }

                File.WriteAllBytes(path, JsonColdStorePayloadCodec.Encode(json, keyed));
            }
        }
    }

    private static Dictionary<string, byte[]> Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(directory, path), File.ReadAllBytes);

    private static void Restore(string directory, Dictionary<string, byte[]> files)
    {
        foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
            File.Delete(path);

        foreach (var (relative, bytes) in files)
        {
            var path = Path.Combine(directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
    }

    // ----- fixtures ----------------------------------------------------------------------------

    internal static async Task SaveNote(string directory, Mode mode, bool eventLog = true, string id = "first")
    {
        await using var context = new InterruptedContext(directory, mode, eventLog);
        context.Notes.Add(new Note { Id = id });
        await context.SaveChangesAsync();
    }

    internal static string[] FilesUnder(string directory, params string[] segments)
    {
        var folder = Path.Combine([directory, .. segments]);
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];
    }

    internal static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-interrupted-save-tests", Guid.NewGuid().ToString("N"));

    private static void Configure(JsonColdStoreOptionsBuilder store, Mode mode)
    {
        store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
        if (mode == Mode.Encrypted)
            store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
        if (mode == Mode.IntegrityKey)
            store.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()));
    }

    public sealed class Person
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }

    public sealed class Note
    {
        public string Id { get; set; } = "";
    }

    internal sealed class InterruptedContext(string directory, Mode mode, bool eventLog = true) : DbContext
    {
        public DbSet<Person> People => Set<Person>();

        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                Configure(store, mode);
                if (!eventLog)
                    store.UseEventLog(false, TimeSpan.FromDays(1));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Person>(entity =>
            {
                entity.HasKey(person => person.Id);
                entity.HasIndex(person => person.Name);
            });
            modelBuilder.Entity<Note>().HasKey(note => note.Id);
        }
    }
}

public sealed class JsonColdStoreInterruptedSaveReaderTests
{
    [Theory]
    [InlineData(Change.Add, Stop.RecordNotInPlace)]
    [InlineData(Change.Add, Stop.RecordInPlace)]
    [InlineData(Change.Update, Stop.RecordInPlace)]
    [InlineData(Change.Delete, Stop.RecordInPlace)]
    public async Task TheFirstWriterWithAKeyFinishesASaveOfAPlainStore(Change change, Stop stop) =>
        await Finish(change, stop, Mode.Plain, Mode.Encrypted);

    [Theory]
    [InlineData(Change.Add, Stop.RecordNotInPlace, Mode.Encrypted)]
    [InlineData(Change.Add, Stop.RecordInPlace, Mode.Encrypted)]
    [InlineData(Change.Update, Stop.RecordInPlace, Mode.Encrypted)]
    [InlineData(Change.Delete, Stop.RecordInPlace, Mode.Encrypted)]
    [InlineData(Change.Add, Stop.RecordInPlace, Mode.IntegrityKey)]
    [InlineData(Change.Update, Stop.RecordInPlace, Mode.IntegrityKey)]
    [InlineData(Change.Delete, Stop.RecordNotInPlace, Mode.IntegrityKey)]
    public async Task AReaderFinishesTheSaveAndTheStoreIsConverted(Change change, Stop stop, Mode mode)
    {
        var directory = NewDirectory();
        await Prepare(directory, change, stop, mode);

        await ReadPeople(directory, mode);

        await AssertFinished(directory, change, stop, mode);
    }

    [Fact]
    public async Task AReaderThatFinishesASaveOfAPlainStoreEncryptsItsOldLayoutFoldersToo()
    {
        var directory = NewDirectory();
        await Prepare(directory, Change.Add, Stop.RecordInPlace, Mode.Plain);
        var oldFile = Path.Combine(directory, nameof(Note), "old.json");
        Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
        await File.WriteAllTextAsync(oldFile, """{"Id":"old","Extra":"plainOldText"}""");

        await ReadPeople(directory, Mode.Encrypted);

        Assert.DoesNotContain(
            "plainOldText",
            string.Concat(FilesUnder(directory, nameof(Note)).Select(File.ReadAllText)),
            StringComparison.Ordinal);
        await AssertFinished(directory, Change.Add, Stop.RecordInPlace, Mode.Encrypted);
    }

    [Fact]
    public async Task APendingSaveWhoseRecordCannotBeReadIsSetAside()
    {
        var directory = NewDirectory();
        var pending = await Prepare(directory, Change.Add, Stop.RecordInPlace, Mode.Plain);
        await File.WriteAllTextAsync(Path.Combine(directory, pending.Record), "not a record");

        await SaveNote(directory, Mode.Plain, eventLog: false);
        await SaveNote(directory, Mode.Plain, eventLog: false, id: "second");

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Equal(
            pending.ManifestId.ToString("N") + ".json",
            Path.GetFileName(Assert.Single(FilesUnder(directory, "_transactions", "failed"))));
        Assert.Contains("manifest.failed", string.Concat(FilesUnder(directory, "_events").Select(File.ReadAllText)));
    }

    [Fact]
    public async Task APendingSaveWhoseIndexCannotBeReadIsSetAside()
    {
        var directory = NewDirectory();
        await Prepare(directory, Change.Add, Stop.RecordInPlace, Mode.Plain);
        var index = Assert.Single(
            FilesUnder(directory, "entities"),
            path => Path.GetFileName(Path.GetDirectoryName(path)) == "indexes");
        await File.WriteAllTextAsync(index, "not an index");

        await SaveNote(directory, Mode.Plain);

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Single(FilesUnder(directory, "_transactions", "failed"));
        await using var context = new InterruptedContext(directory, Mode.Plain);
        await context.Database.RebuildJsonColdStoreIndexesAsync();
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task APendingSaveOfAnEntityTheModelDoesNotHaveIsFinished()
    {
        var directory = NewDirectory();
        await SaveNote(directory, Mode.Plain);
        var target = JsonColdStoreRecordStore.GetRecordPathSegments("Elsewhere.Thing", "s:1");
        Directory.CreateDirectory(Path.Combine([directory, .. target[..^1]]));
        await File.WriteAllTextAsync(Path.Combine([directory, .. target]), "{}");
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(target, 2);
        await WritePending(directory, manifest);

        await SaveNote(directory, Mode.Plain, id: "second");

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Empty(FilesUnder(directory, "_transactions", "failed"));
    }

    [Theory]
    [InlineData("foo.jcs")]
    [InlineData("n_.jcs")]
    public async Task APendingSaveWhoseFileNameIsNotAnEncodedKeyIsSetAside(string fileName)
    {
        var directory = NewDirectory();
        await using (var context = new InterruptedContext(directory, Mode.Plain))
        {
            context.People.Add(new Person { Id = "kept", Name = "same" });
            await context.SaveChangesAsync();
        }

        var record = Assert.Single(
            FilesUnder(directory, "entities"),
            path => path.EndsWith(".jcs", StringComparison.Ordinal));
        var target = Path.GetRelativePath(directory, record).Split(Path.DirectorySeparatorChar);
        target[^1] = fileName;
        await File.WriteAllTextAsync(Path.Combine([directory, .. target]), "{}");
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(target, 2);
        await WritePending(directory, manifest);

        await SaveNote(directory, Mode.Plain, eventLog: false);

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Equal(
            manifest.ManifestId.ToString("N") + ".json",
            Path.GetFileName(Assert.Single(FilesUnder(directory, "_transactions", "failed"))));
        Assert.Contains("save-not-finished", string.Concat(FilesUnder(directory, "_events").Select(File.ReadAllText)));
    }
}
