using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A query filter on the join record of a many-to-many navigation leaves its rows out of an Include.
public sealed class JsonColdStoreJoinFilterTests
{
    [Fact]
    public void TheFilterOfAJoinClassIsApplied()
    {
        using var directory = Seeded();
        using var db = new JoinDb(directory.Path);

        var post = db.Posts.Include(item => item.Tags).Single(item => item.Id == 1);

        Assert.Equal([1], post.Tags.Select(tag => tag.Id).ToArray());
    }

    [Fact]
    public void TheFilterOfASharedTypeJoinIsApplied()
    {
        using var directory = Seeded();
        using var db = new JoinDb(directory.Path);

        var post = db.Posts.Include(item => item.Stickers).Single(item => item.Id == 1);

        Assert.Equal([1], post.Stickers.Select(sticker => sticker.Id).ToArray());
    }

    [Fact]
    public void IgnoredFiltersShowEveryJoinRow()
    {
        using var directory = Seeded();
        using var db = new JoinDb(directory.Path);

        var post = db.Posts
            .IgnoreQueryFilters()
            .Include(item => item.Tags)
            .Include(item => item.Stickers)
            .Single(item => item.Id == 1);

        Assert.Equal([1, 2, 3], post.Tags.Select(tag => tag.Id).Order().ToArray());
        Assert.Equal([1, 2], post.Stickers.Select(sticker => sticker.Id).Order().ToArray());
    }

    [Fact]
    public void AFilterOverRelatedRecordsSeesOnlyTheRowsTheJoinFilterLeaves()
    {
        using var directory = Seeded();
        using var db = new JoinDb(directory.Path);

        Assert.Single(db.Posts.Where(post => post.Tags.Any(tag => tag.Id == 1)).ToList());
        Assert.Empty(db.Posts.Where(post => post.Tags.Any(tag => tag.Id == 2)).ToList());
        Assert.Single(db.Posts.Where(post => post.Stickers.Any(sticker => sticker.Id == 1)).ToList());
        Assert.Empty(db.Posts.Where(post => post.Stickers.Any(sticker => sticker.Id == 2)).ToList());
    }

    // Post 1 has two tags and two stickers; the join row of the second one of each is hidden.
    // It has a third tag that is retired, which the filter of the tag's join class reads from the tag.
    private static TempDir Seeded()
    {
        var directory = new TempDir();
        using var db = new JoinDb(directory.Path);
        db.Database.EnsureCreated();
        db.Posts.Add(new Post { Id = 1 });
        db.Tags.AddRange(new Tag { Id = 1 }, new Tag { Id = 2 }, new Tag { Id = 3, Retired = true });
        db.Stickers.AddRange(new Sticker { Id = 1 }, new Sticker { Id = 2 });
        db.Set<TagLink>().AddRange(
            new TagLink { PostId = 1, TagId = 1 },
            new TagLink { PostId = 1, TagId = 2, Hidden = true },
            new TagLink { PostId = 1, TagId = 3 });
        db.Set<Dictionary<string, object>>("StickerLink").AddRange(
            new Dictionary<string, object> { ["PostId"] = 1, ["StickerId"] = 1, ["Hidden"] = false },
            new Dictionary<string, object> { ["PostId"] = 1, ["StickerId"] = 2, ["Hidden"] = true });
        db.SaveChanges();
        return directory;
    }

    private sealed class JoinDb(string path) : DbContext
    {
        public DbSet<Post> Posts => Set<Post>();

        public DbSet<Tag> Tags => Set<Tag>();

        public DbSet<Sticker> Stickers => Set<Sticker>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Tag>().Property(tag => tag.Id).ValueGeneratedNever();
            modelBuilder.Entity<Sticker>().Property(sticker => sticker.Id).ValueGeneratedNever();
            modelBuilder.Entity<Post>(entity =>
            {
                entity.Property(post => post.Id).ValueGeneratedNever();
                entity.HasMany(post => post.Tags)
                    .WithMany()
                    .UsingEntity<TagLink>(
                        right => right.HasOne(link => link.Tag).WithMany().HasForeignKey(link => link.TagId),
                        left => left.HasOne<Post>().WithMany().HasForeignKey(link => link.PostId),
                        join =>
                        {
                            join.HasKey(link => new { link.PostId, link.TagId });
                            join.HasQueryFilter(link => !link.Hidden && !link.Tag!.Retired);
                        });
                entity.HasMany(post => post.Stickers)
                    .WithMany()
                    .UsingEntity<Dictionary<string, object>>(
                        "StickerLink",
                        right => right.HasOne<Sticker>().WithMany().HasForeignKey("StickerId"),
                        left => left.HasOne<Post>().WithMany().HasForeignKey("PostId"),
                        join =>
                        {
                            join.IndexerProperty<int>("PostId");
                            join.IndexerProperty<int>("StickerId");
                            join.IndexerProperty<bool>("Hidden");
                            join.HasKey("PostId", "StickerId");
                            join.HasQueryFilter(link => !(bool)link["Hidden"]);
                        });
            });
        }
    }

    private sealed class Post
    {
        public int Id { get; set; }

        public List<Tag> Tags { get; } = [];

        public List<Sticker> Stickers { get; } = [];
    }

    private sealed class Tag
    {
        public int Id { get; set; }

        public bool Retired { get; set; }
    }

    private sealed class Sticker
    {
        public int Id { get; set; }
    }

    private sealed class TagLink
    {
        public int PostId { get; set; }

        public int TagId { get; set; }

        public bool Hidden { get; set; }

        public Tag? Tag { get; set; }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-join-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
