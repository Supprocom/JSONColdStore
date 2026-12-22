using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

internal abstract class QueryFaultContext(string path) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase(
            path,
            store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

    internal static string NewDirectory() => Directory.CreateTempSubdirectory("jcs-fault-").FullName;
}

// Contains over a set with its own comparer answers as the set does, also over an indexed property and the key.
public sealed class JsonColdStoreOwnEqualityContainsTests
{
    [Fact]
    public void ASetsComparerDecidesWhatMatches()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new ContainsContext(directory))
        {
            seed.Add(new Named { Id = "a", Name = "alpha" });
            seed.Add(new Named { Id = "b", Name = "beta" });
            seed.SaveChanges();
        }

        using var db = new ContainsContext(directory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ALPHA" };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "B" };

        Assert.Equal(["a"], db.Items.Where(item => names.Contains(item.Name)).AsEnumerable().Select(item => item.Id).ToArray());
        Assert.Equal(["b"], db.Items.Where(item => ids.Contains(item.Id)).AsEnumerable().Select(item => item.Id).ToArray());
    }

    private sealed class ContainsContext(string path) : QueryFaultContext(path)
    {
        public DbSet<Named> Items => Set<Named>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Named>().HasIndex(item => item.Name);
    }

    private sealed class Named
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }
}

// A record that an inner join drops leaves a collection that is a set, not only one that is a list.
public sealed class JsonColdStoreSetNavigationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADroppedRecordLeavesASet(bool tracked)
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new ShopContext(directory))
        {
            var shown = new Maker { Id = 1 };
            var hidden = new Maker { Id = 2, Hidden = true };
            var shop = new Shop { Id = 1 };
            shop.Items.Add(new Item { Id = 1, Maker = shown });
            shop.Items.Add(new Item { Id = 2, Maker = hidden });
            seed.Add(shop);
            seed.SaveChanges();
        }

        using var db = new ShopContext(directory);
        var shops = db.Set<Shop>().Include(shop => shop.Items).ThenInclude(item => item.Maker);

        var loaded = (tracked ? shops.AsTracking() : shops.AsNoTracking()).Single();

        Assert.Equal([1], loaded.Items.Select(item => item.Id).ToArray());
    }

    private sealed class ShopContext(string path) : QueryFaultContext(path)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Shop>().Property(shop => shop.Id).ValueGeneratedNever();
            modelBuilder.Entity<Maker>(entity =>
            {
                entity.Property(maker => maker.Id).ValueGeneratedNever();
                entity.HasQueryFilter(maker => !maker.Hidden);
            });
            modelBuilder.Entity<Item>(entity =>
            {
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.HasOne(item => item.Maker).WithMany().IsRequired();
            });
        }
    }

    private sealed class Shop
    {
        public int Id { get; set; }

        public HashSet<Item> Items { get; } = [];
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public Maker? Maker { get; set; }
    }

    private sealed class Maker
    {
        public int Id { get; set; }

        public bool Hidden { get; set; }
    }
}
