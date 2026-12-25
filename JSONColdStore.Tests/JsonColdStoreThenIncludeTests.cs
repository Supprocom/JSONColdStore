using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Include paths that start the same way load their shared steps once.</summary>
public sealed class JsonColdStoreThenIncludeTests
{
    [Fact]
    public async Task TwoThenIncludesUnderOneNavigationBothStayLoaded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-then-include-tests", Guid.NewGuid().ToString("N"));
        await using (var context = new BlogContext(directory))
        {
            context.Add(new Blog
            {
                Id = 1,
                Posts = [new Post { Id = 1, Comments = [new Comment { Id = 1 }], Likes = [new Like { Id = 1 }] }],
            });
            await context.SaveChangesAsync();
        }

        await using var reader = new BlogContext(directory);
        var blog = await reader.Set<Blog>()
            .Include(b => b.Posts).ThenInclude(p => p.Comments)
            .Include(b => b.Posts).ThenInclude(p => p.Likes)
            .AsNoTracking()
            .SingleAsync(b => b.Id == 1);

        var post = Assert.Single(blog.Posts);
        Assert.Single(post.Comments);
        Assert.Single(post.Likes);
    }

    private sealed class BlogContext(string directory) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder model)
        {
            // This version has no generator for int keys; the test sets them itself.
            model.Entity<Blog>().Property(e => e.Id).ValueGeneratedNever();
            model.Entity<Post>().Property(e => e.Id).ValueGeneratedNever();
            model.Entity<Comment>().Property(e => e.Id).ValueGeneratedNever();
            model.Entity<Like>().Property(e => e.Id).ValueGeneratedNever();
            model.Entity<Blog>().HasMany(e => e.Posts).WithOne().HasForeignKey(e => e.BlogId);
            model.Entity<Post>().HasMany(e => e.Comments).WithOne().HasForeignKey(e => e.PostId);
            model.Entity<Post>().HasMany(e => e.Likes).WithOne().HasForeignKey(e => e.PostId);
        }
    }

    public sealed class Blog
    {
        public int Id { get; set; }

        public List<Post> Posts { get; set; } = [];
    }

    public sealed class Post
    {
        public int Id { get; set; }

        public int BlogId { get; set; }

        public List<Comment> Comments { get; set; } = [];

        public List<Like> Likes { get; set; } = [];
    }

    public sealed class Comment
    {
        public int Id { get; set; }

        public int PostId { get; set; }
    }

    public sealed class Like
    {
        public int Id { get; set; }

        public int PostId { get; set; }
    }
}
