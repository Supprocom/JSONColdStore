using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// An Include over records the context tracks already: as in EF, loading writes nothing into their
// navigations, so what the app changed and has not saved stays, and fixup connects what is newly tracked.
public sealed class JsonColdStoreTrackedIncludeTests
{
    [Fact]
    public void AnOptionalShadowForeignKeyChangedInTheContextIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var loose = db.Loose.Single(item => item.Id == 1);
            db.Entry(loose).Property("BoxId").CurrentValue = 2;

            _ = db.Loose.Include(item => item.Box).Single(item => item.Id == 1);

            Assert.Equal(2, loose.Box?.Id);
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(2, after.Loose.Include(item => item.Box).Single(item => item.Id == 1).Box?.Id);
    }

    [Fact]
    public void ARequiredShadowForeignKeyChangedInTheContextIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var bound = db.Bound.Single(item => item.Id == 1);
            db.Entry(bound).Property("BoxId").CurrentValue = 2;

            _ = db.Bound.Include(item => item.Box).Single(item => item.Id == 1);

            Assert.Equal(2, bound.Box?.Id);
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(2, after.Bound.Include(item => item.Box).Single(item => item.Id == 1).Box?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReferenceOfARecordAddedInTheSameContextIsKept(bool required)
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var box = db.Boxes.Single(item => item.Id == 2);
            if (required)
                db.Add(new BoundItem { Id = 5, Box = box });
            else
                db.Add(new LooseItem { Id = 5, Box = box });
            db.SaveChanges();

            var loaded = required
                ? db.Bound.Include(item => item.Box).Single(item => item.Id == 5).Box
                : db.Loose.Include(item => item.Box).Single(item => item.Id == 5).Box;

            Assert.Same(box, loaded);
            Assert.False(db.ChangeTracker.HasChanges());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        var stored = required
            ? after.Bound.Include(item => item.Box).Single(item => item.Id == 5).Box
            : after.Loose.Include(item => item.Box).Single(item => item.Id == 5).Box;
        Assert.Equal(2, stored?.Id);
    }

    [Fact]
    public void AClrForeignKeyChangedInTheContextIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var child = db.Children.Single(item => item.Id == 1);
            child.BoxId = 2;

            _ = db.Children.Include(item => item.Box).Single(item => item.Id == 1);

            Assert.Equal(2, child.BoxId);
            Assert.Equal(2, child.Box?.Id);
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(2, after.Children.Single(item => item.Id == 1).BoxId);
    }

    [Fact]
    public void AReferenceToAPrincipalTheFilterRejectsIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var loose = db.Loose.IgnoreQueryFilters().Include(item => item.Box).Single(item => item.Id == 2);
            var hidden = loose.Box;
            Assert.NotNull(hidden);

            _ = db.Loose.Include(item => item.Box).Single(item => item.Id == 2);

            Assert.Same(hidden, loose.Box);
            Assert.False(db.ChangeTracker.HasChanges());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(
            3,
            after.Loose.IgnoreQueryFilters().Include(item => item.Box).Single(item => item.Id == 2).Box?.Id);
    }

    [Fact]
    public void AnAddedChildThatIsNotSavedStaysInTheCollection()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var box = db.Boxes.Include(item => item.Children).Single(item => item.Id == 1);
            box.Children.Add(new Child { Id = 3 });

            _ = db.Boxes.Include(item => item.Children).Single(item => item.Id == 1);

            Assert.Equal([1, 2, 3], box.Children.Select(child => child.Id).Order().ToArray());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(
            [1, 2, 3],
            after.Children.Where(child => child.BoxId == 1).AsEnumerable().Select(child => child.Id).Order().ToArray());
    }

    [Fact]
    public void ARemovedChildThatIsNotSavedStaysRemoved()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var box = db.Boxes.Include(item => item.Children).Single(item => item.Id == 1);
            box.Children.Remove(box.Children.Single(child => child.Id == 2));

            _ = db.Boxes.Include(item => item.Children).Single(item => item.Id == 1);

            Assert.Equal([1], box.Children.Select(child => child.Id).ToArray());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Null(after.Children.Single(child => child.Id == 2).BoxId);
    }

    [Fact]
    public void AReferenceChangedAndNotSavedIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var child = db.Children.Include(item => item.Box).Single(item => item.Id == 1);
            var other = db.Boxes.Single(item => item.Id == 2);
            child.Box = other;

            _ = db.Children.Include(item => item.Box).Single(item => item.Id == 1);

            Assert.Same(other, child.Box);
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(2, after.Children.Single(child => child.Id == 1).BoxId);
    }

    [Fact]
    public void ANewPrincipalDoesNotTakeBackAChildThatWasMoved()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var child = db.Children.Single(item => item.Id == 1);
            child.BoxId = 2;

            var box = db.Boxes.Include(item => item.Children).Single(item => item.Id == 1);

            Assert.Equal(2, child.BoxId);
            Assert.Equal([2], box.Children.Select(item => item.Id).ToArray());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(2, after.Children.Single(child => child.Id == 1).BoxId);
    }

    [Fact]
    public void RelatedRecordsNotTrackedBeforeAreConnected()
    {
        using var directory = Seeded();
        using var db = new TrackedDb(directory.Path);
        var box = db.Boxes.Single(item => item.Id == 1);

        _ = db.Boxes
            .Include(item => item.Children)
            .Include(item => item.Loose)
            .Include(item => item.Bound)
            .Single(item => item.Id == 1);

        Assert.Equal([1, 2], box.Children.Select(child => child.Id).Order().ToArray());
        Assert.Same(box, Assert.Single(box.Loose).Box);
        Assert.Same(box, Assert.Single(box.Bound).Box);
        Assert.All(box.Children, child => Assert.Same(box, child.Box));
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public void APrincipalNotTrackedBeforeIsConnected()
    {
        using var directory = Seeded();
        using var db = new TrackedDb(directory.Path);
        var loose = db.Loose.Single(item => item.Id == 1);
        var bound = db.Bound.Single(item => item.Id == 1);
        var child = db.Children.Single(item => item.Id == 1);

        _ = db.Loose.Include(item => item.Box).Single(item => item.Id == 1);
        _ = db.Bound.Include(item => item.Box).Single(item => item.Id == 1);
        _ = db.Children.Include(item => item.Box).Single(item => item.Id == 1);

        Assert.Equal(1, loose.Box?.Id);
        Assert.Same(loose.Box, bound.Box);
        Assert.Same(loose.Box, child.Box);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public void ManyToManyConnectsARecordTrackedBefore()
    {
        using var directory = Seeded();
        using var db = new TrackedDb(directory.Path);
        var post = db.Posts.Single(item => item.Id == 1);

        _ = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);

        var tag = Assert.Single(post.Tags);
        Assert.Equal(1, tag.Id);
        Assert.Same(post, Assert.Single(tag.Posts));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(0, db.SaveChanges());
    }

    [Fact]
    public void AnAddedManyToManyLinkThatIsNotSavedIsKept()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var post = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);
            post.Tags.Add(db.Tags.Single(item => item.Id == 2));

            _ = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);

            Assert.Equal([1, 2], post.Tags.Select(tag => tag.Id).Order().ToArray());
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Equal(
            [1, 2],
            after.Posts.Include(item => item.Tags).Single(item => item.Id == 1).Tags.Select(tag => tag.Id).Order().ToArray());
    }

    [Fact]
    public void ARemovedManyToManyLinkThatIsNotSavedStaysRemoved()
    {
        using var directory = Seeded();
        using (var db = new TrackedDb(directory.Path))
        {
            var post = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);
            post.Tags.Clear();

            _ = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);

            Assert.Empty(post.Tags);
            db.SaveChanges();
        }

        using var after = new TrackedDb(directory.Path);
        Assert.Empty(after.Posts.Include(item => item.Tags).Single(item => item.Id == 1).Tags);
    }

    // Box 3 is hidden by the filter. Loose 2 is in it. Post 1 has tag 1.
    private static TempDir Seeded()
    {
        var directory = new TempDir();
        using var db = new TrackedDb(directory.Path);
        db.Database.EnsureCreated();
        var one = new Box { Id = 1 };
        var hidden = new Box { Id = 3, Hidden = true };
        db.Boxes.AddRange(one, new Box { Id = 2 }, hidden);
        db.Loose.AddRange(new LooseItem { Id = 1, Box = one }, new LooseItem { Id = 2, Box = hidden });
        db.Bound.Add(new BoundItem { Id = 1, Box = one });
        db.Children.AddRange(new Child { Id = 1, BoxId = 1 }, new Child { Id = 2, BoxId = 1 });
        var post = new Post { Id = 1 };
        post.Tags.Add(new Tag { Id = 1 });
        db.Posts.Add(post);
        db.Tags.Add(new Tag { Id = 2 });
        db.SaveChanges();
        return directory;
    }

    private sealed class TrackedDb(string path) : DbContext
    {
        public DbSet<Box> Boxes => Set<Box>();

        public DbSet<LooseItem> Loose => Set<LooseItem>();

        public DbSet<BoundItem> Bound => Set<BoundItem>();

        public DbSet<Child> Children => Set<Child>();

        public DbSet<Post> Posts => Set<Post>();

        public DbSet<Tag> Tags => Set<Tag>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Box>(entity =>
            {
                entity.Property(box => box.Id).ValueGeneratedNever();
                entity.HasQueryFilter(box => !box.Hidden);
            });
            modelBuilder.Entity<LooseItem>(entity =>
            {
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.HasOne(item => item.Box).WithMany(box => box.Loose);
            });
            modelBuilder.Entity<BoundItem>(entity =>
            {
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.HasOne(item => item.Box).WithMany(box => box.Bound).IsRequired();
            });
            modelBuilder.Entity<Child>(entity =>
            {
                entity.Property(child => child.Id).ValueGeneratedNever();
                entity.HasOne(child => child.Box).WithMany(box => box.Children).HasForeignKey(child => child.BoxId);
            });
            modelBuilder.Entity<Post>().Property(post => post.Id).ValueGeneratedNever();
            modelBuilder.Entity<Tag>().Property(tag => tag.Id).ValueGeneratedNever();
        }
    }

    private sealed class Box
    {
        public int Id { get; set; }

        public bool Hidden { get; set; }

        public List<LooseItem> Loose { get; } = [];

        public List<BoundItem> Bound { get; } = [];

        public List<Child> Children { get; } = [];
    }

    private sealed class LooseItem
    {
        public int Id { get; set; }

        public Box? Box { get; set; }
    }

    private sealed class BoundItem
    {
        public int Id { get; set; }

        public Box? Box { get; set; }
    }

    private sealed class Child
    {
        public int Id { get; set; }

        public int? BoxId { get; set; }

        public Box? Box { get; set; }
    }

    private sealed class Post
    {
        public int Id { get; set; }

        public List<Tag> Tags { get; } = [];
    }

    private sealed class Tag
    {
        public int Id { get; set; }

        public List<Post> Posts { get; } = [];
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-tracked-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
