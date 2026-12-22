using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A filter, ordering or projection that reads related records gives EF Core's answer (the expected values
// are what EF Core's InMemory provider answers). What can't be answered stops with an exception that names
// it: it never answers "no rows" or "every row".
public sealed class JsonColdStoreQueryGuardTests
{
    [Fact]
    public void RelatedRecordsAreReadInEveryPartOfAQueryWithoutInclude()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var customers = db.Customers.AsNoTracking();
        var orders = db.Orders.AsNoTracking();

        Assert.Equal([1], customers.Where(c => c.Orders.Count > 1).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal(1, customers.Count(c => c.Orders.Count > 1));
        Assert.True(customers.Any(c => c.Orders.Count > 1));
        Assert.Equal(1, customers.OrderBy(c => c.Id).First(c => c.Orders.Count > 1).Id);
        Assert.Equal(1, customers.Single(c => c.Orders.Any(o => o.Total > 6)).Id);
        Assert.Empty(customers.Where(c => c.Orders.All(o => o.Total > 6)).ToList());
        Assert.Equal([1, 2], orders.Where(o => o.Customer!.Name == "Ann").AsEnumerable().Select(o => o.Id).Order().ToArray());
        Assert.Empty(orders.Where(o => o.Customer == null).ToList());
        Assert.Equal([1], customers.Where(c => c.Orders.Any(o => o.Total > 1 && o.Customer!.Id > 0 && o.Lines.Any())).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal([1], customers.Where(c => c.Id > 0 && c.Orders.Count > 1).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal([3, 1, 2], orders.OrderByDescending(o => o.Customer!.Name).ThenBy(o => o.Id).AsEnumerable().Select(o => o.Id).ToArray());
        Assert.Equal([2, 1], customers.OrderBy(c => c.Orders.Count).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal(["Ann", "Ann", "Bob"], orders.OrderBy(o => o.Id).Select(o => o.Customer!.Name).ToArray());
        Assert.Equal([2, 1], customers.OrderBy(c => c.Id).Select(c => c.Orders.Count).ToArray());
        // The caller does not get navigations it did not ask for.
        Assert.Empty(customers.Single(c => c.Orders.Count > 1).Orders);
        Assert.Null(orders.First(o => o.Customer!.Name == "Bob").Customer);
        // A tracked result is tracked without them too, and ExecuteUpdate writes the records it chose.
        Assert.Equal(1, db.Customers.Where(c => c.Orders.Count > 1).ExecuteUpdate(s => s.SetProperty(c => c.Score, 9)));
        Assert.Equal([9, 0], db.Customers.AsNoTracking().OrderBy(c => c.Id).Select(c => c.Score).ToArray());
    }

    [Fact]
    public void TheMessageNamesTheNavigationAndShowsTheExpressionWithoutValues()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var secret = "Ann-secret-name";

        var ex = Assert.Throws<NotSupportedException>(() => db.Customers.Where(c => c.Score >= 0).ExecuteUpdate(
            s => s.SetProperty(c => c.Score, c => c.Name == secret ? c.Orders.Count : 424242)));

        Assert.Contains("GuardCustomer.Orders'", ex.Message);
        Assert.DoesNotContain("Ann-secret-name", ex.Message);
        Assert.DoesNotContain("424242", ex.Message);
        Assert.True(ex.Message.Length < 600, ex.Message);
    }

    [Fact]
    public void AModelQueryFilterThatReadsRelatedRecordsIsApplied()
    {
        using var directory = new TempDir();
        using (var seed = new GuardDb(directory.Path, filterOnNavigation: false))
        {
            Seed(seed);
            seed.Customers.Add(new GuardCustomer { Id = 3, Name = "Cid" });
            seed.SaveChanges();
        }

        using var db = new GuardFilterDb(directory.Path);
        Assert.Equal([1, 2], db.Customers.AsNoTracking().AsEnumerable().Select(c => c.Id).Order().ToArray());
        Assert.Equal(2, db.Customers.Count());
        // The filter of an included or related record is applied to it as well.
        Assert.Equal(3, db.Orders.Include(o => o.Customer).AsNoTracking().ToList().Count);
    }

    [Fact]
    public void WhatWorksInsteadGivesTheRightAnswer()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);

        // Filter on the foreign key.
        Assert.Equal([1, 2], db.Orders.Where(o => o.CustomerId == 1).OrderBy(o => o.Id).Select(o => o.Id).ToArray());

        // Load with Include and filter afterwards in memory.
        var many = db.Customers.Include(c => c.Orders).OrderBy(c => c.Id).ToList()
            .Where(c => c.Orders.Count > 1).Select(c => c.Id).ToArray();
        Assert.Equal([1], many);

        // Scalar filters, ordering and projections keep working.
        Assert.Equal(2, db.Customers.Count(c => c.Id > 1 && c.Name.StartsWith("B") || c.Id == 1));
        Assert.Equal(["Ann", "Bob"], db.Customers.OrderBy(c => c.Name).Select(c => c.Name).ToArray());
        Assert.Equal(2, db.Customers.Include(c => c.Orders).ThenInclude(o => o.Lines).Single(c => c.Id == 1).Orders.Count);
    }

    [Fact]
    public void ANavigationThatTheSameQueryIncludesIsAllowedInTheFilterAndTheOrdering()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);

        Assert.Equal([1], db.Customers.Include(c => c.Orders).Where(c => c.Orders.Count > 1).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal([1], db.Customers.Include(c => c.Orders).Where(c => c.Orders.Any(o => o.Total > 6)).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal([2], db.Orders.Include(o => o.Customer).Where(o => o.Customer!.Name == "Bob").AsEnumerable().Select(o => o.Customer!.Id).ToArray());
        Assert.Equal([3, 2, 1], db.Orders.Include(o => o.Customer).OrderBy(o => o.Customer!.Name == "Bob" ? 0 : 1).ThenByDescending(o => o.Id).AsEnumerable().Select(o => o.Id).ToArray());
    }

    [Fact]
    public void WhatStaysRefusedNamesItself()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);

        // Records compared by reference.
        var captured = new GuardOrder { Id = 1 };
        Assert.Throws<NotSupportedException>(() => db.Customers.Where(c => c.Orders.Contains(captured)).ToList());
        // A record handed back by a method.
        Assert.Throws<NotSupportedException>(() => db.Customers.Where(c => c.Orders.First().Total > 4).ToList());
        // A value that ExecuteUpdate would compute from related records.
        Assert.Throws<NotSupportedException>(() => db.Customers.ExecuteUpdate(s => s.SetProperty(c => c.Score, c => c.Orders.Count)));
        // Related records returned by a projection.
        Assert.Throws<NotSupportedException>(() => db.Customers.Select(c => c.Orders).ToList());
    }

    [Fact]
    public void ProjectionsRunOnTheReadRecordAndTypesWithoutNavigationsAllowComputedMembers()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        db.Lines.Add(new GuardLine { Id = 2, OrderId = 3, Qty = 5 });
        db.SaveChanges();

        // Projections: the whole record, a method over it, computed members.
        Assert.Equal([1, 2], db.Customers.OrderBy(c => c.Id).Select(c => c).AsEnumerable().Select(c => c.Id).ToArray());
        Assert.Equal(["Ann1", "Bob2"], db.Customers.OrderBy(c => c.Id).Select(c => new { c, c.Name }).AsEnumerable().Select(x => x.Name + x.c.Id).ToArray());
        Assert.Equal([2, 10], db.Lines.OrderBy(l => l.Id).Select(l => l.Double).ToArray());
        // A navigation in a projection is still refused.
        Assert.Throws<NotSupportedException>(() => db.Customers.Select(c => new { c, c.Orders.Count }).ToList());

        // A type without navigations: computed members and the whole record in a method.
        Assert.Equal([2], db.Lines.Where(l => l.Double > 5).Select(l => l.Id).ToArray());
        Assert.Equal([2, 1], db.Lines.OrderByDescending(l => l.Double).Select(l => l.Id).ToArray());
        Assert.Equal([2], db.Lines.Where(l => IsBig(l)).Select(l => l.Id).ToArray());
        // A [NotMapped] property with its own field is never stored: refused. A record compared with a record too.
        Assert.Throws<NotSupportedException>(() => db.Lines.Where(l => l.Stale == 0).ToList());
        var captured = new GuardLine { Id = 1 };
        Assert.Throws<NotSupportedException>(() => db.Lines.Where(l => l == captured).ToList());
        // A type with navigations: a computed member or the whole record in a filter stays refused.
        Assert.Throws<NotSupportedException>(() => db.Customers.Where(c => IsKnown(c)).ToList());
    }

    private static bool IsBig(GuardLine line) => line.Qty > 3;

    private static bool IsKnown(GuardCustomer customer) => customer.Name.Length > 0;

    private static GuardDb Seeded(string path)
    {
        var db = new GuardDb(path, filterOnNavigation: false);
        Seed(db);
        return db;
    }

    private static void Seed(GuardDb db)
    {
        db.Database.EnsureCreated();
        db.Customers.AddRange(new GuardCustomer { Id = 1, Name = "Ann" }, new GuardCustomer { Id = 2, Name = "Bob" });
        db.Orders.AddRange(
            new GuardOrder { Id = 1, CustomerId = 1, Total = 5 },
            new GuardOrder { Id = 2, CustomerId = 1, Total = 7, Lines = [new GuardLine { Id = 1, Qty = 1 }] },
            new GuardOrder { Id = 3, CustomerId = 2, Total = 3 });
        db.SaveChanges();
    }

    // Owned objects are loaded with their owner, so a query may use them; a navigation from one of them to a
    // record of its own is still not loaded and is still refused.
    [Fact]
    public void OwnedObjectsAreUsableAndANavigationFromOneIsStillRefused()
    {
        using var directory = new TempDir();
        using (var seed = new OwnedGuardDb(directory.Path))
        {
            seed.Add(new OwnedGuardCountry { Id = 1, Name = "c" });
            seed.Add(new OwnedGuardHost
            {
                Id = 1,
                Home = new OwnedGuardHome { Street = "a", CountryId = 1 },
                Items = { new OwnedGuardItem { Sku = "s", Qty = 2 } },
            });
            seed.Add(new OwnedGuardHost { Id = 2 });
            seed.SaveChanges();
        }

        using var db = new OwnedGuardDb(directory.Path);
        var hosts = db.Hosts.AsNoTracking();

        Assert.Equal([1], hosts.Where(h => h.Home!.Street == "a").Select(h => h.Id).ToList());
        Assert.Equal([2], hosts.Where(h => h.Home == null).Select(h => h.Id).ToList());
        Assert.Equal([1], hosts.Where(h => h.Items.Any(i => i.Qty > 1)).Select(h => h.Id).ToList());
        Assert.Equal(1, hosts.Count(h => h.Items.Count > 0));
        Assert.Equal([2, 1], hosts.OrderBy(h => h.Home!.Street).Select(h => h.Id).ToList());
        Assert.Equal(["a", null], hosts.OrderBy(h => h.Id).Select(h => h.Home!.Street).ToList().Select(street => (string?)street));
        Assert.Equal(["a", null], hosts.OrderBy(h => h.Id).Select(h => h.Home).ToList().Select(home => home?.Street));

        var refused = Assert.Throws<NotSupportedException>(
            () => hosts.Where(h => h.Home!.Country!.Name == "c").ToList());
        Assert.Contains("navigation", refused.Message);
        Assert.Contains("Expression:", refused.Message);
    }

    private sealed class OwnedGuardDb(string path) : DbContext
    {
        public DbSet<OwnedGuardHost> Hosts => Set<OwnedGuardHost>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OwnedGuardCountry>().Property(c => c.Id).ValueGeneratedNever();
            modelBuilder.Entity<OwnedGuardHost>(entity =>
            {
                entity.Property(h => h.Id).ValueGeneratedNever();
                entity.OwnsOne(h => h.Home, home => home.HasOne(x => x.Country).WithMany().HasForeignKey(x => x.CountryId));
                entity.OwnsMany(h => h.Items, items =>
                {
                    items.WithOwner().HasForeignKey("HostId");
                    items.HasKey("HostId", "Sku");
                });
            });
        }
    }

    private sealed class OwnedGuardCountry
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class OwnedGuardHost
    {
        public int Id { get; set; }

        public OwnedGuardHome? Home { get; set; }

        public List<OwnedGuardItem> Items { get; set; } = [];
    }

    private sealed class OwnedGuardHome
    {
        public string Street { get; set; } = "";

        public int CountryId { get; set; }

        public OwnedGuardCountry? Country { get; set; }
    }

    private sealed class OwnedGuardItem
    {
        public string Sku { get; set; } = "";

        public int Qty { get; set; }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-guard-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }

    // The guard alone, on the model: a cast within a class hierarchy stands for the queried record.
    [Fact]
    public void CastsToADerivedTypeAreFollowedAndTheMemberIsCheckedOnThatType()
    {
        using var directory = new TempDir();
        using var db = new GuardPetDb(directory.Path);
        var model = db.Model;

        void Check(Expression<Func<GuardPet, bool>> filter) =>
            JsonColdStoreQueryGuard.CheckLambda(
                model, "The filter", filter, mode: JsonColdStoreQueryGuard.ModeFor(model, typeof(GuardPet)));

        // A derived type has a navigation, so the base type is read strictly.
        Assert.Equal(JsonColdStoreQueryGuard.WalkMode.Strict, JsonColdStoreQueryGuard.ModeFor(model, typeof(GuardPet)));

        Check(p => p is GuardDog && ((GuardDog)p).Barks > 1);
        Check(p => (p as GuardDog) != null && (p as GuardDog)!.Barks > 1);
        Check(p => p is GuardDog);

        Assert.Throws<NotSupportedException>(() => Check(p => ((GuardDog)p).Unstored > 1));
        Assert.Throws<NotSupportedException>(() => Check(p => ((GuardDog)p).Twice > 1));
        Assert.Throws<NotSupportedException>(() => Check(p => ((GuardDog)p).Toys.Count > 0));
        Assert.Throws<NotSupportedException>(() => Check(p => (p as GuardDog)!.Toys.Count > 0));

        // Without navigations anywhere in the hierarchy a computed member is there, a [NotMapped] one is not.
        Assert.Equal(JsonColdStoreQueryGuard.WalkMode.Lenient, JsonColdStoreQueryGuard.ModeFor(model, typeof(GuardShape)));
        Expression<Func<GuardShape, bool>> computed = x => x is GuardSquare && ((GuardSquare)x).Area > 1;
        Expression<Func<GuardShape, bool>> unstored = x => x is GuardSquare && ((GuardSquare)x).Unstored > 1;
        JsonColdStoreQueryGuard.CheckLambda(model, "The filter", computed, mode: JsonColdStoreQueryGuard.WalkMode.Lenient);
        Assert.Throws<NotSupportedException>(() => JsonColdStoreQueryGuard.CheckLambda(
            model, "The filter", unstored, mode: JsonColdStoreQueryGuard.WalkMode.Lenient));
    }

    private sealed class GuardPetDb(string path) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, store => store.UseFsyncOnWrite(false));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<GuardPet>().Property(p => p.Id).ValueGeneratedNever();
            modelBuilder.Entity<GuardDog>().HasMany(d => d.Toys).WithOne().HasForeignKey(t => t.DogId);
            modelBuilder.Entity<GuardToy>().Property(t => t.Id).ValueGeneratedNever();
            modelBuilder.Entity<GuardShape>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<GuardSquare>().Property(x => x.Side);
        }
    }

    private class GuardPet
    {
        public int Id { get; set; }
    }

    private sealed class GuardDog : GuardPet
    {
        public int Barks { get; set; }

        public int Twice => Barks * 2;

        [NotMapped]
        public int Unstored { get; set; }

        public List<GuardToy> Toys { get; set; } = [];
    }

    private sealed class GuardToy
    {
        public int Id { get; set; }

        public int DogId { get; set; }
    }

    private class GuardShape
    {
        public int Id { get; set; }
    }

    private sealed class GuardSquare : GuardShape
    {
        public int Side { get; set; }

        public int Area => Side * Side;

        [NotMapped]
        public int Unstored { get; set; }
    }

    private class GuardDb(string path, bool filterOnNavigation) : DbContext
    {
        public DbSet<GuardCustomer> Customers => Set<GuardCustomer>();

        public DbSet<GuardOrder> Orders => Set<GuardOrder>();

        public DbSet<GuardLine> Lines => Set<GuardLine>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<GuardCustomer>(entity =>
            {
                entity.Property(c => c.Id).ValueGeneratedNever();
                entity.HasMany(c => c.Orders).WithOne(o => o.Customer).HasForeignKey(o => o.CustomerId);
                if (filterOnNavigation)
                    entity.HasQueryFilter(c => c.Orders.Any());
            });
            modelBuilder.Entity<GuardOrder>(entity =>
            {
                entity.Property(o => o.Id).ValueGeneratedNever();
                entity.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
            });
            modelBuilder.Entity<GuardLine>().Property(l => l.Id).ValueGeneratedNever();
        }
    }

    private sealed class GuardFilterDb(string path) : GuardDb(path, true);

    private sealed class GuardCustomer
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public int Score { get; set; }

        public List<GuardOrder> Orders { get; set; } = [];
    }

    private sealed class GuardOrder
    {
        public int Id { get; set; }

        public int CustomerId { get; set; }

        public GuardCustomer? Customer { get; set; }

        public decimal Total { get; set; }

        public List<GuardLine> Lines { get; set; } = [];
    }

    private sealed class GuardLine
    {
        public int Id { get; set; }

        public int OrderId { get; set; }

        public int Qty { get; set; }

        public int Double => Qty * 2;

        [NotMapped]
        public int Stale { get; set; }
    }
}
