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
            Assert.Equal("changed", context.Decimals.AsNoTracking().Single(row => row.Id == 1m).Name);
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
    public void AnEmptyOrWhiteSpaceKeyFindsNothing()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Strings.Add(new StringKey { Id = "a", Name = "a" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        var empty = "";
        Assert.Null(context.Strings.FirstOrDefault(row => row.Id == empty));
        Assert.Null(context.Strings.FirstOrDefault(row => row.Id == "   "));
        Assert.False(context.Strings.Any(row => row.Id == ""));
        var keys = new[] { "", "a" };
        Assert.Equal(["a"], context.Strings.Where(row => keys.Contains(row.Id)).Select(row => row.Name).ToArray());
        Assert.Equal(0, context.Strings.Where(row => row.Id == "").ExecuteUpdate(update => update.SetProperty(row => row.Name, "x")));
        Assert.Null(context.Strings.Find(""));
    }

    [Fact]
    public void ADecimalKeyIsFoundInAnEncryptedStoreToo()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory, encrypted: true))
        {
            seed.Database.EnsureCreated();
            seed.Decimals.AddRange(new DecimalKey { Id = 1.0m, Name = "one" }, new DecimalKey { Id = 2.5m, Name = "two" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory, encrypted: true);
        Assert.Equal("one", context.Decimals.Single(row => row.Id == 1.00m).Name);
        Assert.Null(context.Decimals.FirstOrDefault(row => row.Id == 3m));
    }

    [Fact]
    public void ADecimalKeyIsFoundInsideATransactionAfterAddRemoveAndChange()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Decimals.AddRange(new DecimalKey { Id = 1.0m, Name = "one" }, new DecimalKey { Id = 2.5m, Name = "two" });
            seed.SaveChanges();
        }

        using (var context = new KeyContext(directory))
        {
            using var transaction = context.Database.BeginTransaction();
            context.Decimals.Add(new DecimalKey { Id = 7.50m, Name = "added" });
            context.SaveChanges();
            context.ChangeTracker.Clear();
            Assert.Equal("added", context.Decimals.Single(row => row.Id == 7.5m).Name);

            context.Decimals.Remove(context.Decimals.Single(row => row.Id == 2.50m));
            context.SaveChanges();
            context.ChangeTracker.Clear();
            Assert.Null(context.Decimals.FirstOrDefault(row => row.Id == 2.500m));

            var one = context.Decimals.Single(row => row.Id == 1.00m);
            one.Name = "changed";
            context.SaveChanges();
            context.ChangeTracker.Clear();
            Assert.Equal("changed", context.Decimals.Single(row => row.Id == 1.000m).Name);
            var wanted = new[] { 1.0000m, 7.500m, 2.5m };
            Assert.Equal(["added", "changed"], context.Decimals.Where(row => wanted.Contains(row.Id)).OrderBy(row => row.Name).Select(row => row.Name).ToArray());

            transaction.Rollback();
        }

        using var after = new KeyContext(directory);
        Assert.Equal("one", after.Decimals.Single(row => row.Id == 1.00m).Name);
        Assert.Equal("two", after.Decimals.Single(row => row.Id == 2.50m).Name);
        Assert.Null(after.Decimals.FirstOrDefault(row => row.Id == 7.5m));
    }

    [Fact]
    public void AKeyFilterOnTheBaseTypeFindsTheRecordOfADerivedType()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.Bases.Add(new DecimalBase { Id = 1.0m, Name = "base" });
            seed.Add(new DecimalDerived { Id = 2.50m, Name = "derived", Extra = "x" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        Assert.Equal("derived", context.Bases.Single(row => row.Id == 2.5m).Name);
        Assert.IsType<DecimalDerived>(context.Bases.Single(row => row.Id == 2.500m));
        Assert.Equal("base", context.Bases.Single(row => row.Id == 1.00m).Name);
        Assert.Null(context.Set<DecimalDerived>().FirstOrDefault(row => row.Id == 1.0m));
        // Refused in 0.2.1: every match would be written with the base type's descriptor.
        Assert.Throws<NotSupportedException>(
            () => context.Bases.Where(row => row.Id == 2.5m).ExecuteUpdate(update => update.SetProperty(row => row.Name, "changed")));
        using var after = new KeyContext(directory);
        var derived = Assert.IsType<DecimalDerived>(after.Bases.Single(row => row.Id == 2.5m));
        Assert.Equal("derived", derived.Name);
        Assert.Equal("x", derived.Extra);
        Assert.Equal("base", after.Bases.Single(row => row.Id == 1.00m).Name);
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

    private sealed class StringKey
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }

    private class DecimalBase
    {
        public decimal Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class DecimalDerived : DecimalBase
    {
        public string Extra { get; set; } = "";
    }

    private sealed class KeyContext(string directory, bool encrypted = false) : DbContext
    {
        public DbSet<DecimalBase> Bases => Set<DecimalBase>();

        public DbSet<StringKey> Strings => Set<StringKey>();

        public DbSet<DecimalKey> Decimals => Set<DecimalKey>();

        public DbSet<OffsetKey> Offsets => Set<OffsetKey>();

        public DbSet<DoubleKey> Doubles => Set<DoubleKey>();

        public DbSet<BytesKey> Bytes => Set<BytesKey>();

        public DbSet<LongKey> Longs => Set<LongKey>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, builder =>
            {
                if (encrypted)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DecimalKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<OffsetKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<DoubleKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<BytesKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<LongKey>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<DecimalBase>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<DecimalDerived>();
            modelBuilder.Entity<StringKey>().Property(row => row.Id).ValueGeneratedNever();
        }
    }
}
