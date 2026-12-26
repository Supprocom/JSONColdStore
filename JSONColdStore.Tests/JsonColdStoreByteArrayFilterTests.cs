using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JSONColdStore.Tests;

// A byte[] is equal to another when its content is, as in EF Core's own providers. Before this,
// a filter on one matched every row, and ExecuteUpdate rewrote them all.
public sealed class JsonColdStoreByteArrayFilterTests
{
    public static TheoryData<bool> IndexModes => new() { false, true };

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void EqualityMatchesOnlyTheRowWithTheSameContent(bool indexed)
    {
        using var context = Seeded(indexed);
        var wanted = new byte[] { 2 };
        var missing = new byte[] { 9 };

        Assert.Equal([2], context.Blobs.Where(blob => blob.Data == wanted).Select(blob => blob.Id).ToArray());
        Assert.Equal(1, context.Blobs.Count(blob => blob.Data == wanted));
        Assert.Equal(0, context.Blobs.Count(blob => blob.Data == missing));
        Assert.Equal(3, context.Blobs.Count(blob => blob.Data != wanted));
        Assert.Equal(4, context.Blobs.Count(blob => blob.Data != missing));
        Assert.Equal([2], context.Blobs.Where(blob => wanted == blob.Data).Select(blob => blob.Id).ToArray());
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void NullOnEitherSideIsOnlyEqualToNull(bool indexed)
    {
        using var context = Seeded(indexed);
        byte[]? none = null;

        Assert.Equal([4], context.Blobs.Where(blob => blob.Data == null).Select(blob => blob.Id).ToArray());
        Assert.Equal([4], context.Blobs.Where(blob => blob.Data == none).Select(blob => blob.Id).ToArray());
        Assert.Equal(3, context.Blobs.Count(blob => blob.Data != null));
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void ContainsOverAListComparesContent(bool indexed)
    {
        using var context = Seeded(indexed);
        List<byte[]> list = [new byte[] { 1 }, new byte[] { 3 }];
        byte[][] array = [new byte[] { 3 }];
        HashSet<byte[]> set = [new byte[] { 2 }];

        Assert.Equal([1, 3], context.Blobs.Where(blob => list.Contains(blob.Data!)).OrderBy(blob => blob.Id).Select(blob => blob.Id).ToArray());
        Assert.Equal([3], context.Blobs.Where(blob => array.Contains(blob.Data!)).Select(blob => blob.Id).ToArray());
        Assert.Equal([2], context.Blobs.Where(blob => set.Contains(blob.Data!)).Select(blob => blob.Id).ToArray());
        Assert.Equal(0, context.Blobs.Count(blob => new List<byte[]>().Contains(blob.Data!)));
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void ExecuteUpdateChangesOnlyTheRowWithTheSameContent(bool indexed)
    {
        using var context = Seeded(indexed);
        var wanted = new byte[] { 2 };

        var changed = context.Blobs
            .Where(blob => blob.Data == wanted)
            .ExecuteUpdate(update => update.SetProperty(blob => blob.Name, "changed"));

        Assert.Equal(1, changed);
        using var reader = Open(context.Directory, indexed);
        Assert.Equal([2], reader.Blobs.Where(blob => blob.Name == "changed").Select(blob => blob.Id).ToArray());
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void ALoginByTokenHashFindsNobodyOrExactlyOneUser(bool indexed)
    {
        using var context = Seeded(indexed);
        var nobody = new byte[] { 7, 7, 7 };
        var userTwo = new byte[] { 2 };

        Assert.False(context.Blobs.Any(blob => blob.Data == nobody));
        Assert.Null(context.Blobs.FirstOrDefault(blob => blob.Data == nobody));
        Assert.Null(context.Blobs.SingleOrDefault(blob => blob.Data == nobody));
        Assert.True(context.Blobs.Any(blob => blob.Data == userTwo));
        Assert.Equal(2, context.Blobs.Single(blob => blob.Data == userTwo).Id);
        Assert.Equal(2, context.Blobs.FirstOrDefault(blob => blob.Data == userTwo)!.Id);
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void SequenceEqualAndEqualsCompareContent(bool indexed)
    {
        using var context = Seeded(indexed);
        var wanted = new byte[] { 2 };
        var missing = new byte[] { 9 };

        Assert.Equal([2], context.Blobs.Where(blob => Enumerable.SequenceEqual(blob.Data!, wanted)).Select(blob => blob.Id).ToArray());
        Assert.Equal(0, context.Blobs.Count(blob => Enumerable.SequenceEqual(blob.Data!, missing)));
        Assert.Equal([2], context.Blobs.Where(blob => blob.Data!.SequenceEqual(wanted)).Select(blob => blob.Id).ToArray());
        Assert.Equal(0, context.Blobs.Count(blob => blob.Data!.SequenceEqual(missing)));
        Assert.Equal([2], context.Blobs.Where(blob => blob.Data!.Equals(wanted)).Select(blob => blob.Id).ToArray());
        Assert.Equal([2], context.Blobs.Where(blob => Equals(blob.Data, wanted)).Select(blob => blob.Id).ToArray());
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void NegatedContainsOverAnArrayAListAndASetComparesContent(bool indexed)
    {
        using var context = Seeded(indexed);
        byte[][] array = [[1], [2]];
        List<byte[]> list = [[1], [2]];
        HashSet<byte[]> set = [[1], [2]];

        Assert.Equal([1, 2], context.Blobs.Where(blob => array.Contains(blob.Data!)).OrderBy(blob => blob.Id).Select(blob => blob.Id).ToArray());
        Assert.Equal([3, 4], context.Blobs.Where(blob => !array.Contains(blob.Data!)).OrderBy(blob => blob.Id).Select(blob => blob.Id).ToArray());
        Assert.Equal([3, 4], context.Blobs.Where(blob => !list.Contains(blob.Data!)).OrderBy(blob => blob.Id).Select(blob => blob.Id).ToArray());
        Assert.Equal([3, 4], context.Blobs.Where(blob => !set.Contains(blob.Data!)).OrderBy(blob => blob.Id).Select(blob => blob.Id).ToArray());
    }

    [Fact]
    public void ContainsOverAByteArrayKeyComparesContent()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "jsoncoldstore-tests",
            "bytes-" + Guid.NewGuid().ToString("N"));
        using (var seed = new KeyedContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Add(new Keyed { Data = [1] });
            seed.SaveChanges();
        }

        using var context = new KeyedContext(directory);
        byte[][] array = [[1], [2]];
        List<byte[]> list = [[1], [2]];
        HashSet<byte[]> set = [[1], [2]];
        byte[][] other = [[2]];

        Assert.Equal(1, context.Rows.Count(row => array.Contains(row.Data)));
        Assert.Equal(1, context.Rows.Count(row => list.Contains(row.Data)));
        Assert.Equal(1, context.Rows.Count(row => set.Contains(row.Data)));
        Assert.Equal(0, context.Rows.Count(row => !array.Contains(row.Data)));
        Assert.Equal(0, context.Rows.Count(row => !list.Contains(row.Data)));
        Assert.Equal(0, context.Rows.Count(row => !set.Contains(row.Data)));
        Assert.Equal(0, context.Rows.Count(row => other.Contains(row.Data)));
        Assert.Equal(1, context.Rows.Count(row => !other.Contains(row.Data)));
    }

    private static BlobContext Seeded(bool indexed)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "jsoncoldstore-tests",
            "bytes-" + Guid.NewGuid().ToString("N"));
        using (var seed = Open(directory, indexed))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new Blob { Id = 1, Data = [1] },
                new Blob { Id = 2, Data = [2] },
                new Blob { Id = 3, Data = [3] },
                new Blob { Id = 4, Data = null });
            seed.SaveChanges();
        }

        return Open(directory, indexed);
    }

    private static BlobContext Open(string directory, bool indexed) => new(directory, indexed);

    private sealed class Blob
    {
        public int Id { get; set; }

        public byte[]? Data { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class Keyed
    {
        public byte[] Data { get; set; } = [];
    }

    private sealed class KeyedContext(string directory) : DbContext
    {
        public DbSet<Keyed> Rows => Set<Keyed>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.EnableServiceProviderCaching(false)
                .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseJsonColdStoreDatabase(
                directory,
                builder => builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Keyed>().HasKey(row => row.Data);
    }

    private sealed class BlobContext(string directory, bool indexed) : DbContext
    {
        public string Directory { get; } = directory;

        public DbSet<Blob> Blobs => Set<Blob>();

        // The model depends on "indexed", so each context builds its own.
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.EnableServiceProviderCaching(false)
                .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseJsonColdStoreDatabase(
                Directory,
                builder => builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Blob>().Property(blob => blob.Id).ValueGeneratedNever();
            if (indexed)
                modelBuilder.Entity<Blob>().HasIndex(blob => blob.Data);
        }
    }
}
