using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A property of a type of one's own is compared as EF Core compares it: by the type's Equals. The InMemory
// provider, which stores the type through a converter, gives the expected rows.
public sealed class JsonColdStoreOwnTypeFilterTests
{
    public static TheoryData<bool> IndexModes => new() { false, true };

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void AFilterFindsTheSameRowsAsInMemory(bool indexed)
    {
        var directory = NewDirectory();
        var name = Guid.NewGuid().ToString("N");
        using var expected = Seeded(directory, name, indexed, inMemory: true);
        using var actual = Seeded(directory, name, indexed, inMemory: false);

        foreach (var value in new[] { 1, 2, 77 })
        {
            var plain = new PlainId(value);
            var record = new RecordId(value);
            var text = new ClassId(value);
            Same(expected, actual, row => row.Plain == plain);
            Same(expected, actual, row => row.Plain != plain);
            Same(expected, actual, row => row.Record == record);
            Same(expected, actual, row => row.Record != record);
            Same(expected, actual, row => row.Class == text);
            Same(expected, actual, row => row.Class != text);
            Same(expected, actual, row => row.Name == "x" || row.Class == text);
        }

        var none = (ClassId?)null;
        Same(expected, actual, row => row.Class == none);
        Same(expected, actual, row => row.Class != null);
    }

    [Theory]
    [MemberData(nameof(IndexModes))]
    public void ExecuteUpdateChangesOnlyTheMatchingRows(bool indexed)
    {
        using var context = Seeded(NewDirectory(), "", indexed, inMemory: false);
        var nobody = new PlainId(77);
        var one = new PlainId(1);

        Assert.Equal(0, context.Rows.Where(row => row.Plain == nobody).ExecuteUpdate(update => update.SetProperty(row => row.Name, "changed")));
        Assert.Equal(2, context.Rows.Where(row => row.Plain == one).ExecuteUpdate(update => update.SetProperty(row => row.Name, "changed")));
        Assert.Equal([1, 2], context.Rows.AsNoTracking().Where(row => row.Name == "changed").OrderBy(row => row.Id).Select(row => row.Id).ToArray());
    }

    // The default scan policy, under which a search by key must not be refused.
    [Fact]
    public void AKeyIsFoundWhateverItsText()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new DecimalKeyRow { Id = 1.00m, Name = "one" },
                new DecimalKeyRow { Id = 2.5m, Name = "two and a half" },
                new RecordKeyRow { Id = new RecordId(1), Name = "one" },
                new RecordKeyRow { Id = new RecordId(2), Name = "two" });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        var one = 1.0m;
        Assert.Equal("one", context.Set<DecimalKeyRow>().AsNoTracking().Single(row => row.Id == one).Name);
        Assert.Equal("two and a half", context.Set<DecimalKeyRow>().Find(2.5m)!.Name);
        Assert.Null(context.Set<DecimalKeyRow>().Find(9m));
        var two = new RecordId(2);
        var nobody = new RecordId(77);
        Assert.Equal("two", context.Set<RecordKeyRow>().AsNoTracking().Single(row => row.Id == two).Name);
        Assert.False(context.Set<RecordKeyRow>().Any(row => row.Id == nobody));
    }

    [Fact]
    public void AnEmptyStringIsFoundNextToAMissingOne()
    {
        var directory = NewDirectory();
        using (var seed = new KeyContext(directory))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new TextRow { Id = 1, Note = null },
                new TextRow { Id = 2, Note = "" },
                new TextRow { Id = 3, Note = null });
            seed.SaveChanges();
        }

        using var context = new KeyContext(directory);
        Assert.Equal(2, context.Set<TextRow>().First(row => row.Note == "").Id);
        Assert.True(context.Set<TextRow>().Any(row => row.Note == ""));
        Assert.Equal(1, context.Set<TextRow>().Count(row => row.Note == ""));
    }

    private static void Same(OwnTypeContext expected, OwnTypeContext actual, System.Linq.Expressions.Expression<Func<OwnTypeRow, bool>> filter)
    {
        var ids = expected.Rows.Where(filter).Select(row => row.Id).OrderBy(id => id).ToArray();
        var text = filter.ToString();
        Assert.True(ids.SequenceEqual(actual.Rows.Where(filter).Select(row => row.Id).ToArray().Order()), text);
        Assert.True(ids.Length == actual.Rows.Count(filter), text);
        Assert.True(ids.Length > 0 == actual.Rows.Any(filter), text);
        var first = actual.Rows.AsNoTracking().FirstOrDefault(filter);
        Assert.True(first is null ? ids.Length == 0 : ids.Contains(first.Id), text);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "own-types-" + Guid.NewGuid().ToString("N"));

    private static OwnTypeContext Seeded(string directory, string name, bool indexed, bool inMemory)
    {
        using (var seed = new OwnTypeContext(directory, name, indexed, inMemory))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new OwnTypeRow { Id = 1, Plain = new(1), Record = new(1), Class = new(1), Name = "a" },
                new OwnTypeRow { Id = 2, Plain = new(1), Record = new(2), Class = new(2), Name = "x" },
                new OwnTypeRow { Id = 3, Plain = new(2), Record = new(2), Class = null, Name = "c" });
            seed.SaveChanges();
        }

        return new OwnTypeContext(directory, name, indexed, inMemory);
    }

    // No ToString: the text of every value is the name of the type.
    public readonly struct PlainId(int value) : IEquatable<PlainId>
    {
        public int Value { get; init; } = value;

        public bool Equals(PlainId other) => Value == other.Value;

        public override bool Equals(object? obj) => obj is PlainId other && Equals(other);

        public override int GetHashCode() => Value;

        public static bool operator ==(PlainId left, PlainId right) => left.Equals(right);

        public static bool operator !=(PlainId left, PlainId right) => !left.Equals(right);
    }

    public readonly record struct RecordId(int Value) : IComparable<RecordId>
    {
        public int CompareTo(RecordId other) => Value.CompareTo(other.Value);
    }

    // Equals, but no operator: C# compares two of these by reference.
    public sealed class ClassId(int value)
    {
        public int Value { get; } = value;

        public override bool Equals(object? obj) => obj is ClassId other && Value == other.Value;

        public override int GetHashCode() => Value;
    }

    public sealed class OwnTypeRow
    {
        public int Id { get; set; }

        public PlainId Plain { get; set; }

        public RecordId Record { get; set; }

        public ClassId? Class { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class DecimalKeyRow
    {
        public decimal Id { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class RecordKeyRow
    {
        public RecordId Id { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class TextRow
    {
        public int Id { get; set; }

        public string? Note { get; set; }
    }

    private sealed class OwnTypeContext(string directory, string name, bool indexed, bool inMemory) : DbContext
    {
        public DbSet<OwnTypeRow> Rows => Set<OwnTypeRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            // The model depends on the constructor's arguments, so each context builds its own.
            options.EnableServiceProviderCaching(false);
            if (inMemory)
                options.UseInMemoryDatabase(name, Root);
            else
                options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OwnTypeRow>(row =>
            {
                row.Property(item => item.Id).ValueGeneratedNever();
                var plain = row.Property(item => item.Plain);
                var record = row.Property(item => item.Record);
                var type = row.Property(item => item.Class);
                if (inMemory)
                {
                    plain.HasConversion(id => id.Value, value => new PlainId(value));
                    record.HasConversion(id => id.Value, value => new RecordId(value));
                    type.HasConversion(id => id!.Value, value => new ClassId(value));
                }

                if (indexed)
                {
                    row.HasIndex(item => item.Plain);
                    row.HasIndex(item => item.Record);
                    row.HasIndex(item => item.Class);
                }
            });
        }

        private static readonly Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot Root = new();
    }

    private sealed class KeyContext(string directory) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DecimalKeyRow>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<RecordKeyRow>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<TextRow>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<TextRow>().HasIndex(row => row.Note);
        }
    }
}
