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

    [Fact]
    public void AFilterThatReadsMoreThanStoredPropertiesIsRefused()
    {
        var name = "Parent";
        Refuses(row => EF.Property<Parent>(row, "Parent") == null, "'Parent'");
        Refuses(row => EF.Property<Parent>((object)row, "Parent") != null, "'Parent'");
        Refuses(row => EF.Property<Parent>(row, name) == null, "name");
        Refuses(row => HasNoParent(row), "whole record");
        Refuses(row => row.IsVisible(), "whole record");
        Refuses(row => row.Id > 0 && !HasNoParent(row), "whole record");
        Refuses(row => new[] { row }.Any(item => item.Parent == null), "whole record");
    }

    [Fact]
    public void AFilterThatReadsOnlyStoredPropertiesWorks()
    {
        Finds(row => EF.Property<int>(row, "ParentId") == 1, 1);
        Finds(row => EF.Property<int>(row, "ParentId") == 2, 0);
        Finds(row => row != null && row.ParentId == 1, 1);
        Finds(row => row is Child && IsOne(row.ParentId), 1);
        Finds(row => ((IHasParent)row).ParentId == 2, 0);
    }

    [Fact]
    public void AnEfPropertyOfAQueryThatIsNotStoredIsRefused()
    {
        using var context = new FilteredChildContext(SeededChild(), null);

        var error = Assert.Throws<NotSupportedException>(
            () => context.Children.Where(row => EF.Property<Parent>(row, "Parent") == null).ToList());
        Assert.Contains("'Parent'", error.Message, StringComparison.Ordinal);
        Assert.Single(context.Children.Where(row => EF.Property<int>(row, "ParentId") == 1).ToList());
    }

    private static bool HasNoParent(Child row) => row.Parent == null;

    private static bool IsOne(int value) => value == 1;

    private static void Refuses(System.Linq.Expressions.Expression<Func<Child, bool>> filter, string reason)
    {
        using var context = new FilteredChildContext(SeededChild(), filter);

        var error = Assert.Throws<NotSupportedException>(() => context.Children.ToList());
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => context.Children.Find(1));
        Assert.Throws<NotSupportedException>(() => context.Parents.Include(parent => parent.Children).ToList());
        Assert.Equal(1, context.Children.IgnoreQueryFilters().Count());
    }

    private static void Finds(System.Linq.Expressions.Expression<Func<Child, bool>> filter, int count)
    {
        using var context = new FilteredChildContext(SeededChild(), filter);

        Assert.Equal(count, context.Children.Count());
        Assert.Equal(count, context.Parents.AsNoTracking().Include(parent => parent.Children).Single().Children.Count);
    }

    private static string SeededChild()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "filter-child-" + Guid.NewGuid().ToString("N"));
        using var seed = new FilteredChildContext(directory, null);
        seed.Database.EnsureCreated();
        seed.AddRange(new Parent { Id = 1, TenantId = 2 }, new Child { Id = 1, ParentId = 1 });
        seed.SaveChanges();
        return directory;
    }

    // The model depends on the filter, so each context builds its own.
    private sealed class FilteredChildContext(
        string directory,
        System.Linq.Expressions.Expression<Func<Child, bool>>? filter) : DbContext
    {
        public DbSet<Child> Children => Set<Child>();

        public DbSet<Parent> Parents => Set<Parent>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.EnableServiceProviderCaching(false).UseJsonColdStoreDatabase(
                directory,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parent>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<Child>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<Parent>()
                .HasMany(row => row.Children)
                .WithOne(row => row.Parent)
                .HasForeignKey(row => row.ParentId);
            if (filter is not null)
                modelBuilder.Entity<Child>().HasQueryFilter(filter);
        }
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
            modelBuilder.Entity<Folder>().HasMany(row => row.Files).WithOne().HasForeignKey(row => row.FolderId);
            modelBuilder.Entity<Parent>()
                .HasMany(row => row.Children)
                .WithOne(row => row.Parent)
                .HasForeignKey(row => row.ParentId);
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

    private interface IHasParent
    {
        int ParentId { get; }
    }

    private sealed class Parent
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public List<Child> Children { get; set; } = [];
    }

    private sealed class Child : IHasParent
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public Parent? Parent { get; set; }

        public bool IsVisible() => Parent == null;
    }
}
