using System.Text;
using Microsoft.EntityFrameworkCore;
using JSONColdStore.Infrastructure;
using static JSONColdStore.Tests.SeedScenarios;

namespace JSONColdStore.Tests;

// The seed rows must never reach a store that already holds data, never fail the app on every start,
// and be written once however many processes create the store at the same time.
public sealed class JsonColdStoreSeedSafetyTests
{
    private const string Marker = "_seed-pending.json";

    [Fact]
    public void AStoreWithRecordsButNoModelFileGetsNoSeedRowsAndNoError()
    {
        var folder = NewFolder();
        using (var plain = Open<JsonColdStoreSeedTests.PlainFruitDb>(folder))
        {
            plain.Database.EnsureCreated();
            plain.Fruits.Add(new Fruit { Id = 1, Species = "mine" });
            plain.SaveChanges();
        }

        File.Delete(Path.Combine(folder, "_model.json"));
        var calls = new List<bool>();

        using var db = Open<FruitDb>(folder, more: b => b.UseSeeding((_, created) => calls.Add(created)));

        Assert.True(db.Database.EnsureCreated());
        Assert.Equal(["1:mine"], Fruits(db));
        Assert.Equal([false], calls);
        Assert.False(File.Exists(Path.Combine(folder, Marker)));
    }

    [Fact]
    public void AStoreWithRecordsButNoModelFileKeepsAUserRowWithASeedKey()
    {
        var folder = NewFolder();
        using (var plain = Open<JsonColdStoreSeedTests.PlainFruitDb>(folder))
        {
            plain.Database.EnsureCreated();
            plain.Fruits.Add(new Fruit { Id = 321, Species = "mine" });
            plain.SaveChanges();
        }

        File.Delete(Path.Combine(folder, "_model.json"));

        using var db = Open<FruitDb>(folder);

        db.Database.EnsureCreated();
        Assert.Equal(["321:mine"], Fruits(db));
        Assert.False(File.Exists(Path.Combine(folder, Marker)));
    }

    [Fact]
    public void AStoreInTheOldLayoutGetsNoSeedRowsAndNoError()
    {
        var folder = NewFolder();
        Directory.CreateDirectory(Path.Combine(folder, nameof(Fruit)));
        File.WriteAllText(Path.Combine(folder, nameof(Fruit), "321.json"), "{\"Id\":321,\"Species\":\"legacy\"}");
        var calls = new List<bool>();

        using var db = Open<FruitDb>(folder, more: b => b.UseSeeding((_, created) => calls.Add(created)));

        db.Database.EnsureCreated();
        Assert.Equal(["321:legacy"], Fruits(db));
        Assert.Equal([false], calls);
        Assert.False(File.Exists(Path.Combine(folder, Marker)));
    }

    [Fact]
    public void AStoreWrittenBySaveChangesAloneGetsNoSeedRows()
    {
        var folder = NewFolder();
        using (var plain = Open<JsonColdStoreSeedTests.PlainFruitDb>(folder))
        {
            plain.Fruits.Add(new Fruit { Id = 1, Species = "mine" });
            plain.SaveChanges();
        }

        using var db = Open<FruitDb>(folder);

        db.Database.EnsureCreated();
        Assert.Equal(["1:mine"], Fruits(db));
    }

    [Fact]
    public void ACreationStoppedBeforeTheSeedSaveWritesOnlyTheMissingRowsAndNeverFailsAgain()
    {
        var folder = NewFolder();
        using (var plain = Open<JsonColdStoreSeedTests.PlainFruitDb>(folder))
        {
            plain.Database.EnsureCreated();
            plain.Fruits.Add(new Fruit { Id = 321, Species = "mine" });
            plain.SaveChanges();
        }

        File.WriteAllText(Path.Combine(folder, Marker), "{}");
        var calls = new List<bool>();

        using (var db = Open<FruitDb>(folder, more: b => b.UseSeeding((_, created) => calls.Add(created))))
        {
            db.Database.EnsureCreated();
            Assert.Equal(["321:mine", "322:Orange"], Fruits(db));
        }

        Assert.Equal([true], calls);
        Assert.False(File.Exists(Path.Combine(folder, Marker)));
        using var again = Open<FruitDb>(folder);
        again.Database.EnsureCreated();
        Assert.Equal(["321:mine", "322:Orange"], Fruits(again));
    }

    [Fact]
    public async Task AProcessStoppedBetweenItsLookAndItsMarkerCannotSeedTwice()
    {
        var folder = NewFolder();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var b = Task.Run(() =>
        {
            JsonColdStoreDatabaseCreator.AfterTheLookForTests.Value = () =>
            {
                reached.Set();
                release.Wait();
            };
            using var db = Open<LibraryDb>(folder);
            db.Database.EnsureCreated();
        });
        Assert.True(reached.Wait(TimeSpan.FromMinutes(2)));

        var a = Task.Run(() =>
        {
            using var db = Open<LibraryDb>(folder);
            db.Database.EnsureCreated();
        });
        await Task.WhenAny(a, Task.Delay(TimeSpan.FromSeconds(3)));
        release.Set();
        await Task.WhenAll(a, b);

        using var verify = Open<LibraryDb>(folder);
        Assert.Equal(1, verify.Authors.Count());
        Assert.Equal(2, verify.Books.Count());
        Assert.False(File.Exists(Path.Combine(folder, Marker)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEncryptedNewStoreHoldsTheSeedRowsWithoutPlainTextOrMarker(bool withIntegrity)
    {
        var folder = NewFolder();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(new byte[32]);
        void Configure(JsonColdStoreOptionsBuilder store)
        {
            store.UseEncryptionKey(key);
            if (withIntegrity)
                store.UseChecksums().UseIntegrityKey(integrity);
        }

        using (var db = Open<LibraryDb>(folder, Configure))
        {
            Assert.True(db.Database.EnsureCreated());
            Assert.Equal(1, db.Authors.Count());
            Assert.Equal(2, db.Books.Count());
        }

        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("Dune", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Emma", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Ann", text.Replace("Annotation", string.Empty), StringComparison.Ordinal);
        }

        Assert.False(File.Exists(Path.Combine(folder, Marker)));
        using var verify = Open<LibraryDb>(folder, Configure);
        Assert.Equal(3, (await verify.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    [Fact]
    public async Task AMarkerInAnEncryptedStoreDoesNotStopASnapshotOrVerifyAndIsRemovedByTheNextEnsureCreated()
    {
        var folder = NewFolder();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        void Configure(JsonColdStoreOptionsBuilder store) => store.UseEncryptionKey(key);
        using (var db = Open<LibraryDb>(folder, Configure))
            db.Database.EnsureCreated();

        File.WriteAllText(Path.Combine(folder, Marker), "{}");
        using (var db = Open<LibraryDb>(folder, Configure))
        {
            var snapshot = await db.Database.CreateJsonColdStoreSnapshotAsync();
            Assert.True(snapshot.CopiedFiles > 0);
            Assert.Equal(3, (await db.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
            db.Database.EnsureCreated();
            Assert.Equal(2, db.Books.Count());
        }

        Assert.False(File.Exists(Path.Combine(folder, Marker)));
    }

    private static string[] Fruits(DbContext db) =>
        [.. db.Set<Fruit>().AsEnumerable().OrderBy(f => f.Id).Select(f => f.Id + ":" + f.Species)];

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "jsoncoldstore-seedsafety-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static T Open<T>(
        string folder,
        Action<JsonColdStoreOptionsBuilder>? configure = null,
        Action<DbContextOptionsBuilder>? more = null)
        where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseJsonColdStoreDatabase(
            folder,
            store =>
            {
                store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                configure?.Invoke(store);
            });
        more?.Invoke(builder);
        return (T)Activator.CreateInstance(typeof(T), builder.Options)!;
    }
}
