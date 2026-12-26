using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreNewIndexScanTests
{
    [Fact]
    public void AQueryOnTheNewIndexedPropertyNeedsTheIndexToBeBuilt()
    {
        var root = SeedWithoutIndexes();

        using (var reader = Open<IndexedContext>(root))
        {
            var notBuilt = Assert.Throws<NotSupportedException>(
                () => reader.Items.Where(i => i.Tag == "a").ToList());
            Assert.Contains("isn't built yet", notBuilt.Message);
        }

        using (var writer = Open<IndexedContext>(root))
            writer.Database.EnsureCreated();

        using var context = Open<IndexedContext>(root);

        Assert.Equal([1, 3], context.Items.Where(i => i.Tag == "a").Select(i => i.Id).ToArray().Order());
    }

    [Fact]
    public void BeforeTheFirstSaveAQueryOnAnotherPropertyStillNeedsAnExplicitScan()
    {
        var root = SeedWithoutIndexes();

        using var context = Open<IndexedContext>(root);

        var exception = Assert.Throws<NotSupportedException>(() => context.Items.Where(i => i.Text == "x").ToList());
        Assert.Contains("full scan", exception.Message);
    }

    [Fact]
    public void AQueryOnBothPropertiesNeedsTheIndexToBeBuilt()
    {
        var root = SeedWithoutIndexes();

        using (var reader = Open<IndexedContext>(root))
        {
            var notBuilt = Assert.Throws<NotSupportedException>(
                () => reader.Items.Where(i => i.Tag == "a" && i.Text == "y").ToList());
            Assert.Contains("isn't built yet", notBuilt.Message);
        }

        using (var writer = Open<IndexedContext>(root))
            writer.Database.EnsureCreated();

        using var context = Open<IndexedContext>(root);

        Assert.Equal([3], context.Items.Where(i => i.Tag == "a" && i.Text == "y").Select(i => i.Id).ToArray());
    }

    [Fact]
    public void ARangeOnTheNewIndexedNumberNeedsTheIndexAndAnUnindexedFilterAScan()
    {
        var root = SeedWithoutIndexes();

        using (var reader = Open<IndexedContext>(root))
        {
            var notBuilt = Assert.Throws<NotSupportedException>(
                () => reader.Items.Where(i => i.Number >= 2).ToList());
            Assert.Contains("isn't built yet", notBuilt.Message);
        }

        using (var writer = Open<IndexedContext>(root))
            writer.Database.EnsureCreated();

        using var context = Open<IndexedContext>(root);

        Assert.Equal([2, 3], context.Items.Where(i => i.Number >= 2).Select(i => i.Id).ToArray().Order());
        var exception = Assert.Throws<NotSupportedException>(
            () => context.Items.Where(i => i.Text == "x").OrderBy(i => i.Tag).ToList());
        Assert.Contains("full scan", exception.Message);
    }

    [Fact]
    public void AfterTheFirstSaveTheSameThreeQueriesGiveTheSameAnswers()
    {
        var root = SeedWithoutIndexes();
        using (var writer = Open<IndexedContext>(root))
        {
            writer.Items.Add(new Item { Id = 4, Tag = "a", Text = "y", Number = 4 });
            writer.SaveChanges();
        }

        using var context = Open<IndexedContext>(root);

        Assert.Equal([1, 3, 4], context.Items.Where(i => i.Tag == "a").Select(i => i.Id).ToArray().Order());
        Assert.Equal([3, 4], context.Items.Where(i => i.Tag == "a" && i.Text == "y").Select(i => i.Id).ToArray().Order());
        var exception = Assert.Throws<NotSupportedException>(() => context.Items.Where(i => i.Text == "x").ToList());
        Assert.Contains("full scan", exception.Message);
    }

    private static string SeedWithoutIndexes()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-newindexscan-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var context = Open<PlainContext>(root);
        context.Database.EnsureCreated();
        context.Items.AddRange(
            new Item { Id = 1, Tag = "a", Text = "x", Number = 1 },
            new Item { Id = 2, Tag = "b", Text = "y", Number = 2 },
            new Item { Id = 3, Tag = "a", Text = "y", Number = 3 });
        context.SaveChanges();
        return root;
    }

    private static TContext Open<TContext>(string root)
        where TContext : ItemContext
    {
        var builder = new DbContextOptionsBuilder<TContext>();
        builder.UseJsonColdStoreDatabase(root, store => store.UseFsyncOnWrite(false));
        return (TContext)Activator.CreateInstance(typeof(TContext), builder.Options)!;
    }

    private abstract class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected abstract void Configure(EntityTypeBuilder<Item> item);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(item =>
            {
                item.HasKey(value => value.Id);
                item.Property(value => value.Id).ValueGeneratedNever();
                Configure(item);
            });
        }
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : ItemContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Item> item)
        {
        }
    }

    private sealed class IndexedContext(DbContextOptions<IndexedContext> options) : ItemContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Item> item)
        {
            item.HasIndex(value => value.Tag);
            item.HasIndex(value => value.Number);
        }
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Tag { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public int Number { get; set; }
    }
}
