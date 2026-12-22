using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Two records of the old layout with one key.</summary>
public sealed class JsonColdStoreOldLayoutKeyTests
{
    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class ItemContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private sealed class LabelContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Label", entity =>
            {
                entity.IndexerProperty<string>("Id");
                entity.IndexerProperty<string>("Name");
                entity.HasKey("Id");
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
    }

    [Fact]
    public async Task TwoOldLayoutFilesWithOneKeyAndDifferentContentStopTheImportAndChangeNothing()
    {
        var directory = await OldLayoutAsync(
            nameof(Item),
            ("a.json", "{\"Id\":\"a\",\"Name\":\"one\"}"),
            ("b.json", "{\"Id\":\"a\",\"Name\":\"other\"}"));
        var before = Files(directory);
        await using var db = new ItemContext(directory);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.EnsureCreatedAsync());

        Assert.Contains("a.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("b.json", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Files(directory));
    }

    [Fact]
    public async Task TwoOldLayoutFilesWithOneKeyAndTheSameContentBecomeOneRecord()
    {
        var directory = await OldLayoutAsync(
            nameof(Item),
            ("a.json", "{\"Id\":\"a\",\"Name\":\"one\"}"),
            ("b.json", "{ \"Name\": \"one\", \"Id\": \"a\" }"));
        await using var db = new ItemContext(directory);

        await db.Database.EnsureCreatedAsync();

        Assert.Equal("one", Assert.Single(await db.Database.ScanJsonColdStoreAsync<Item>()).Name);
    }

    [Fact]
    public async Task TwoOldLayoutRowsWithOneKeyAndDifferentContentStopTheImportAndChangeNothing()
    {
        var directory = await OldLayoutAsync(
            "Label",
            ("_rows.json", "[{\"Id\":\"a\",\"Name\":\"one\"},{\"Id\":\"a\",\"Name\":\"other\"}]"));
        var before = Files(directory);
        await using var db = new LabelContext(directory);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.EnsureCreatedAsync());

        Assert.Contains("_rows.json", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Files(directory));
    }

    [Fact]
    public async Task TwoOldLayoutRowsWithOneKeyAndTheSameContentBecomeOneRecord()
    {
        var directory = await OldLayoutAsync(
            "Label",
            ("_rows.json", "[{\"Id\":\"a\",\"Name\":\"one\"},{\"Id\":\"a\",\"Name\":\"one\"}]"));
        await using var db = new LabelContext(directory);

        await db.Database.EnsureCreatedAsync();

        // A shared-type set can't be queried, so the stored record files are counted.
        Assert.Single(
            Directory.GetFiles(directory, "*.jcs", SearchOption.AllDirectories),
            path => Path.GetFileName(Path.GetDirectoryName(path)) == "records");
    }

    // Every file of the store's folder with its bytes, without the writer lock's own folder.
    private static string Files(string directory) =>
        string.Join(
            "\n",
            Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(directory, file))
                .Where(file => !file.StartsWith(JsonColdStoreDatabaseLock.LockDirectoryName, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .Select(file => file + " " + Convert.ToHexString(File.ReadAllBytes(Path.Combine(directory, file)))));

    private static async Task<string> OldLayoutAsync(string folder, params (string File, string Json)[] files)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "old-keys-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(directory, folder));
        foreach (var (file, json) in files)
            await File.WriteAllTextAsync(Path.Combine(directory, folder, file), json);

        return directory;
    }
}
