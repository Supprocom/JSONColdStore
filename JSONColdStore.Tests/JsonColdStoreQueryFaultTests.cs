using Microsoft.EntityFrameworkCore;
using JSONColdStore.Infrastructure;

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

// The query filter of an include target may read an owned object of the target.
public sealed class JsonColdStoreOwnedMemberFilterTests
{
    [Fact]
    public void AnIncludeAsksTheFilterWithTheOwnedObjectLoaded()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new ClientContext(directory))
        {
            var shown = new Client { Id = 1, Info = new ClientInfo() };
            var hidden = new Client { Id = 2, Info = new ClientInfo { Hidden = true } };
            var region = new Region { Id = 1 };
            region.Clients.Add(shown);
            region.Clients.Add(hidden);
            seed.Add(region);
            seed.AddRange(new Bill { Id = 1, Client = shown }, new Bill { Id = 2, Client = hidden });
            seed.SaveChanges();
        }

        using var db = new ClientContext(directory);
        var bills = db.Set<Bill>().AsNoTracking().Include(bill => bill.Client).OrderBy(bill => bill.Id).ToList();
        var loaded = db.Set<Region>().AsNoTracking().Include(region => region.Clients).Single();

        Assert.Equal(1, bills[0].Client?.Id);
        Assert.Null(bills[1].Client);
        Assert.Equal([1], loaded.Clients.Select(client => client.Id).ToArray());
    }

    private sealed class ClientContext(string path) : QueryFaultContext(path)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Region>().Property(region => region.Id).ValueGeneratedNever();
            modelBuilder.Entity<Bill>().Property(bill => bill.Id).ValueGeneratedNever();
            modelBuilder.Entity<Region>().HasMany(region => region.Clients).WithOne();
            modelBuilder.Entity<Bill>().HasOne(bill => bill.Client).WithMany();
            modelBuilder.Entity<Client>(entity =>
            {
                entity.Property(client => client.Id).ValueGeneratedNever();
                entity.OwnsOne(client => client.Info);
                entity.HasQueryFilter(client => !client.Info!.Hidden);
            });
        }
    }

    private sealed class Region
    {
        public int Id { get; set; }

        public List<Client> Clients { get; } = [];
    }

    private sealed class Client
    {
        public int Id { get; set; }

        public ClientInfo? Info { get; set; }
    }

    private sealed class ClientInfo
    {
        public bool Hidden { get; set; }
    }

    private sealed class Bill
    {
        public int Id { get; set; }

        public Client? Client { get; set; }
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

// The snapshot of an object of one's own is a copy, also when the copy is written differently, so a change inside
// the object is seen.
public sealed class JsonColdStorePlainSnapshotTests
{
    [Fact]
    public void AChangeInsideAValueThatIsWrittenDifferentlyEachTimeIsSaved()
    {
        var directory = QueryFaultContext.NewDirectory();
        var options = new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(directory, store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .LogTo(_ => { }, Microsoft.Extensions.Logging.LogLevel.Warning)
            .Options;
        using (var seed = new RtDb<RtHolder<RtTimed>>(options))
        {
            seed.Add(new RtHolder<RtTimed> { Id = 1, P = new RtTimed { Name = "x" } });
            seed.SaveChanges();
        }

        using (var db = new RtDb<RtHolder<RtTimed>>(options))
        {
            db.Set<RtHolder<RtTimed>>().Single().P!.Name = "y";
            db.SaveChanges();
        }

        using var after = new RtDb<RtHolder<RtTimed>>(options);
        Assert.Equal("y", after.Set<RtHolder<RtTimed>>().Single().P!.Name);
    }
}

// Half of a two-part character is found as deep as a record can hold a value.
public sealed class JsonColdStoreHalfCharacterDepthTests
{
    [Fact]
    public void HalfACharacterDeepInsideListsIsRefused()
    {
        var options = new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(QueryFaultContext.NewDirectory())
            .Options;
        using var db = new RtDb<RtText>(options);
        var descriptor = JsonColdStoreModelDescriptor.Create(db).FindEntity(typeof(RtText));
        object nested = "a\uD800b";
        for (var level = 0; level < 40; level++)
            nested = new List<object> { nested };

        Assert.Throws<DbUpdateException>(() => JsonColdStoreHalfCharacters.ThrowIfAny(
            descriptor,
            new Dictionary<string, object?> { ["Text"] = nested },
            null));
    }
}

// A filter over a navigation that is only a field is refused: nothing is loaded into a field.
public sealed class JsonColdStoreFieldNavigationTests
{
    [Fact]
    public void AFilterOverAFieldNavigationIsRefused()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new WareContext(directory))
        {
            seed.Add(new Ware { Id = 1, Maker = new WareMaker { Id = 1, Name = "a" } });
            seed.SaveChanges();
        }

        using var db = new WareContext(directory);

        Assert.Throws<NotSupportedException>(
            () => db.Set<Ware>().Where(ware => ware.Maker!.Name == "a").ToList());
    }

    private sealed class WareContext(string path) : QueryFaultContext(path)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<WareMaker>().Property(maker => maker.Id).ValueGeneratedNever();
            modelBuilder.Entity<Ware>(entity =>
            {
                entity.Property(ware => ware.Id).ValueGeneratedNever();
                entity.HasOne<WareMaker>(nameof(Ware.Maker)).WithMany();
            });
        }
    }

    private sealed class Ware
    {
        public int Id { get; set; }

        public WareMaker? Maker;
    }

    private sealed class WareMaker
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}

// A comparison of two members of the record is answered by the filter.
public sealed class JsonColdStoreTwoMemberFilterTests
{
    [Fact]
    public void TwoMembersOfARecordAreCompared()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new PairContext(directory))
        {
            seed.Add(new Pair { Id = 1, A = 1, B = 1, Values = [1] });
            seed.Add(new Pair { Id = 2, A = 3, B = 4, Values = [9] });
            seed.SaveChanges();
        }

        using var db = new PairContext(directory);
        int[] Ids(IQueryable<Pair> query) => query.AsEnumerable().Select(pair => pair.Id).ToArray();

        Assert.Equal([1], Ids(db.Pairs.Where(pair => pair.A == pair.B)));
        Assert.Equal([1], Ids(db.Pairs.Where(pair => pair.Id == pair.A)));
        Assert.Equal([2], Ids(db.Pairs.Where(pair => pair.A < pair.B)));
        Assert.Equal([1], Ids(db.Pairs.Where(pair => pair.Values.Contains(pair.A))));
    }

    private sealed class PairContext(string path) : QueryFaultContext(path)
    {
        public DbSet<Pair> Pairs => Set<Pair>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Pair>().Property(pair => pair.Id).ValueGeneratedNever();
            modelBuilder.Entity<Pair>().HasIndex(pair => pair.A);
        }
    }

    private sealed class Pair
    {
        public int Id { get; set; }

        public int A { get; set; }

        public int B { get; set; }

        public List<int> Values { get; set; } = [];
    }
}

// A stored null of a complex property stays null, also for a nullable struct that the class gives a value.
public sealed class JsonColdStoreNullStructTests
{
    [Fact]
    public void AStoredNullStaysNull()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new PricedContext(directory))
        {
            seed.Add(new Priced { Id = 1, Price = null });
            seed.SaveChanges();
        }

        using var db = new PricedContext(directory);

        Assert.Null(db.Set<Priced>().Single().Price);
    }

    private sealed class PricedContext(string path) : QueryFaultContext(path)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Priced>().Property(priced => priced.Id).ValueGeneratedNever();
            modelBuilder.Entity<Priced>().ComplexProperty(priced => priced.Price);
        }
    }

    private sealed class Priced
    {
        public int Id { get; set; }

        public Price? Price { get; set; } = new Price { Amount = 5 };
    }

    private struct Price
    {
        public int Amount { get; set; }
    }
}
