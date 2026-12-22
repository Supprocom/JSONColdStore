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
