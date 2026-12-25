using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public readonly struct RtGetOnly
{
    public RtGetOnly(int v) { V = v; }

    public int V { get; }
}

// The property shows a private field and has no setter: nothing sets it when the value is read.
public readonly struct RtShown
{
    private readonly int _v;

    public RtShown(int v) { _v = v; }

    public int V => _v;
}

// Nothing of it is in its JSON, which is {}.
public class RtClosed
{
    private int _v;

    public int Read() => _v;

    public RtClosed With(int v)
    {
        _v = v;
        return this;
    }
}

// Public properties that are different at every call, and a private field that counts.
public class RtTimed
{
    private int _runs;

    public string Name { get; set; } = "n";

    public long Now => System.Diagnostics.Stopwatch.GetTimestamp();

    public Guid Next => Guid.NewGuid();

    public int Run() => ++_runs;
}

// Private helpers that have no JSON, and one that would wait for ever if its Result were read.
public class RtHelped
{
    private readonly SemaphoreSlim _gate = new(1);

    private readonly Task<int> _pending = new TaskCompletionSource<int>().Task;

    private readonly Dictionary<Type, string> _names = new() { [typeof(int)] = "int" };

    public string Name { get; set; } = "n";

    public bool Use() => _gate.Wait(0) && !_pending.IsCompleted && _names.TryAdd(typeof(string), "string");
}

public class RtOld
{
    public int Id { get; set; }

    public RtShown P { get; set; }
}

public struct RtFields
{
    public int V;
}

public class RtBase
{
    public int X { get; set; }
}

public class RtDerived : RtBase
{
    public int Y { get; set; }
}

public class RtHidden
{
    private int _v;

    public string Name { get; set; } = "n";

    public int Read() => _v;

    public RtHidden With(int v)
    {
        _v = v;
        return this;
    }
}

public class RtMarked
{
    [JsonIgnore]
    public int Cache { get; set; }

    [NonSerialized]
    private int _runs;

    public string Name { get; set; } = "n";

    [JsonIgnore]
    public Action? Changed { get; set; }

    public int Run() => ++_runs;
}

public class RtLabelled : List<int>
{
    public string? Label { get; set; }
}

public class RtTree
{
    public string Name { get; set; } = "";

    public List<RtTree> Children { get; set; } = [];

    public RtReadable? Part { get; set; }
}

public class RtPlace
{
    public string City { get; set; } = "";

    public RtFields Spot { get; set; }

    public RtShown Tower { get; set; }
}

public class RtRoute
{
    public int Id { get; set; }

    public List<RtPlace> Stops { get; set; } = [];
}

public class RtPlaced
{
    public int Id { get; set; }

    public RtPlace Home { get; set; } = new();
}

public struct RtReadable
{
    public int V { get; set; }
}

public class RtHolder<T>
{
    public int Id { get; set; }

    public T P { get; set; } = default!;

    public string Other { get; set; } = "o";
}

public class RtText
{
    public string Id { get; set; } = "";

    public string Text { get; set; } = "";
}

public sealed class RtDb<T>(DbContextOptions options) : DbContext(options) where T : class
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<T>();
        if (typeof(T).GetProperty("P") is not null)
            modelBuilder.Entity<T>().Property("P");
        if (typeof(T).GetProperty("Id")?.PropertyType == typeof(int))
            modelBuilder.Entity<T>().Property("Id").ValueGeneratedNever();
    }
}

public sealed class JsonColdStoreValueRoundTripTests
{
    private static (DbContextOptions Options, string Directory) Store()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        return (
            new DbContextOptionsBuilder()
                .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
                // A warning that nobody hears goes to standard error, which other tests look at.
                .LogTo(_ => { }, Microsoft.Extensions.Logging.LogLevel.Warning)
                .EnableSensitiveDataLogging()
                .Options,
            directory);
    }

    private static async Task AssertRefused<T>(T value, string? member = null) where T : notnull
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<T>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<T> { Id = 7, P = value });
            AssertNamed(await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync()), typeof(T), "P", member);
        }

        await using var read = new RtDb<RtHolder<T>>(options);
        Assert.Empty(read.Set<RtHolder<T>>().AsNoTracking().ToList());
        Assert.Empty(Directory.EnumerateFiles(directory, "7.json", SearchOption.AllDirectories));
    }

    // Type, property and key (7 in every test here) are in the message.
    private static void AssertNamed(DbUpdateException error, Type type, string property, string? member = null)
    {
        Assert.Contains("Nothing was saved", error.Message);
        Assert.Contains($"property '{property}'", error.Message);
        Assert.Contains($"'{type}'", error.Message);
        Assert.Contains("key 7.", error.Message);
        if (member is not null)
            Assert.Contains($"Its '{member}' comes back as another value", error.Message);
    }

    private static async Task<T> SaveAndRead<T>(DbContextOptions options, T value)
    {
        await using (var context = new RtDb<RtHolder<T>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<T> { Id = 7, P = value });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<T>>(options);
        return read.Set<RtHolder<T>>().AsNoTracking().Single().P;
    }

    private static Task<T> SaveAndReadInMemory<T>(T value) =>
        SaveAndRead(new DbContextOptionsBuilder().UseInMemoryDatabase("rt-" + Guid.NewGuid().ToString("N")).Options, value);

    [Fact]
    public Task ABigIntegerIsRefusedAtSave() => AssertRefused(new BigInteger(12345678901234567L) * 1000);

    [Fact]
    public Task AStructThatShowsAFieldWithoutASetterIsRefusedAtSave() => AssertRefused(new RtShown(3), "V");

    [Fact]
    public Task AStructWithFieldsIsRefusedAtSave() => AssertRefused(new RtFields { V = 3 }, "V");

    [Fact]
    public Task ATupleIsRefusedAtSave() => AssertRefused((1, "a"));

    [Fact]
    public Task ADerivedValueInABaseTypedPropertyIsRefusedAtSave() => AssertRefused<RtBase>(new RtDerived { X = 1, Y = 2 });

    [Fact]
    public Task AClassWhoseJsonHoldsNothingOfItIsRefusedAtSave() => AssertRefused(new RtClosed().With(3));

    [Fact]
    public async Task AClassWithAValueThatItNeverShowsIsSavedWithOneWarning()
    {
        var log = new List<string>();
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .LogTo(log.Add, Microsoft.Extensions.Logging.LogLevel.Warning)
            .Options;
        await using (var context = new RtDb<RtHolder<List<RtHidden>>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<List<RtHidden>> { Id = 1, P = [new RtHidden().With(3), new RtHidden { Name = "x" }.With(4)] });
            await context.SaveChangesAsync();
            context.Add(new RtHolder<List<RtHidden>> { Id = 2, P = [new RtHidden().With(5)] });
            await context.SaveChangesAsync();
        }

        var warning = Assert.Single(log, line => line.Contains("HiddenMemberNotStored", StringComparison.Ordinal));
        Assert.Contains("'_v'", warning);
        Assert.Contains($"'{typeof(RtHidden)}'", warning);
        Assert.Contains("[JsonConstructor]", warning);
        Assert.Contains("[JsonIgnore]", warning);
        await using var read = new RtDb<RtHolder<List<RtHidden>>>(options);
        Assert.Equal(["n", "x"], read.Set<RtHolder<List<RtHidden>>>().AsNoTracking().Single(row => row.Id == 1).P.Select(part => part.Name));
    }

    [Fact]
    public async Task AWarningThatTheAppMakesAnErrorStopsEverySave()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .ConfigureWarnings(warnings => warnings.Throw(new Microsoft.Extensions.Logging.EventId(63052)))
            .Options;
        await using (var context = new RtDb<RtHolder<RtHidden>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtHidden> { Id = 7, P = new RtHidden().With(3) });
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        }

        await using var read = new RtDb<RtHolder<RtHidden>>(options);
        Assert.Empty(read.Set<RtHolder<RtHidden>>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task PrivateHelpersOfAClassDoNotStopTheSave()
    {
        var value = new RtHelped { Name = "x" };
        Assert.True(value.Use());

        Assert.Equal("x", (await SaveAndRead(Store().Options, value)).Name);
    }

    [Fact]
    public async Task APropertyThatIsDifferentAtEveryCallDoesNotStopTheSave()
    {
        var value = new RtTimed { Name = "x" };
        value.Run();

        Assert.Equal("x", (await SaveAndRead(Store().Options, value)).Name);
    }

    [Fact]
    public Task AListOfAClassOfOnesOwnThatLosesItsLabelIsRefusedAtSave() =>
        AssertRefused(Labelled("x"), "Label");

    private static RtLabelled Labelled(string label)
    {
        var list = new RtLabelled { 1, 2 };
        list.Label = label;
        return list;
    }

    [Fact]
    public Task AValueInsideAListIsRefusedAtSave() => AssertRefused(new List<RtFields> { new(), new() { V = 3 } }, "[1].V");

    [Fact]
    public Task AStackThatWouldComeBackReversedIsRefusedAtSave() => AssertRefused(new Stack<int>([1, 2, 3]));

    [Fact]
    public Task ANumberThatJsonHasNoTextForIsRefusedAtSave() => AssertRefused(double.NaN);

    // InMemory gives the value back as it was. Here it comes back the same or the save stops, never another value.
    [Fact]
    public async Task WhatInMemoryGivesBackIsGivenBackOrRefused()
    {
        await Same(new RtReadable { V = 3 });
        await Same(new RtGetOnly(3));
        await Same(new List<int> { 3, 1, 2 });
        await Same(new[] { 1.5, -0.0, double.MaxValue });
        await Same(new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567));
        await Same(new DateTime(2026, 7, 22, 1, 2, 3, DateTimeKind.Local));
        await Same(new List<DateTime> { new(2026, 12, 22, 1, 2, 3, DateTimeKind.Unspecified) });
        await Same(1.10m);
        await Same(ConsoleColor.Red);
        await Refused(new RtFields { V = 3 });
        await Refused(new RtShown(3));
        await Refused(new BigInteger(3));
        await Refused((1, 2));

        static async Task Same<T>(T value)
            where T : notnull
        {
            Assert.Equal(value, await SaveAndReadInMemory(value));
            Assert.Equal(value, await SaveAndRead(Store().Options, value));
        }

        static async Task Refused<T>(T value)
            where T : notnull
        {
            Assert.Equal(value, await SaveAndReadInMemory(value));
            await AssertRefused(value);
        }
    }

    [Fact]
    public async Task CollectionsAndClassesThatComeBackAreStored()
    {
        await Stored(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "b", "a" });
        await Stored(new SortedSet<int> { 3, 1, 2 });
        await Stored(new Dictionary<DateTime, List<int?>> { [new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)] = [1, null] });
        await Stored(new SortedDictionary<int, string> { [2] = "b", [1] = "a" });
        await Stored<IReadOnlyList<int>>([1, 2, 3]);
        await Stored<IList<string>>(new[] { "b", "a" });
        await Stored(new Queue<int>([3, 1, 2]));
        await Stored(new int[][] { [1], [2, 3] });
        await Stored(new Uri("http://example.org/A#b"));
        await Stored(new Version(1, 2));
        await Stored(new RtLabelled { 1, 2 });
        await Stored(new RtHidden());
        await Stored<RtBase>(new RtBase { X = 1 });
        await Stored(new RtTree { Name = "a", Children = [new RtTree { Name = "b", Part = new RtReadable { V = 3 } }] });
        await Stored(new Stack<int>([1]));

        static async Task Stored<T>(T value)
            where T : notnull =>
            Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(await SaveAndRead(Store().Options, value)));
    }

    [Fact]
    public async Task ASetWithAnOrderOfItsOwnIsStoredBecauseItsElementsComeBack()
    {
        var set = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a))) { 1, 2, 3 };

        Assert.Equal([1, 2, 3], (await SaveAndRead(Store().Options, set)).Order());
    }

    [Fact]
    public async Task AMemberMarkedAsNotStoredDoesNotStopTheSave()
    {
        var value = new RtMarked { Cache = 5, Name = "x" };
        value.Run();
        value.Changed = () => value.Run();

        var back = await SaveAndRead(Store().Options, value);

        Assert.Equal("x", back.Name);
        Assert.Equal(0, back.Cache);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeToAValueThatWouldNotComeBackLeavesTheRecordAsItWas(bool inTransaction)
    {
        var (options, _) = Store();
        await SaveAndRead(options, new RtFields());
        await using (var context = new RtDb<RtHolder<RtFields>>(options))
        {
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            var row = context.Set<RtHolder<RtFields>>().Single();
            row.P = new RtFields { V = 3 };
            row.Other = "changed";
            AssertNamed(await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync()), typeof(RtFields), "P", "V");
        }

        await using var read = new RtDb<RtHolder<RtFields>>(options);
        Assert.Equal("o", read.Set<RtHolder<RtFields>>().AsNoTracking().Single().Other);
    }

    [Fact]
    public async Task ExecuteUpdateToAValueThatWouldNotComeBackIsRefused()
    {
        var (options, _) = Store();
        await SaveAndRead(options, new RtFields());
        var value = new RtFields { V = 3 };
        await using (var context = new RtDb<RtHolder<RtFields>>(options))
        {
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.Set<RtHolder<RtFields>>()
                .Where(row => row.Id == 7)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.P, value).SetProperty(row => row.Other, "changed")));
            AssertNamed(error, typeof(RtFields), "P", "V");
        }

        await using var read = new RtDb<RtHolder<RtFields>>(options);
        Assert.Equal("o", read.Set<RtHolder<RtFields>>().AsNoTracking().Single().Other);
    }

    [Fact]
    public async Task AValueInsideAComplexPropertyThatWouldNotComeBackIsRefused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<PlacedDb>()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .EnableSensitiveDataLogging()
            .Options;
        await using (var context = new PlacedDb(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtPlaced { Id = 7, Home = new RtPlace { City = "c", Spot = new RtFields { V = 3 } } });
            AssertNamed(await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync()), typeof(RtFields), "Home.Spot", "V");
        }

        await using var again = new PlacedDb(options);
        Assert.Empty(again.Set<RtPlaced>().AsNoTracking().ToList());
        again.Add(new RtPlaced { Id = 7, Home = new RtPlace { City = "c" } });
        await again.SaveChangesAsync();
    }

    private sealed class PlacedDb(DbContextOptions<PlacedDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RtPlaced>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<RtPlaced>().ComplexProperty(x => x.Home, home =>
            {
                home.Property(place => place.City);
                home.Property(place => place.Spot);
                home.Property(place => place.Tower);
            });
        }
    }

    [Fact]
    public async Task AValueThatReadsBackEqualIsStored()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtReadable>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtReadable> { Id = 1, P = new RtReadable { V = 7 } });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtReadable>>(options);
        Assert.Equal(7, read.Set<RtHolder<RtReadable>>().AsNoTracking().Single().P.V);
    }

    [Fact]
    public async Task ADefaultValueOfATypeThatCannotComeBackIsStoredBecauseNothingIsLost()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtShown>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtShown> { Id = 1 });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtShown>>(options);
        Assert.Equal(0, read.Set<RtHolder<RtShown>>().AsNoTracking().Single().P.V);
    }

    // A file written before such values were refused: it holds 5, and the value read from it shows 0.
    private static async Task<(DbContextOptions Options, string File)> StoreWithAValueThatOnlyTheFileHolds()
    {
        var (options, directory) = Store();
        await SaveAndRead(options, default(RtShown));
        var file = Directory.EnumerateFiles(directory, "7.json", SearchOption.AllDirectories).Single();
        ReplaceInFile(file, "\"V\": 0", "\"V\": 5");
        return (options, file);
    }

    private static void ReplaceInFile(string file, string old, string replacement)
    {
        var text = File.ReadAllText(file);
        Assert.Contains(old, text);
        File.WriteAllText(file, text.Replace(old, replacement, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("another property")]
    [InlineData("Update")]
    [InlineData("Update of a detached record")]
    [InlineData("ExecuteUpdate")]
    [InlineData("twice in a transaction")]
    public async Task AValueThatOnlyTheFileHoldsStaysInItWhenTheRecordIsSaved(string how)
    {
        var (options, file) = await StoreWithAValueThatOnlyTheFileHolds();
        await using (var context = new RtDb<RtHolder<RtShown>>(options))
        {
            var rows = context.Set<RtHolder<RtShown>>();
            if (how == "ExecuteUpdate")
            {
                Assert.Equal(1, await rows.Where(row => row.Id == 7)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Other, "changed")));
            }
            else if (how == "Update of a detached record")
            {
                context.Update(new RtHolder<RtShown> { Id = 7, Other = "changed" });
                Assert.Equal(1, await context.SaveChangesAsync());
            }
            else
            {
                await using var transaction = how == "twice in a transaction" ? await context.Database.BeginTransactionAsync() : null;
                var row = rows.Single();
                if (transaction is not null)
                {
                    row.Other = "first";
                    Assert.Equal(1, await context.SaveChangesAsync());
                }

                row.Other = "changed";
                if (how == "Update")
                    context.Update(row);
                Assert.Equal(1, await context.SaveChangesAsync());
                if (transaction is not null)
                    await transaction.CommitAsync();
            }
        }

        var text = File.ReadAllText(file);
        Assert.Contains("\"V\": 5", text);
        Assert.Contains("\"changed\"", text);
        await using var read = new RtDb<RtHolder<RtShown>>(options);
        Assert.Equal("changed", read.Set<RtHolder<RtShown>>().AsNoTracking().Single().Other);
    }

    [Fact]
    public async Task ANewValueThatWouldNotComeBackIsRefusedAndTheFileKeepsTheOldOne()
    {
        var (options, file) = await StoreWithAValueThatOnlyTheFileHolds();
        await using var context = new RtDb<RtHolder<RtShown>>(options);
        context.Set<RtHolder<RtShown>>().Single().P = new RtShown(3);

        AssertNamed(await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync()), typeof(RtShown), "P", "V");
        Assert.Contains("\"V\": 5", File.ReadAllText(file));
    }

    [Fact]
    public async Task AChangedValueThatComesBackIsWritten()
    {
        var (options, _) = Store();
        await SaveAndRead(options, new List<RtReadable> { new() { V = 5 } });
        await using (var context = new RtDb<RtHolder<List<RtReadable>>>(options))
        {
            context.Set<RtHolder<List<RtReadable>>>().Single().P = [new RtReadable { V = 6 }];
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<List<RtReadable>>>(options);
        Assert.Equal(6, Assert.Single(read.Set<RtHolder<List<RtReadable>>>().AsNoTracking().Single().P).V);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AValueInAComplexPropertyThatOnlyTheFileHoldsStaysInIt(bool update)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<PlacedDb>()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .EnableSensitiveDataLogging()
            .Options;
        await using (var context = new PlacedDb(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtPlaced { Id = 7, Home = new RtPlace { City = "c" } });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "7.json", SearchOption.AllDirectories).Single();
        ReplaceInFile(file, "\"V\": 0", "\"V\": 5");
        await using (var context = new PlacedDb(options))
        {
            var row = context.Set<RtPlaced>().Single();
            row.Home.City = "changed";
            if (update)
                context.Update(row);
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Contains("\"V\": 5", File.ReadAllText(file));
        Assert.Contains("\"changed\"", File.ReadAllText(file));
    }

    // The second item moves to the first place and takes its own value along, not that of the item that is gone.
    [Fact]
    public async Task AnItemOfAComplexCollectionKeepsItsOwnValueWhenAnotherIsRemoved()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<RouteDb>()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using (var context = new RouteDb(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtRoute { Id = 7, Stops = [new RtPlace { City = "a" }, new RtPlace { City = "b" }] });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "7.json", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file);
        var second = text.LastIndexOf("\"V\": 0", StringComparison.Ordinal);
        Assert.True(second > text.IndexOf("\"V\": 0", StringComparison.Ordinal));
        text = text[..second].Replace("\"V\": 0", "\"V\": 5", StringComparison.Ordinal)
            + text[second..].Replace("\"V\": 0", "\"V\": 6", StringComparison.Ordinal);
        File.WriteAllText(file, text);
        await using (var context = new RouteDb(options))
        {
            context.Set<RtRoute>().Single().Stops.RemoveAt(0);
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Contains("\"V\": 6", File.ReadAllText(file));
        Assert.DoesNotContain("\"V\": 5", File.ReadAllText(file));
    }

    private sealed class RouteDb(DbContextOptions<RouteDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RtRoute>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<RtRoute>().ComplexCollection(x => x.Stops, stop =>
            {
                stop.Property(place => place.City);
                stop.Property(place => place.Spot);
                stop.Property(place => place.Tower);
            });
        }
    }

    [Fact]
    public async Task ARecordOfTheOldLayoutIsTakenOverWithWhatOnlyItsFileHolds()
    {
        var (options, directory) = Store();
        await using (var first = new RtDb<RtOld>(options))
            await first.Database.EnsureCreatedAsync();

        Directory.CreateDirectory(Path.Combine(directory, nameof(RtOld)));
        File.WriteAllText(Path.Combine(directory, nameof(RtOld), "7.json"), "{\"Id\":7,\"P\":{\"V\":5}}");
        await using var context = new RtDb<RtOld>(options);
        await context.Database.EnsureCreatedAsync();

        var file = Directory.EnumerateFiles(Path.Combine(directory, "entities"), "7.json", SearchOption.AllDirectories).Single();
        Assert.Contains("\"V\": 5", File.ReadAllText(file));
    }

    [Fact]
    public async Task AValueThatItsConverterMakesReadableIsStored()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<ConvertedDb>()
            .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using (var context = new ConvertedDb(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtFields> { Id = 7, P = new RtFields { V = 3 } });
            await context.SaveChangesAsync();
        }

        await using var read = new ConvertedDb(options);
        Assert.Equal(3, read.Set<RtHolder<RtFields>>().AsNoTracking().Single().P.V);
    }

    private sealed class ConvertedDb(DbContextOptions<ConvertedDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RtHolder<RtFields>>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<RtHolder<RtFields>>().Property(x => x.P)
                .HasConversion(value => value.V, stored => new RtFields { V = stored });
        }
    }

    [Fact]
    public async Task AStringWithHalfOfATwoPartCharacterIsRefusedAsAValueAndAsAKey()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtText>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtText { Id = "a", Text = "a\uD800b" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using (var context = new RtDb<RtText>(options))
        {
            context.Add(new RtText { Id = "a\uD800", Text = "t" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using var read = new RtDb<RtText>(options);
        Assert.Empty(read.Set<RtText>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task AFileWithoutAPropertyKeepsWhatTheClassGivesIt()
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<int>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<int> { Id = 1, P = 5, Other = "x" });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Other\": \"x\",", "", StringComparison.Ordinal));

        await using var read = new RtDb<RtHolder<int>>(options);
        var row = read.Set<RtHolder<int>>().AsNoTracking().Single();
        Assert.Equal(5, row.P);
        Assert.Equal("o", row.Other);
    }

    public class RtLists
    {
        public int Id { get; set; }

        public List<string> L { get; set; } = [];

        public string[] A { get; set; } = [];

        public Dictionary<string, string> D { get; set; } = new();

        public char C { get; set; } = 'a';
    }

    public class RtAddress
    {
        public string City { get; set; } = "";
    }

    public class RtWithComplex
    {
        public int Id { get; set; }

        public RtAddress Home { get; set; } = new();
    }

    [Fact]
    public async Task HalfACharacterIsRefusedInsideListsArraysDictionariesAndChars()
    {
        var bad = "a\uD800b";
        foreach (var make in new Func<RtLists>[]
                 {
                     () => new RtLists { Id = 1, L = ["ok", bad] },
                     () => new RtLists { Id = 1, A = [bad] },
                     () => new RtLists { Id = 1, D = new Dictionary<string, string> { [bad] = "v" } },
                     () => new RtLists { Id = 1, D = new Dictionary<string, string> { ["k"] = bad } },
                     () => new RtLists { Id = 1, C = '\uD800' },
                 })
        {
            var (options, _) = Store();
            await using var context = new RtDb<RtLists>(options);
            await context.Database.EnsureCreatedAsync();
            context.Add(make());
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        var (okOptions, _) = Store();
        await using var ok = new RtDb<RtLists>(okOptions);
        await ok.Database.EnsureCreatedAsync();
        ok.Add(new RtLists { Id = 1, L = ["\uD83D\uDE00"], C = 'x' });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task HalfACharacterIsRefusedInsideAComplexProperty()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<ComplexDb>()
            .UseJsonColdStoreDatabase(directory)
            .Options;
        await using var context = new ComplexDb(options);
        await context.Database.EnsureCreatedAsync();
        context.Add(new RtWithComplex { Id = 1, Home = new RtAddress { City = "a\uD800" } });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("'Home'", ex.Message);
        Assert.Contains("Nothing was saved", ex.Message);
    }

    private sealed class ComplexDb(DbContextOptions<ComplexDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RtWithComplex>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<RtWithComplex>().ComplexProperty(x => x.Home);
        }
    }
}
