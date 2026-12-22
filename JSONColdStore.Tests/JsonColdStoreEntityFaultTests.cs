using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Counters, hand edits, old-layout records and indexes: what the answer or the next save rests on.</summary>
public sealed class JsonColdStoreEntityFaultTests
{
    public sealed class Numbered
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class Versioned
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public ulong Version { get; set; }
    }

    private sealed class CounterContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Numbered>();
            modelBuilder.Entity<Versioned>().Property(value => value.Version).IsRowVersion();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    public class Animal
    {
        public string Id { get; set; } = "";
        public string Code { get; set; } = "";
    }

    public sealed class Cat : Animal;

    public sealed class Dog : Animal;

    private sealed class AnimalContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>().HasIndex(value => value.Code).IsUnique();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Dog>();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    public sealed class Price
    {
        public decimal Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class PriceContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Price>().Property(value => value.Id).ValueGeneratedNever();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    public sealed class Grouped
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public string Group { get; set; } = "common";
    }

    // Before: no Group yet, and the values of Text are stored as they are.
    private sealed class BeforeContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<Grouped>();
            entity.Ignore(value => value.Group);
            var text = entity.Property(value => value.Text);
            text.HasConversion(value => "<" + value, stored => stored.Substring(1));
            text.HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private sealed class AfterContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<Grouped>();
            entity.Property(value => value.Text).HasConversion(value => "<" + value, stored => stored.Substring(1));
            entity.HasIndex(value => value.Group);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    public enum Shade { Red, Green }

    public sealed class Painted
    {
        public string Id { get; set; } = "";
    }

    // One indexed property that is first an enum and then an int: the file holds a number either way.
    private sealed class EnumContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<Painted>();
            entity.Property<Shade>("Shade");
            entity.HasIndex("Shade");
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private sealed class IntContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<Painted>();
            entity.Property<int>("Shade");
            entity.HasIndex("Shade");
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-entity-fault-tests", Guid.NewGuid().ToString("N"));

    private static string EntityFolder(string directory, Type type) =>
        Path.Combine(directory, "entities", JsonColdStoreNameEncoder.EncodePathSegment(type.FullName!));

    [Fact]
    public async Task ARepairKeepsTheNumberOfADamagedRecordWhenTheCounterFileCannotBeRead()
    {
        var directory = NewDirectory();
        long highest;
        await using (var db = new CounterContext(directory))
        {
            var rows = new[] { new Numbered { Name = "a" }, new Numbered { Name = "b" }, new Numbered { Name = "c" } };
            db.AddRange(rows);
            await db.SaveChangesAsync();
            highest = rows.Max(row => row.Id);
        }

        await File.WriteAllTextAsync(
            Path.Combine(EntityFolder(directory, typeof(Numbered)), "records", highest + ".json"), "{ cut off");
        await File.WriteAllTextAsync(Path.Combine(directory, "_transactions", "counters.json"), "{");
        await using (var db = new CounterContext(directory))
            await db.Database.RepairJsonColdStoreAsync();

        await using var after = new CounterContext(directory);
        var next = new Numbered { Name = "d" };
        after.Add(next);
        await after.SaveChangesAsync();
        Assert.True(next.Id > highest);
    }

    [Fact]
    public async Task ARepairOfAnUnreadableCounterFileGoesOnAboveTheHighestStoredRowVersion()
    {
        var directory = NewDirectory();
        var options = new JsonColdStoreOptions { DatabaseDirectory = directory };
        ulong stored;
        await using (var db = new CounterContext(directory))
        {
            db.Add(new Versioned { Id = "a", Text = "one" });
            await db.SaveChangesAsync();

            // A year ahead of the clock, so that the present time alone does not reach it.
            await JsonColdStoreCounters.WriteAsync(
                options,
                new Dictionary<string, ulong> { ["rowversion"] = (ulong)DateTime.UtcNow.AddYears(1).Ticks },
                default);
            var row = new Versioned { Id = "b", Text = "two" };
            db.Add(row);
            await db.SaveChangesAsync();
            stored = row.Version;
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "_transactions", "counters.json"), "{");
        await using (var db = new CounterContext(directory))
            await db.Database.RepairJsonColdStoreAsync();

        await using var after = new CounterContext(directory);
        var next = new Versioned { Id = "c", Text = "three" };
        after.Add(next);
        await after.SaveChangesAsync();
        Assert.True(next.Version > stored);
    }

    [Fact]
    public async Task ASaveStopsWhenRecordsThatShareItsUniqueIndexCannotBeLookedAt()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var directory = NewDirectory();
        await using (var db = new AnimalContext(directory))
        {
            db.Add(new Cat { Id = "c", Code = "one" });
            db.Add(new Dog { Id = "d", Code = "two" });
            await db.SaveChangesAsync();
        }

        var records = Path.Combine(EntityFolder(directory, typeof(Dog)), "records");
        await File.WriteAllTextAsync(Path.Combine(records, "d.json"), "{\"Id\":\"d\",\"Code\":\"three\"}");
        var cat = Path.Combine(EntityFolder(directory, typeof(Cat)), "records", "c.json");
        var before = await File.ReadAllTextAsync(cat);
        File.SetUnixFileMode(records, UnixFileMode.None);
        try
        {
            await using var db = new AnimalContext(directory);
            db.Update(new Cat { Id = "c", Code = "three" });
            var error = await Record.ExceptionAsync(() => db.SaveChangesAsync());
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        finally
        {
            File.SetUnixFileMode(records, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(before, await File.ReadAllTextAsync(cat));
    }

    [Fact]
    public async Task AKeyThatTheOldLayoutHoldsUnderAnotherSpellingIsNotAddedAgain()
    {
        var directory = NewDirectory();
        Directory.CreateDirectory(Path.Combine(directory, nameof(Price)));
        await File.WriteAllTextAsync(
            Path.Combine(directory, nameof(Price), "1.50.json"), "{\"Id\":1.50,\"Name\":\"old\"}");

        await using var db = new PriceContext(directory);
        db.Add(new Price { Id = 1.5m, Name = "new" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task AConversionIndexesAPropertyThatTheFileDoesNotHoldByWhatTheClassGivesIt()
    {
        var directory = NewDirectory();
        await using (var db = new BeforeContext(directory))
        {
            db.Add(new Grouped { Id = "a", Text = "one" });
            db.Add(new Grouped { Id = "b", Text = "two" });
            await db.SaveChangesAsync();
        }

        await using (var db = new AfterContext(directory))
        {
            db.Add(new Grouped { Id = "c", Text = "three", Group = "other" });
            await db.SaveChangesAsync();
        }

        await using var read = new AfterContext(directory);
        var found = await read.Database.ReadJsonColdStoreIndexAsync<Grouped>("Group", "common");
        Assert.Equal("a,b", string.Join(",", found.Select(value => value.Id).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task AReadByIndexAfterTheIndexDefinitionChangedReturnsEveryMatchBeforeAnySave()
    {
        var directory = NewDirectory();
        await using (var db = new EnumContext(directory))
        {
            foreach (var (id, shade) in new[] { ("a", Shade.Green), ("b", Shade.Red), ("c", Shade.Green) })
                db.Add(new Painted { Id = id }).Property("Shade").CurrentValue = shade;

            await db.SaveChangesAsync();
        }

        await using var read = new IntContext(directory);
        var found = await read.Database.ReadJsonColdStoreIndexAsync<Painted>("Shade", 1);

        Assert.Equal("a,c", string.Join(",", found.Select(value => value.Id).Order(StringComparer.Ordinal)));
    }
}
