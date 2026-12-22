using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>The list of old-layout files of a converted store, and the store file such a store needs.</summary>
public sealed class JsonColdStoreOldLayoutListTests
{
    private static readonly string Long = new('k', 180);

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
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-old-layout-" + Guid.NewGuid().ToString("N"));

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
            options.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                configure(builder);
            });
    }
}
