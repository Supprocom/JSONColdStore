using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Which old-layout files go with an import, a save or a delete: those that hold the key.</summary>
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

    public sealed class Price
    {
        public decimal Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class ItemContext(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private sealed class PriceContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Price>().Property(value => value.Id).ValueGeneratedNever();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private string OldFile => Path.Combine(_root, nameof(Item), "a.json");

    private string OldPriceFile => Path.Combine(_root, nameof(Price), "1.50.json");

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

    [Fact]
    public async Task AKeyRemovedWhileOnlyAnotherSpellingIsInTheOldLayoutStaysRemoved()
    {
        await WriteOldPriceAsync();

        await AssertRemovedForGoodAsync();
    }

    [Fact]
    public async Task ARemovedKeyDoesNotComeBackFromAnOldFileThatSpellsItAnotherWay()
    {
        await using (var db = new PriceContext(_root))
        {
            db.Add(new Price { Id = 1.5m, Name = "current" });
            await db.SaveChangesAsync();
        }

        await WriteOldPriceAsync();

        await AssertRemovedForGoodAsync();
    }

    private async Task WriteOldPriceAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, nameof(Price)));
        await File.WriteAllTextAsync(OldPriceFile, "{\"Id\":1.50,\"Name\":\"old\"}");
    }

    private async Task AssertRemovedForGoodAsync()
    {
        await using (var db = new PriceContext(_root))
        {
            db.Remove(new Price { Id = 1.5m });
            await db.SaveChangesAsync();
        }

        await using var read = new PriceContext(_root);
        await read.Database.EnsureCreatedAsync();

        Assert.Empty(await read.Database.ScanJsonColdStoreAsync<Price>());
        Assert.False(File.Exists(OldPriceFile));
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
