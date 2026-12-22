using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Tests;

// Every key gets its own file: keys that shared a name are both stored and found.
public sealed class JsonColdStoreExactKeyTests
{
    public class Reading
    {
        public DateTime Id { get; set; }

        public string Text { get; set; } = "";
    }

    public class Price
    {
        public decimal Id { get; set; }

        public string Text { get; set; } = "";
    }

    public class Named
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }

    public class Post
    {
        public string Id { get; set; } = "";

        public List<Tag> Tags { get; } = [];
    }

    public class Tag
    {
        public string Id { get; set; } = "";

        public List<Post> Posts { get; } = [];
    }

    public class PostTag
    {
        public string PostId { get; set; } = "";

        public string TagId { get; set; } = "";
    }

    private sealed class TagDb(DbContextOptions<TagDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var anyCase = new ValueComparer<string>(
                (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
                value => StringComparer.OrdinalIgnoreCase.GetHashCode(value),
                value => value);
            modelBuilder.Entity<Post>().Property(e => e.Id).Metadata.SetValueComparer(anyCase);
            modelBuilder.Entity<Tag>().Property(e => e.Id).Metadata.SetValueComparer(anyCase);
            modelBuilder.Entity<Post>().HasMany(e => e.Tags).WithMany(e => e.Posts).UsingEntity<PostTag>();
            modelBuilder.Entity<PostTag>().Property(e => e.PostId).Metadata.SetValueComparer(anyCase);
            modelBuilder.Entity<PostTag>().Property(e => e.TagId).Metadata.SetValueComparer(anyCase);
        }
    }

    [Fact]
    public async Task ManyToManyIncludeMatchesAnotherSpellingOfTheKeyUnderAnOwnComparer()
    {
        var options = new DbContextOptionsBuilder<TagDb>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-exact-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using (var context = new TagDb(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new Post { Id = "P1" });
            context.Add(new Tag { Id = "Red" });
            await context.SaveChangesAsync();
        }

        await using (var context = new TagDb(options))
        {
            context.Add(new PostTag { PostId = "p1", TagId = "RED" });
            await context.SaveChangesAsync();
        }

        await using (var context = new TagDb(options))
        {
            var post = Assert.Single(context.Set<Post>().Include(e => e.Tags).AsNoTracking().ToList());
            Assert.Equal("Red", Assert.Single(post.Tags).Id);
            var tag = Assert.Single(context.Set<Tag>().Include(e => e.Posts).AsNoTracking().ToList());
            Assert.Equal("P1", Assert.Single(tag.Posts).Id);
        }
    }

    [Fact]
    public void AnExactNameGivesItsTextBack()
    {
        foreach (var text in new[] { "7", "12\u001Fäö", new string('1', 100) })
        {
            var id = JSONColdStore.Storage.JsonColdStoreNameEncoder.CreateExactId(text);
            Assert.True(JSONColdStore.Storage.JsonColdStoreNameEncoder.TryDecodeExactText(id, out var read));
            Assert.Equal(text, read);
        }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Reading>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Price>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Named>();
        }
    }

    private static async Task<DbContextOptions<Db>> Store()
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-exact-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using var context = new Db(options);
        await context.Database.EnsureCreatedAsync();
        return options;
    }

    private static readonly DateTime Whole = new(2026, 1, 1, 15, 30, 10);
    private static readonly DateTime Half = Whole.AddMilliseconds(500);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TwoKeysWithinOneSecondAreBothStoredAndFound(bool oneSave, bool wholeFirst)
    {
        var options = await Store();
        var (first, second) = wholeFirst ? (Whole, Half) : (Half, Whole);
        await using (var context = new Db(options))
        {
            context.Add(new Reading { Id = first, Text = "first" });
            if (!oneSave)
                await context.SaveChangesAsync();
            context.Add(new Reading { Id = second, Text = "second" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(options))
        {
            Assert.Equal("first", (await context.Set<Reading>().FindAsync(first))!.Text);
            Assert.Equal("second", (await context.Set<Reading>().FindAsync(second))!.Text);
            Assert.Equal(2, context.Set<Reading>().ToList().Count);
        }
    }

    [Fact]
    public async Task OnlyAStoreWithAnExactNameGetsTheFormatThatOlderVersionsRefuse()
    {
        var options = await Store();
        var directory = options.Extensions.OfType<JSONColdStore.Infrastructure.JsonColdStoreOptionsExtension>()
            .Single().Options.DatabaseDirectory;
        int Format() => System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "_store.json")))
            .RootElement.GetProperty("formatVersion").GetInt32();

        await using var context = new Db(options);
        context.Add(new Reading { Id = Whole });
        await context.SaveChangesAsync();
        Assert.Equal(1, Format());
        context.Add(new Reading { Id = Half });
        await context.SaveChangesAsync();
        Assert.Equal(2, Format());
    }

    [Fact]
    public async Task ANameThatBecomesFreeAgainDoesNotHideTheRecordUnderTheExactName()
    {
        var options = await Store();
        await using (var context = new Db(options))
        {
            context.Add(new Reading { Id = Half, Text = "half" });
            await context.SaveChangesAsync();
            context.Add(new Reading { Id = Whole, Text = "whole" });
            await context.SaveChangesAsync();
            context.Remove(context.Set<Reading>().Find(Half)!);
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(options))
            Assert.Equal("whole", (await context.Set<Reading>().FindAsync(Whole))!.Text);

        await using (var context = new Db(options))
        {
            context.Add(new Reading { Id = Whole });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task AnEqualKeyInAnotherSpellingIsTheSameRecord()
    {
        var options = await Store();
        await using (var context = new Db(options))
        {
            context.Add(new Price { Id = 1.00m, Text = "a" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(options))
            Assert.Equal("a", (await context.Set<Price>().FindAsync(1.0m))!.Text);

        await using (var context = new Db(options))
        {
            context.Add(new Price { Id = 1m });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task AKeyLongerThanAFileNameIsStored()
    {
        var options = await Store();
        var key = new string('k', 1000);
        await using (var context = new Db(options))
        {
            context.Add(new Named { Id = key, Text = "long" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(options))
        {
            Assert.Equal("long", (await context.Set<Named>().FindAsync(key))!.Text);
            context.Remove(context.Set<Named>().Find(key)!);
            await context.SaveChangesAsync();
            Assert.Empty(context.Set<Named>().AsNoTracking().ToList());
        }
    }
}
