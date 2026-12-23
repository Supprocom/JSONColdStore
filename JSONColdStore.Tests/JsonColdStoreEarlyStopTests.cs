using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// First and Take over an Include of a required reference: the records whose related record is filtered out
// or missing leave the results, so reading must go on to the ones that stay. Expected values are what EF
// Core's InMemory provider answers.
public sealed class JsonColdStoreEarlyStopTests
{
    // No filter: the records are scanned.
    [Fact]
    public void WithoutAFilterTheRowsThatStayAreFound()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var items = db.Items.AsNoTracking().Include(item => item.Owner);

        Assert.Contains(items.First().Id, new[] { 5, 6 });
        Assert.Contains(items.FirstOrDefault()!.Id, new[] { 5, 6 });
        Assert.Contains(Assert.Single(items.Take(1).ToList()).Id, new[] { 5, 6 });
        Assert.Equal([5, 6], items.Take(2).ToList().Select(item => item.Id).Order().ToArray());
        Assert.Throws<InvalidOperationException>(() => items.Single());
    }

    // An equality on an indexed property: the index is read.
    [Fact]
    public void WithAnIndexedFilterTheRowThatStaysIsFound()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var items = db.Items.AsNoTracking().Include(item => item.Owner);

        Assert.Equal(5, items.First(item => item.Tag == "t").Id);
        Assert.Equal(5, items.FirstOrDefault(item => item.Tag == "t")!.Id);
        Assert.Equal([5], items.Where(item => item.Tag == "t").Take(1).ToList().Select(item => item.Id).ToArray());
        Assert.Equal([5], items.Where(item => item.Tag == "t").Take(2).ToList().Select(item => item.Id).ToArray());
        Assert.Equal(5, items.Single(item => item.Tag == "t").Id);
    }

    // Records 1 to 4 (a hidden or a missing owner) come before the two that stay.
    private static StopDb Seeded(string path)
    {
        var db = new StopDb(path);
        db.Database.EnsureCreated();
        db.Owners.AddRange(new StopOwner { Id = 1, Hidden = true }, new StopOwner { Id = 2 });
        db.Items.AddRange(
            new StopItem { Id = 1, OwnerId = 1, Tag = "t" },
            new StopItem { Id = 2, OwnerId = 99, Tag = "t" },
            new StopItem { Id = 3, OwnerId = 1, Tag = "t" },
            new StopItem { Id = 4, OwnerId = 1, Tag = "t" },
            new StopItem { Id = 5, OwnerId = 2, Tag = "t" },
            new StopItem { Id = 6, OwnerId = 2, Tag = "u" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private sealed class StopDb(string path) : DbContext
    {
        public DbSet<StopItem> Items => Set<StopItem>();

        public DbSet<StopOwner> Owners => Set<StopOwner>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<StopOwner>(entity =>
            {
                entity.Property(owner => owner.Id).ValueGeneratedNever();
                entity.HasQueryFilter(owner => !owner.Hidden);
            });
            modelBuilder.Entity<StopItem>(entity =>
            {
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.HasIndex(item => item.Tag);
                entity.HasOne(item => item.Owner).WithMany().HasForeignKey(item => item.OwnerId).IsRequired();
            });
        }
    }

    private sealed class StopOwner
    {
        public int Id { get; set; }

        public bool Hidden { get; set; }
    }

    private sealed class StopItem
    {
        public int Id { get; set; }

        public int OwnerId { get; set; }

        public string Tag { get; set; } = "";

        public StopOwner? Owner { get; set; }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-stop-" + Guid.NewGuid().ToString("N"));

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
