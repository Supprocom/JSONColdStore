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
    public Task AStructWithOnlyAGetOnlyPropertyIsRefusedAtSave() => AssertRefused(new RtGetOnly(3), "V");

    [Fact]
    public Task AStructWithFieldsIsRefusedAtSave() => AssertRefused(new RtFields { V = 3 }, "V");

    [Fact]
    public Task ATupleIsRefusedAtSave() => AssertRefused((1, "a"));

    [Fact]
    public Task ADerivedValueInABaseTypedPropertyIsRefusedAtSave() => AssertRefused<RtBase>(new RtDerived { X = 1, Y = 2 });

    [Fact]
    public Task AClassWithAValueThatItNeverShowsIsRefusedAtSave() => AssertRefused(new RtHidden().With(3), "_v");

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
        await Same(new List<int> { 3, 1, 2 });
        await Same(new[] { 1.5, -0.0, double.MaxValue });
        await Same(new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567));
        await Same(new DateTime(2026, 7, 22, 1, 2, 3, DateTimeKind.Local));
        await Same(new List<DateTime> { new(2026, 12, 22, 1, 2, 3, DateTimeKind.Unspecified) });
        await Same(1.10m);
        await Same(ConsoleColor.Red);
        await Refused(new RtFields { V = 3 });
        await Refused(new RtGetOnly(3));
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
        await using (var context = new RtDb<RtHolder<RtGetOnly>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtGetOnly> { Id = 1 });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtGetOnly>>(options);
        Assert.Equal(0, read.Set<RtHolder<RtGetOnly>>().AsNoTracking().Single().P.V);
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
