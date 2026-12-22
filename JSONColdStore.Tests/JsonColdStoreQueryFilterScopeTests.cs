using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Query filters outside plain reads: ExecuteUpdate, ExecuteDelete, shadow properties, byte[] and lists in the
// filter, and a filter that can't be answered from the record itself.
public sealed class JsonColdStoreQueryFilterScopeTests
{
    [Fact]
    public void ExecuteUpdateLeavesTheRowsOfOthersAlone()
    {
        var directory = Seeded();
        using (var one = new ScopeContext(directory, 1))
        {
            Assert.Equal(0, one.Notes.Where(note => note.Id == 3).ExecuteUpdate(update => update.SetProperty(note => note.Text, "changed")));
            Assert.Equal(2, one.Notes.Where(note => note.Id > 0).ExecuteUpdate(update => update.SetProperty(note => note.Text, "changed")));
        }

        using var all = new ScopeContext(directory, 1);
        Assert.Equal(
            ["changed", "changed", "three"],
            all.Notes.IgnoreQueryFilters().OrderBy(note => note.Id).Select(note => note.Text).ToArray());
    }

    [Fact]
    public void ExecuteDeleteDeletesNothingOfOthers()
    {
        var directory = Seeded();
        using (var one = new ScopeContext(directory, 1))
            Assert.Throws<NotSupportedException>(() => one.Notes.Where(note => note.Id > 0).ExecuteDelete());

        using var all = new ScopeContext(directory, 1);
        Assert.Equal(3, all.Notes.IgnoreQueryFilters().Count());
    }

    [Fact]
    public async Task FindReadsOnlyOwnRows()
    {
        using var one = new ScopeContext(Seeded(), 1);

        Assert.Equal("one", (await one.Notes.FindAsync(1))!.Text);
        Assert.Null(await one.Notes.FindAsync(3));
        Assert.Null(one.Notes.Find(3));
    }

    [Fact]
    public void AShadowPropertyInAFilterIsRead()
    {
        var directory = Seeded();
        using var one = new ScopeContext(directory, 1);
        using var two = new ScopeContext(directory, 2);

        Assert.Equal([1], one.Shadows.Select(row => row.Id).ToArray());
        Assert.Equal([2], two.Shadows.Select(row => row.Id).ToArray());
        Assert.Null(two.Shadows.Find(1));
    }

    [Fact]
    public void AByteArrayInAFilterIsComparedByContentAlsoInAnInclude()
    {
        var directory = Seeded();
        using var one = new ScopeContext(directory, 1);
        using var two = new ScopeContext(directory, 2);

        Assert.Equal([1], one.Files.Select(row => row.Id).ToArray());
        Assert.Equal([2], two.Files.Select(row => row.Id).ToArray());
        Assert.Equal([1], one.Folders.Include(folder => folder.Files).Single().Files.Select(row => row.Id).ToArray());
        Assert.Equal([2], two.Folders.Include(folder => folder.Files).Single().Files.Select(row => row.Id).ToArray());
    }

    [Fact]
    public void AListOfTheContextInAFilterIsRead()
    {
        var directory = Seeded();
        using var one = new ScopeContext(directory, 1);
        using var two = new ScopeContext(directory, 2);

        Assert.Equal([1], one.Shared.Select(row => row.Id).ToArray());
        Assert.Equal([1, 2], two.Shared.OrderBy(row => row.Id).Select(row => row.Id).ToArray());
    }

    [Fact]
    public void AFilterOverTwoPropertiesOfTheSameRowWorks()
    {
        using var one = new ScopeContext(Seeded(), 1);

        Assert.Equal([2], one.Pairs.Select(row => row.Id).ToArray());
    }

    [Fact]
    public void AFilterThatReadsARelatedRecordIsRefused()
    {
        using var one = new ScopeContext(Seeded(), 1);

        var error = Assert.Throws<NotSupportedException>(() => one.Children.ToList());
        Assert.Contains(nameof(Child.Parent), error.Message, StringComparison.Ordinal);
        Assert.Equal(1, one.Children.IgnoreQueryFilters().Count());
    }

    private static string Seeded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "filter-scope-" + Guid.NewGuid().ToString("N"));
        using var seed = new ScopeContext(directory, 1);
        seed.Database.EnsureCreated();
        seed.AddRange(
            new Note { Id = 1, TenantId = 1, Text = "one" },
            new Note { Id = 2, TenantId = 1, Text = "two" },
            new Note { Id = 3, TenantId = 2, Text = "three" },
            new Folder { Id = 1 },
            new OwnedFile { Id = 1, FolderId = 1, Owner = [1] },
            new OwnedFile { Id = 2, FolderId = 1, Owner = [2] },
            new SharedRow { Id = 1, TenantId = 1 },
            new SharedRow { Id = 2, TenantId = 2 },
            new Pair { Id = 1, OwnerId = 1, ReaderId = 2 },
            new Pair { Id = 2, OwnerId = 5, ReaderId = 5 },
            new Parent { Id = 1, TenantId = 2 },
            new Child { Id = 1, ParentId = 1 });
        for (var id = 1; id <= 2; id++)
        {
            var row = new ShadowRow { Id = id };
            seed.Add(row);
            seed.Entry(row).Property<int>("TenantId").CurrentValue = id;
        }

        seed.SaveChanges();
        return directory;
    }

    private sealed class ScopeContext(string directory, int tenant) : DbContext
    {
        public int Tenant { get; } = tenant;

        public byte[] Owner { get; } = [(byte)tenant];

        public int[] Tenants { get; } = Enumerable.Range(1, tenant).ToArray();

        public DbSet<Note> Notes => Set<Note>();

        public DbSet<ShadowRow> Shadows => Set<ShadowRow>();

        public DbSet<Folder> Folders => Set<Folder>();

        public DbSet<OwnedFile> Files => Set<OwnedFile>();

        public DbSet<SharedRow> Shared => Set<SharedRow>();

        public DbSet<Pair> Pairs => Set<Pair>();

        public DbSet<Child> Children => Set<Child>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().HasQueryFilter(note => note.TenantId == Tenant);
            modelBuilder.Entity<ShadowRow>().Property<int>("TenantId");
            modelBuilder.Entity<ShadowRow>().HasIndex("TenantId");
            modelBuilder.Entity<ShadowRow>().HasQueryFilter(row => EF.Property<int>(row, "TenantId") == Tenant);
            modelBuilder.Entity<OwnedFile>().HasQueryFilter(row => row.Owner == Owner);
            modelBuilder.Entity<SharedRow>().HasQueryFilter(row => Tenants.Contains(row.TenantId));
            modelBuilder.Entity<Pair>().HasQueryFilter(row => row.OwnerId == row.ReaderId);
            modelBuilder.Entity<Child>().HasQueryFilter(row => row.Parent == null || row.Parent.TenantId == Tenant);
            foreach (var type in modelBuilder.Model.GetEntityTypes())
                type.FindProperty("Id")!.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
        }
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class ShadowRow
    {
        public int Id { get; set; }
    }

    private sealed class Folder
    {
        public int Id { get; set; }

        public List<OwnedFile> Files { get; set; } = [];
    }

    private sealed class OwnedFile
    {
        public int Id { get; set; }

        public int FolderId { get; set; }

        public byte[] Owner { get; set; } = [];
    }

    private sealed class SharedRow
    {
        public int Id { get; set; }

        public int TenantId { get; set; }
    }

    private sealed class Pair
    {
        public int Id { get; set; }

        public int OwnerId { get; set; }

        public int ReaderId { get; set; }
    }

    private sealed class Parent
    {
        public int Id { get; set; }

        public int TenantId { get; set; }
    }

    private sealed class Child
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public Parent? Parent { get; set; }
    }
}
