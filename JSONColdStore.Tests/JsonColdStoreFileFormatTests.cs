using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Stores of format 3, the list of old-layout files, and a converted store's store file.</summary>
public sealed class JsonColdStoreFileFormatTests
{
    private static readonly string[] Keys = ["alice", "Bob@Example", "carol"];
    private static readonly string Long = new('k', 180);

    // An integrity key alone keeps the names made of the key, n_ ones among them; an encrypted store has s_ names.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreOfFormat3IsReadAsItIsAndItsFirstSaveMakesItFormat4(bool encrypted)
    {
        var directory = NewDirectory();
        var configure = Configure(encrypted);
        await SaveAsync(directory, configure, Keys);
        await SetFormatAsync(directory, configure, 3);
        var names = Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "records")
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Contains(names, name => name!.StartsWith(encrypted ? "s_" : "n_", StringComparison.Ordinal));
        var before = Snapshot(directory);

        await using (var context = new Store(directory, configure))
            Assert.Equal(3, (await context.Items.ToListAsync()).Count);

        Assert.Equal(before, Snapshot(directory));

        await SaveAsync(directory, configure, "dave");

        Assert.Equal(4, await FormatAsync(directory, configure));
        var after = Snapshot(directory);
        foreach (var (path, content) in before.Where(file => file.Key.Contains("records", StringComparison.Ordinal)))
            Assert.Equal(content, after[path]);

        await using var reopened = new Store(directory, configure);
        foreach (var id in Keys.Append("dave"))
            Assert.NotNull(await reopened.Items.FindAsync(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStopAfterTheEntryWithTheNewNumberIsFinishedByTheNextOpen(bool encrypted)
    {
        var directory = NewDirectory();
        var configure = Configure(encrypted);
        await SaveAsync(directory, configure, Keys);
        await SetFormatAsync(directory, configure, 3);

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(directory, configure)))
        {
            // A save that changes nothing, committed and not put in place: the number is still 3.
            var batch = new JsonColdStoreJournalBatch();
            batch.Stage(["_model.json"], await File.ReadAllBytesAsync(Path.Combine(directory, "_model.json")));
            var entry = await session.Records.Journal.StageAsync(batch);
            Assert.Contains(entry.Manifest.Operations, operation => operation.Target[^1] == "_store.json");
        }

        Assert.Equal(3, await FormatAsync(directory, configure));

        await SaveAsync(directory, configure, "dave");

        Assert.Equal(4, await FormatAsync(directory, configure));
        await using var context = new Store(directory, configure);
        Assert.Equal(4, (await context.Items.ToListAsync()).Count);
    }

    // The save that is finished at the open brought a new store file; the key that is added there writes it again.
    [Fact]
    public async Task AKeyAddedWhileASaveIsUnfinishedKeepsWhatThatSaveWroteIntoTheStoreFile()
    {
        var directory = NewDirectory();
        Action<JsonColdStoreOptionsBuilder> plain = builder => builder.UseFsyncOnWrite(false);
        await SaveAsync(directory, plain, "alice");
        var options = Options(directory, plain);
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
        {
            var batch = new JsonColdStoreJournalBatch();
            batch.Stage(
                ["_store.json"],
                new JsonColdStoreCatalog(session.Options).CreateMetadataBytes(
                    session.Metadata with { FormatVersion = JsonColdStoreCatalog.ExactNamesFormatVersion }));
            _ = await session.Records.Journal.StageAsync(batch);
        }

        var configure = Configure(encrypted: true);
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(directory, configure)))
        {
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);
            Assert.Equal(JsonColdStoreCatalog.ExactNamesFormatVersion, session.Metadata.FormatVersion);
        }

        var stored = await new JsonColdStoreCatalog(Options(directory, configure)).LoadAndValidateAsync();
        Assert.Equal(JsonColdStoreCatalog.ExactNamesFormatVersion, stored.FormatVersion);
        Assert.True(stored.Policy.EncryptionEnabled);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("removed")]
    [InlineData("added")]
    public async Task AnOldLayoutFileThatIsNotTheListedOneIsRefused(string what)
    {
        var directory = NewDirectory();
        var configure = Configure(encrypted: true);
        WriteOld(directory, "one");
        WriteOld(directory, "two");
        await SaveAsync(directory, configure, "new");
        var files = Directory.GetFiles(Path.Combine(directory, "Item"))
            .Where(JsonColdStoreOldLayout.IsNotTheList)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, files.Length);
        Assert.True(File.Exists(Path.Combine(directory, "Item", "_old-hashes.json")));

        if (what == "changed")
            File.Copy(files[0], files[1], overwrite: true);
        else if (what == "removed")
            File.Delete(files[1]);
        else
            WriteOld(directory, "three");

        await using var context = new Store(directory, configure);
        await Assert.ThrowsAnyAsync<InvalidDataException>(() => context.Items.ToListAsync());
    }

    [Fact]
    public async Task ALongKeyOfTheOldLayoutGetsASealedNameAndTheListGoesWithTheLastFile()
    {
        var directory = NewDirectory();
        var configure = Configure(encrypted: true);
        WriteOld(directory, Long);
        await SaveAsync(directory, configure, "new");

        var file = Assert.Single(
            Directory.GetFiles(Path.Combine(directory, "Item")),
            JsonColdStoreOldLayout.IsNotTheList);
        Assert.StartsWith("t_", Path.GetFileName(file), StringComparison.Ordinal);

        await using (var context = new Store(directory, configure))
        {
            var found = await context.Items.FindAsync(Long);
            context.Items.Remove(found!);
            await context.SaveChangesAsync();
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(directory, "Item")));
        await using var reopened = new Store(directory, configure);
        Assert.Single(await reopened.Items.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreFileFromBeforeTheConversionIsRefusedAndARepairTakesTheFiles(bool encrypted)
    {
        var directory = NewDirectory();
        await SaveAsync(directory, builder => builder.UseFsyncOnWrite(false), "alice");
        var storeFile = Path.Combine(directory, "_store.json");
        var earlier = await File.ReadAllBytesAsync(storeFile);
        var configure = Configure(encrypted);
        await SaveAsync(directory, configure, "carol");
        await File.WriteAllBytesAsync(storeFile, earlier);
        var before = Snapshot(directory);

        await using var context = new Store(directory, configure);
        context.Items.Add(new Item { Id = "dave" });
        await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        Assert.Equal(before, Snapshot(directory));

        context.ChangeTracker.Clear();
        await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        Assert.Equal(4, await FormatAsync(directory, configure));
        Assert.Equal(2, (await context.Items.ToListAsync()).Count);
    }

    private static Action<JsonColdStoreOptionsBuilder> Configure(bool encrypted) =>
        builder =>
        {
            builder.UseFsyncOnWrite(false);
            if (encrypted)
                builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()));
            else
                builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)9, 32).ToArray()));
        };

    private static JsonColdStoreOptions Options(string directory, Action<JsonColdStoreOptionsBuilder> configure)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory);
        configure(builder);
        return builder.Build();
    }

    private static async Task SetFormatAsync(string directory, Action<JsonColdStoreOptionsBuilder> configure, int format)
    {
        var catalog = new JsonColdStoreCatalog(Options(directory, configure));
        var metadata = await catalog.LoadAndValidateAsync();
        await catalog.WriteMetadataAsync(metadata with { FileFormat = format }, CancellationToken.None);
    }

    private static async Task<int> FormatAsync(string directory, Action<JsonColdStoreOptionsBuilder> configure) =>
        (await new JsonColdStoreCatalog(Options(directory, configure)).LoadAndValidateAsync()).FileFormat;

    private static async Task SaveAsync(
        string directory,
        Action<JsonColdStoreOptionsBuilder> configure,
        params string[] ids)
    {
        await using var context = new Store(directory, configure);
        foreach (var id in ids)
            context.Items.Add(new Item { Id = id });
        await context.SaveChangesAsync();
    }

    // A record of the old layout: <Type>/<id>.json.
    private static void WriteOld(string directory, string id)
    {
        Directory.CreateDirectory(Path.Combine(directory, "Item"));
        File.WriteAllBytes(
            Path.Combine(directory, "Item", id + ".json"),
            Encoding.UTF8.GetBytes($"{{\"Id\":\"{id}\"}}"));
    }

    private static SortedDictionary<string, string> Snapshot(string directory) =>
        new(
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(file => !Path.GetRelativePath(directory, file).StartsWith("_locks", StringComparison.Ordinal))
                .ToDictionary(file => Path.GetRelativePath(directory, file), file => Convert.ToBase64String(File.ReadAllBytes(file))),
            StringComparer.Ordinal);

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-format-" + Guid.NewGuid().ToString("N"));

    private sealed class Item
    {
        public string Id { get; set; } = "";
    }

    private sealed class Store(string directory, Action<JsonColdStoreOptionsBuilder> configure) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().HasKey(item => item.Id);

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                // These tests read every item.
                store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                configure(store);
            });
    }
}
