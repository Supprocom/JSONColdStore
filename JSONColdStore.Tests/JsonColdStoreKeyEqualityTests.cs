using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A query that names the primary key is never refused for needing a scan, whatever the key's type. Where the
// record's name can't be built from the searched value (1.00m for a record named "1.0"), the names of the
// records say which ones to read, or all of them are read; the filter decides. All with the default scan policy.
public sealed class JsonColdStoreKeyEqualityTests
{
    [Fact]
    public void ADecimalKeyIsFoundWhateverScaleItWasSavedWith()
    {
        foreach (var saved in new[] { 1.0m, 1.00m, 1m })
        {
            var directory = NewDirectory();
            using (var seed = new KeyContext(directory))
            {
                seed.Database.EnsureCreated();
                seed.Decimals.AddRange(new DecimalKey { Id = saved, Name = "one" }, new DecimalKey { Id = 2.5m, Name = "two" });
                seed.SaveChanges();
            }

            using var context = new KeyContext(directory);
            foreach (var searched in new[] { 1.0m, 1.00m, 1.000m, 1m })
            {
                Assert.Equal("one", context.Decimals.Single(row => row.Id == searched).Name);
                Assert.Equal("one", context.Decimals.FirstOrDefault(row => row.Id == searched)!.Name);
                Assert.True(context.Decimals.Any(row => row.Id == searched));
                Assert.Equal(1, context.Decimals.Count(row => row.Id == searched));
            }

            Assert.Equal("one", context.Decimals.Single(row => row.Id == 1.00m).Name);
            Assert.Null(context.Decimals.FirstOrDefault(row => row.Id == 1.5m));
            var wanted = new[] { 1.000m, 7m };
            Assert.Equal(["one"], context.Decimals.Where(row => wanted.Contains(row.Id)).Select(row => row.Name).ToArray());
            Assert.Equal(1, context.Decimals.Where(row => row.Id == 1.00m).ExecuteUpdate(update => update.SetProperty(row => row.Name, "changed")));
            Assert.Equal("changed", context.Decimals.Single(row => row.Id == 1m).Name);
        }
    }

    [Fact]
    public void ADateTimeOffsetKeyIsFoundInAnotherOffset()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Offsets.AddRange(
                new OffsetKey { Id = new DateTimeOffset(1998, 5, 4, 17, 30, 10, TimeSpan.FromHours(2)), Name = "a" },
                new OffsetKey { Id = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero), Name = "b" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        var sameMoment = new DateTimeOffset(1998, 5, 4, 15, 30, 10, TimeSpan.Zero);
        Assert.Equal("a", context.Offsets.Single(row => row.Id == sameMoment).Name);
        Assert.Equal("a", context.Offsets.FirstOrDefault(row => row.Id == sameMoment)!.Name);
        Assert.Null(context.Offsets.FirstOrDefault(row => row.Id == sameMoment.AddSeconds(1)));
        Assert.Equal(1, context.Offsets.Where(row => row.Id == sameMoment).ExecuteUpdate(update => update.SetProperty(row => row.Name, "changed")));
    }

    [Fact]
    public void AFloatingPointKeyIsFoundForZeroAndNegativeZero()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Doubles.AddRange(new DoubleKey { Id = -0.0, Name = "zero" }, new DoubleKey { Id = 0.5, Name = "half" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        Assert.Equal("zero", context.Doubles.Single(row => row.Id == 0.0).Name);
        var negative = -0.0;
        Assert.Equal("zero", context.Doubles.Single(row => row.Id == negative).Name);
        Assert.Equal("half", context.Doubles.Single(row => row.Id == 0.5).Name);
    }

    [Fact]
    public void AByteArrayKeyAndALongAgainstADoubleReadAllRecordsAndTheFilterDecides()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Bytes.Add(new BytesKey { Id = [1, 2], Name = "bytes" });
            seed.Longs.AddRange(new LongKey { Id = 5, Name = "five" }, new LongKey { Id = 6, Name = "six" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        byte[] wanted = [1, 2];
        Assert.Equal("bytes", context.Bytes.Single(row => row.Id == wanted).Name);
        Assert.Null(context.Bytes.FirstOrDefault(row => row.Id == new byte[] { 9 }));
        double five = 5.0;
        Assert.Equal("five", context.Longs.Single(row => row.Id == five).Name);
        Assert.Null(context.Longs.FirstOrDefault(row => row.Id == 5.5));
    }

    [Fact]
    public void ARecordOfTheOldLayoutIsFoundToo()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Decimals.Add(new DecimalKey { Id = 2.5m, Name = "current" });
            seed.SaveChanges();
        }

        var legacyDirectory = Path.Combine(directory, nameof(DecimalKey));
        Directory.CreateDirectory(legacyDirectory);
        File.WriteAllBytes(
            Path.Combine(legacyDirectory, "1.0.json"),
            JsonSerializer.SerializeToUtf8Bytes(new DecimalKey { Id = 1.0m, Name = "legacy" }));

        using var context = new KeyContext(directory);
        Assert.Equal("legacy", context.Decimals.Single(row => row.Id == 1.00m).Name);
        Assert.Equal("current", context.Decimals.Single(row => row.Id == 2.50m).Name);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "key-equality-" + Guid.NewGuid().ToString("N"));

    private sealed class DecimalKey
    {
        public decimal Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class OffsetKey
    {
        public DateTimeOffset Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class DoubleKey
    {
        public double Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class BytesKey
    {
        public byte[] Id { get; set; } = [];

        public string Name { get; set; } = "";
    }

    private sealed class LongKey
    {
        public long Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class KeyContext(string directory) : DbContext
    {
        public DbSet<DecimalKey> Decimals => Set<DecimalKey>();

        public DbSet<OffsetKey> Offsets => Set<OffsetKey>();

        public DbSet<DoubleKey> Doubles => Set<DoubleKey>();

        public DbSet<BytesKey> Bytes => Set<BytesKey>();

        public DbSet<LongKey> Longs => Set<LongKey>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DecimalKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<OffsetKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<DoubleKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<BytesKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<LongKey>().Property(row => row.Id).ValueGeneratedNever();
        }
    }
}
