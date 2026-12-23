using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>An old-layout file whose name is that of a current record and whose key is another one.</summary>
public sealed class JsonColdStoreOldLayoutImportTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "old-import-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class ItemContext(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private string OldFile => Path.Combine(_root, nameof(Item), "a.json");

    [Fact]
    public async Task TheImportKeepsAnOldFileThatHoldsAnotherKeyThanItsName()
    {
        await SeedAsync();

        await using var db = new ItemContext(_root);
        await db.Database.EnsureCreatedAsync();

        await AssertRecordsAsync("a=current,b=old");
        Assert.False(File.Exists(OldFile));
    }

    [Fact]
    public async Task ASaveBeforeTheImportKeepsAnOldFileThatHoldsAnotherKeyThanItsName()
    {
        await SeedAsync();
        await using (var db = new ItemContext(_root))
        {
            db.Items.Update(new Item { Id = "a", Name = "changed" });
            await db.SaveChangesAsync();
        }

        await using var import = new ItemContext(_root);
        await import.Database.EnsureCreatedAsync();

        await AssertRecordsAsync("a=changed,b=old");
        Assert.False(File.Exists(OldFile));
    }

    // A current record "a", and an old-layout file a.json that holds the key "b".
    private async Task SeedAsync()
    {
        await using (var db = new ItemContext(_root))
        {
            db.Items.Add(new Item { Id = "a", Name = "current" });
            await db.SaveChangesAsync();
        }

        Directory.CreateDirectory(Path.Combine(_root, nameof(Item)));
        await File.WriteAllTextAsync(OldFile, "{\"Id\":\"b\",\"Name\":\"old\"}");
    }

    private async Task AssertRecordsAsync(string expected)
    {
        await using var db = new ItemContext(_root);
        var items = await db.Database.ScanJsonColdStoreAsync<Item>();
        Assert.Equal(expected, string.Join(",", items.Select(item => item.Id + "=" + item.Name).Order(StringComparer.Ordinal)));
    }
}
