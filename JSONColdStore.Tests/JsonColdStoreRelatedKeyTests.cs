using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Tests;

// Filters on related records: keys are matched as EF Core compares them, and the two reads of such a
// query see the same state of the store.
public sealed class JsonColdStoreRelatedKeyTests
{
    [Fact]
    public void KeysThatAreEqualHaveTheSameHash()
    {
        using var directory = new TempDir();
        using var db = new KeyDb(directory.Path);
        var model = JsonColdStoreModelDescriptor.Create(db);

        var prices = new JsonColdStoreKeyValuesComparer(model.FindEntity(typeof(KeyPrice)).Key);
        Assert.True(prices.Equals([1.0m], [1.00m]));
        Assert.Equal(prices.GetHashCode([1.0m]), prices.GetHashCode([1.00m]));

        var codes = new JsonColdStoreKeyValuesComparer(model.FindEntity(typeof(KeyCode)).Key);
        Assert.True(codes.Equals(["ab"], ["AB"]));
        Assert.Equal(codes.GetHashCode(["ab"]), codes.GetHashCode(["AB"]));
    }

    [Fact]
    public void ASaveBetweenTheTwoReadsRepeatsTheWholeQuery()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var customers = db.Customers.AsNoTracking();

        var moved = WithOneSaveBetweenTheReads(
            () => customers.First(c => c.Orders.Count > 1).Id,
            () =>
            {
                using var other = new KeyDb(directory.Path);
                other.Orders.Remove(other.Orders.Single(o => o.Id == 2));
                other.Orders.Add(new KeyOrder { Id = 4, CustomerId = 2 });
                other.SaveChanges();
            });
        Assert.Equal(2, moved);

        // The record that was chosen is gone before it is read again.
        var removed = WithOneSaveBetweenTheReads(
            () => customers.Where(c => c.Orders.Count > 1).AsEnumerable().Select(c => c.Id).ToArray(),
            () =>
            {
                using var other = new KeyDb(directory.Path);
                other.Orders.RemoveRange(other.Orders.Where(o => o.CustomerId == 2).ToList());
                other.Customers.Remove(other.Customers.Single(c => c.Id == 2));
                other.SaveChanges();
            });
        Assert.Empty(removed);
    }

    [Fact]
    public async Task ExecuteUpdateHoldsOtherWritersOffBetweenItsReads()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        using var saved = new ManualResetEventSlim();
        Task? save = null;

        var updated = WithOneSaveBetweenTheReads(
            () => db.Customers.Where(c => c.Orders.Count > 1).ExecuteUpdate(s => s.SetProperty(c => c.Score, 7)),
            () =>
            {
                save = Task.Run(() =>
                {
                    using var other = new KeyDb(directory.Path);
                    other.Orders.Add(new KeyOrder { Id = 4, CustomerId = 2 });
                    other.SaveChanges();
                    saved.Set();
                });
                Assert.False(saved.Wait(TimeSpan.FromMilliseconds(500)));
            });

        Assert.Equal(1, updated);
        await save!;
        Assert.Equal(4, db.Orders.Count());
    }

    private static T WithOneSaveBetweenTheReads<T>(Func<T> query, Action save)
    {
        var saved = false;
        JsonColdStoreQueryExecutor.BeforeSecondRead.Value = () =>
        {
            if (saved)
                return;

            saved = true;
            save();
        };
        try
        {
            var result = query();
            Assert.True(saved);
            return result;
        }
        finally
        {
            JsonColdStoreQueryExecutor.BeforeSecondRead.Value = null;
        }
    }

    private static KeyDb Seeded(string path)
    {
        var db = new KeyDb(path);
        db.Database.EnsureCreated();
        db.Customers.AddRange(new KeyCustomer { Id = 1 }, new KeyCustomer { Id = 2 });
        db.Orders.AddRange(
            new KeyOrder { Id = 1, CustomerId = 1 },
            new KeyOrder { Id = 2, CustomerId = 1 },
            new KeyOrder { Id = 3, CustomerId = 2 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private sealed class KeyDb(string path) : DbContext
    {
        public DbSet<KeyCustomer> Customers => Set<KeyCustomer>();

        public DbSet<KeyOrder> Orders => Set<KeyOrder>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<KeyCustomer>(entity =>
            {
                entity.Property(c => c.Id).ValueGeneratedNever();
                entity.HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<KeyOrder>().Property(o => o.Id).ValueGeneratedNever();
            modelBuilder.Entity<KeyPrice>().Property(p => p.Id).ValueGeneratedNever();
            modelBuilder.Entity<KeyCode>().Property(c => c.Id).HasConversion(
                value => value,
                value => value,
                new ValueComparer<string>(
                    (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
                    value => StringComparer.OrdinalIgnoreCase.GetHashCode(value),
                    value => value));
        }
    }

    private sealed class KeyCustomer
    {
        public int Id { get; set; }

        public int Score { get; set; }

        public List<KeyOrder> Orders { get; set; } = [];
    }

    private sealed class KeyOrder
    {
        public int Id { get; set; }

        public int CustomerId { get; set; }
    }

    private sealed class KeyPrice
    {
        public decimal Id { get; set; }
    }

    private sealed class KeyCode
    {
        public string Id { get; set; } = "";
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-relkey-" + Guid.NewGuid().ToString("N"));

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
}
