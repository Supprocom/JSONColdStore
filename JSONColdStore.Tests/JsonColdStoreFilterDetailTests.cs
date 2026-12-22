using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Tests;

// An index entry that several values share, a query filter that reads a related record, and a byte[] in the
// query filter of an included entity.
public sealed class JsonColdStoreFilterDetailTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void FirstAndAnyFindTheEmptyTextBesideNullInTheSameIndexEntry(int nullId, int emptyId)
    {
        var directory = NewDirectory();
        using (var seed = new DetailContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Add(new Named { Id = nullId, Name = null });
            seed.SaveChanges();
            seed.Add(new Named { Id = emptyId, Name = "" });
            seed.SaveChanges();
        }

        using var context = new DetailContext(directory);
        var empty = "";

        Assert.True(context.Named.Any(row => row.Name == ""));
        Assert.True(context.Named.Any(row => row.Name == empty));
        Assert.Equal(emptyId, context.Named.AsNoTracking().First(row => row.Name == "").Id);
        Assert.Equal(emptyId, context.Named.AsNoTracking().FirstOrDefault(row => row.Name == empty)!.Id);
        Assert.Equal([emptyId], context.Named.Where(row => row.Name == "").Take(1).Select(row => row.Id).ToArray());
        Assert.Equal(nullId, context.Named.AsNoTracking().First(row => row.Name == null).Id);
    }

    [Fact]
    public void AQueryFilterThatReadsARelatedRecordIsRefusedWhereverItWouldRun()
    {
        using var context = Related();

        Refused(() => context.Children.ToList());
        Refused(() => context.Children.Count());
        Refused(() => context.Children.Find(1));
        Refused(() => context.Holders.Include(holder => holder.Children).ToList());
        Refused(() => context.Children.Where(child => child.Id == 1)
            .ExecuteUpdate(update => update.SetProperty(child => child.HolderId, 1)));
        Assert.Equal(1, context.Children.IgnoreQueryFilters().Count());

        static void Refused(Func<object?> query)
        {
            var error = Assert.Throws<NotSupportedException>(() => query());
            Assert.True(error.Message.Contains(nameof(Child.Parent), StringComparison.Ordinal), error.Message);
        }
    }

    [Fact]
    public void AQueryFilterThatAsksForARelatedRecordByNameOrHandsOnTheWholeRecordIsRefused()
    {
        using var context = Related();

        Refused(() => context.Set<NamedChild>().ToList());
        Refused(() => context.Set<NamedChild>().Find(1));
        Refused(() => context.Holders.Include(holder => holder.ByName).ToList());
        Refused(() => context.Set<HandedChild>().ToList());
        Refused(() => context.Set<HandedChild>().Find(1));
        Refused(() => context.Holders.Include(holder => holder.Handed).ToList());

        static void Refused(Func<object?> query)
        {
            var error = Assert.Throws<NotSupportedException>(() => query());
            Assert.True(error.Message.Contains("query filter of", StringComparison.Ordinal), error.Message);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AByteArrayInTheQueryFilterOfAnIncludedEntityIsComparedByContent(int tenant)
    {
        var directory = NewDirectory();
        using (var seed = new DetailContext(directory, tenant))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new Folder { Id = 1 },
                new OwnedFile { Id = 1, FolderId = 1, Owner = [1] },
                new OwnedFile { Id = 2, FolderId = 1, Owner = [2] },
                new HiddenFile { Id = 1, FolderId = 1, Owner = [1] },
                new HiddenFile { Id = 2, FolderId = 1, Owner = [2] });
            seed.SaveChanges();
        }

        using var context = new DetailContext(directory, tenant);
        var folder = context.Folders.AsNoTracking()
            .Include(row => row.Files)
            .Include(row => row.Hidden)
            .Single();

        Assert.Equal([tenant], folder.Files.Select(row => row.Id).ToArray());
        Assert.Equal([3 - tenant], folder.Hidden.Select(row => row.Id).ToArray());
    }

    private static DetailContext Related()
    {
        var directory = NewDirectory();
        using (var seed = new DetailContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new Parent { Id = 1, TenantId = 2 },
                new Holder { Id = 1 },
                new Child { Id = 1, ParentId = 1, HolderId = 1 },
                new NamedChild { Id = 1, ParentId = 1, HolderId = 1 },
                new HandedChild { Id = 1, ParentId = 1, HolderId = 1 });
            seed.SaveChanges();
        }

        return new DetailContext(directory);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "filter-detail-" + Guid.NewGuid().ToString("N"));

    private sealed class DetailContext(string directory, int tenant = 1) : DbContext
    {
        public int Tenant { get; } = tenant;

        public byte[] Owner { get; } = [(byte)tenant];

        public DbSet<Named> Named => Set<Named>();

        public DbSet<Holder> Holders => Set<Holder>();

        public DbSet<Child> Children => Set<Child>();

        public DbSet<Folder> Folders => Set<Folder>();

        private static bool Visible(HandedChild row) => row.Parent == null || row.Parent.TenantId == 1;

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Named>().HasIndex(row => row.Name);
            modelBuilder.Entity<Parent>();
            modelBuilder.Entity<Child>().HasQueryFilter(row => row.Parent == null || row.Parent.TenantId == Tenant);
            modelBuilder.Entity<OwnedFile>().HasQueryFilter(row => row.Owner == Owner);
            modelBuilder.Entity<HiddenFile>().HasQueryFilter(row => row.Owner != Owner);
            // A relationship is configured, not left to convention.
            modelBuilder.Entity<Folder>().HasMany(row => row.Files).WithOne().HasForeignKey(row => row.FolderId);
            modelBuilder.Entity<Folder>().HasMany(row => row.Hidden).WithOne().HasForeignKey(row => row.FolderId);
            modelBuilder.Entity<Holder>().HasMany(row => row.Children).WithOne().HasForeignKey(row => row.HolderId);
            modelBuilder.Entity<Child>().HasOne(row => row.Parent).WithMany().HasForeignKey(row => row.ParentId);
            modelBuilder.Entity<Holder>().HasMany(row => row.ByName).WithOne().HasForeignKey(row => row.HolderId);
            modelBuilder.Entity<Holder>().HasMany(row => row.Handed).WithOne().HasForeignKey(row => row.HolderId);
            modelBuilder.Entity<NamedChild>().HasOne(row => row.Parent).WithMany().HasForeignKey(row => row.ParentId);
            modelBuilder.Entity<HandedChild>().HasOne(row => row.Parent).WithMany().HasForeignKey(row => row.ParentId);
            modelBuilder.Entity<NamedChild>().HasQueryFilter(row => EF.Property<Parent>(row, "Parent") == null);
            modelBuilder.Entity<HandedChild>().HasQueryFilter(row => Visible(row));
            foreach (var type in modelBuilder.Model.GetEntityTypes())
                type.FindProperty("Id")!.ValueGenerated = ValueGenerated.Never;
        }
    }

    private sealed class Named
    {
        public int Id { get; set; }

        public string? Name { get; set; }
    }

    private sealed class Parent
    {
        public int Id { get; set; }

        public int TenantId { get; set; }
    }

    private sealed class Holder
    {
        public int Id { get; set; }

        public List<Child> Children { get; set; } = [];

        public List<NamedChild> ByName { get; set; } = [];

        public List<HandedChild> Handed { get; set; } = [];
    }

    private sealed class Child
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public int HolderId { get; set; }

        public Parent? Parent { get; set; }
    }

    private sealed class NamedChild
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public int HolderId { get; set; }

        public Parent? Parent { get; set; }
    }

    private sealed class HandedChild
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public int HolderId { get; set; }

        public Parent? Parent { get; set; }
    }

    private sealed class Folder
    {
        public int Id { get; set; }

        public List<OwnedFile> Files { get; set; } = [];

        public List<HiddenFile> Hidden { get; set; } = [];
    }

    private sealed class OwnedFile
    {
        public int Id { get; set; }

        public int FolderId { get; set; }

        public byte[] Owner { get; set; } = [];
    }

    private sealed class HiddenFile
    {
        public int Id { get; set; }

        public int FolderId { get; set; }

        public byte[] Owner { get; set; } = [];
    }
}
