using Microsoft.EntityFrameworkCore;
using static JSONColdStore.Tests.SeedScenarios;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreSeedTests
{
    public static TheoryData<string> Names =>
        new(All.Select(scenario => scenario.Name));

    [Theory]
    [MemberData(nameof(Names))]
    public void TheScenarioGivesWhatEfsInMemoryProviderGives(string name)
    {
        var scenario = All.Single(s => s.Name == name);
        var folder = NewFolder();

        var got = scenario.Run(builder => builder.UseJsonColdStoreDatabase(
            folder,
            store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)));

        Assert.Equal(scenario.Expected, got);
    }

    [Fact]
    public void ACreationStoppedBeforeTheSeedSaveWritesTheRowsOnTheNextEnsureCreated()
    {
        var folder = NewFolder();
        using (var plain = Open<PlainFruitDb>(folder))
            plain.Database.EnsureCreated();

        // What a kill between the store's files and the seed save leaves: the files and the marker.
        File.WriteAllText(Path.Combine(folder, "_seed-pending.json"), "{}");
        var calls = new List<bool>();
        using (var db = Open<FruitDb>(folder, b => b.UseSeeding((_, created) => calls.Add(created))))
        {
            Assert.False(db.Database.EnsureCreated());
            Assert.Equal([321, 322], db.Fruits.OrderBy(f => f.Id).Select(f => f.Id).ToArray());
        }

        Assert.Equal([true], calls);
        Assert.False(File.Exists(Path.Combine(folder, "_seed-pending.json")));
        using var again = Open<FruitDb>(folder);
        again.Database.EnsureCreated();
        Assert.Equal(2, again.Fruits.Count());
    }

    [Fact]
    public void ACreationStoppedRightAfterTheMarkerStillCreatesAndSeedsTheStore()
    {
        var folder = NewFolder();
        File.WriteAllText(Path.Combine(folder, "_seed-pending.json"), "{}");

        using var db = Open<FruitDb>(folder);

        Assert.True(db.Database.EnsureCreated());
        Assert.Equal(2, db.Fruits.Count());
    }

    [Fact]
    public void ASeededOwnedRowIsStoredLikeOneSavedByTheContext()
    {
        var folder = NewFolder();
        using (var db = Open<OwnedDb>(folder))
        {
            db.Database.EnsureCreated();
            db.People.Add(new Person { Id = 2, Name = "Saved", Home = new Address { Street = "S", City = "C" } });
            db.SaveChanges();
        }

        var records = Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "records")
            .ToDictionary(f => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(f))) + "/" + Path.GetFileName(f), File.ReadAllText);
        Assert.Equal(2, records.Count(r => r.Key.EndsWith("/1.json", StringComparison.Ordinal)));
        var seededAddress = System.Text.Json.JsonDocument.Parse(records.Single(r => r.Key.StartsWith("n_SlNPTkNvbGRTdG9yZS5UZXN0cy5TZWVkU2NlbmFyaW9zK0FkZHJlc3M", StringComparison.Ordinal) && r.Key.EndsWith("/1.json", StringComparison.Ordinal)).Value);
        var savedAddress = System.Text.Json.JsonDocument.Parse(records.Single(r => r.Key.StartsWith("n_SlNPTkNvbGRTdG9yZS5UZXN0cy5TZWVkU2NlbmFyaW9zK0FkZHJlc3M", StringComparison.Ordinal) && r.Key.EndsWith("/2.json", StringComparison.Ordinal)).Value);
        Assert.Equal(
            savedAddress.RootElement.EnumerateObject().Select(p => p.Name).Order(),
            seededAddress.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("Main 1", seededAddress.RootElement.GetProperty("Street").GetString());
        Assert.Equal(1, seededAddress.RootElement.GetProperty("PersonId").GetInt32());
    }

    [Fact]
    public void AStoreCreatedWithoutItsSeedRowsByAnEarlierVersionIsLeftAsItIs()
    {
        var folder = NewFolder();
        using (var plain = Open<PlainFruitDb>(folder))
            plain.Database.EnsureCreated();

        // This is what 0.2.0 left: the files exist, no seed rows, no marker.
        var calls = new List<bool>();
        using var db = Open<FruitDb>(folder, b => b.UseSeeding((_, created) => calls.Add(created)));

        Assert.False(db.Database.EnsureCreated());
        Assert.Empty(db.Fruits.ToList());
        Assert.Equal([false], calls);
    }

    [Fact]
    public void EnsureDeletedOnAFolderThatHoldsOnlyTheMarkerRemovesIt()
    {
        var folder = NewFolder();
        File.WriteAllText(Path.Combine(folder, "_seed-pending.json"), "{}");
        using var db = Open<FruitDb>(folder);

        Assert.False(db.Database.EnsureDeleted());

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void AModelWithoutSeedRowsWritesNoMarker()
    {
        var folder = NewFolder();
        using var db = Open<PlainFruitDb>(folder);

        Assert.True(db.Database.EnsureCreated());

        Assert.False(File.Exists(Path.Combine(folder, "_seed-pending.json")));
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "jsoncoldstore-seed-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static T Open<T>(string folder, Action<DbContextOptionsBuilder>? more = null)
        where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseJsonColdStoreDatabase(
            folder,
            store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        more?.Invoke(builder);
        return (T)Activator.CreateInstance(typeof(T), builder.Options)!;
    }

    public sealed class PlainFruitDb(DbContextOptions<PlainFruitDb> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
    }
}
