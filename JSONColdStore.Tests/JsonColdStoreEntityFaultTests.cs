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
}
