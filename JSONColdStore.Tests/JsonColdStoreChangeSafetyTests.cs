using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Tests;

// SaveChanges may see more changes than version 0.2.0 did, never rewrite an unchanged record, and never leave out a
// save that 0.2.0 made, except of a value that would not come back from the store: that stops the save.
public sealed class JsonColdStoreChangeSafetyTests
{
    public sealed class Stamp
    {
        public int N { get; set; } = 1;
        public string Now => DateTime.UtcNow.Ticks.ToString();
        public Guid Tag { get; } = Guid.NewGuid();
    }

    public sealed class Town
    {
        public string? City { get; private set; }
        public List<string> Tags { get; set; } = [];
        public void Move(string city) => City = city;
    }

    public sealed class Strict
    {
        public Strict(int n)
        {
            if (n < 0)
                throw new ArgumentException("negative");
            N = n;
        }

        public int N { get; private set; }
        public void Set(int n) => N = n;
    }

    // equal by Id alone
    public struct Named : IEquatable<Named>
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public readonly bool Equals(Named other) => Id == other.Id;
        public override readonly bool Equals(object? obj) => obj is Named other && Equals(other);
        public override readonly int GetHashCode() => Id;
    }

    public struct Box
    {
        public List<int> L { get; set; }
    }

    public sealed class Exact
    {
        public int Id { get; set; }
        public List<DateTimeOffset> Offsets { get; set; } = [new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)];
        public DateTime[] Times { get; set; } = [new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)];
        public List<decimal> Decimals { get; set; } = [1.0m];
        public List<double> Doubles { get; set; } = [0.0];
        public Dictionary<string, decimal?> Prices { get; set; } = new() { ["a"] = 1.0m };
        public List<Named> Names { get; set; } = [new() { Id = 1, Name = "a" }];
        public List<Box> Boxes { get; set; } = [new() { L = [1] }];
    }

    public sealed class Shapes
    {
        public int Id { get; set; }
        public HashSet<string> Set { get; set; } = ["a", "b"];
        public SortedSet<int> Sorted { get; set; } = [1, 2];
        public Dictionary<string, int> Map { get; set; } = new() { ["a"] = 1, ["b"] = 2 };
        public SortedDictionary<int, string> SortedMap { get; set; } = new() { [1] = "a" };
        public List<List<int>> Nested { get; set; } = [[1]];
        public Dictionary<string, List<int>> MapOfLists { get; set; } = new() { ["a"] = [1] };
        public int[][] Jagged { get; set; } = [[1]];
        public IList<Uri> Uris { get; set; } = [new Uri("http://example.org/#a")];
        // One element: a stack reads back reversed, so only then is it the same.
        public Stack<int> Stack { get; set; } = new([1]);
    }

    public sealed class Holder
    {
        public int Id { get; set; }
        public Stamp Stamp { get; set; } = new();
        public Town Town { get; set; } = new();
        public Strict Strict { get; set; } = new(1);
    }

    public sealed class Info
    {
        public List<int> Codes { get; set; } = [1];
    }

    public sealed class Owner
    {
        public int Id { get; set; }
        public Info Info { get; set; } = new();
    }

    public sealed class Ruled
    {
        public int Id { get; set; }
        public List<int> Nums { get; set; } = [1];
    }

    private sealed class Context(string directory, string? key = null) : DbContext
    {
        public DbSet<Exact> Exacts => Set<Exact>();
        public DbSet<Shapes> Shapes => Set<Shapes>();
        public DbSet<Holder> Holders => Set<Holder>();
        public DbSet<Owner> Owners => Set<Owner>();
        public DbSet<Ruled> Ruleds => Set<Ruled>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.EnableSensitiveDataLogging().UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(key));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Exact>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Shapes>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Holder>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Owner>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Owner>().ComplexProperty(e => e.Info);
            modelBuilder.Entity<Ruled>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Ruled>().Property(e => e.Nums).Metadata.SetValueComparer(
                new ValueComparer<List<int>>((a, b) => true, v => 0, v => v));
        }
    }

    private static string Files(string directory) => string.Join('\n', Directory
        .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetRelativePath(directory, file)}|{new FileInfo(file).LastWriteTimeUtc.Ticks}|"
            + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));

    private static void InStore(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("jsoncoldstore-change-safety-").FullName;
        try
        {
            test(directory);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void Seed<T>(string directory, T entity, string? key = null)
        where T : class
    {
        using var context = new Context(directory, key);
        context.Add(entity);
        context.SaveChanges();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingChangedWritesNothing(bool encrypted) => InStore(directory =>
    {
        var key = encrypted ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null;
        using (var context = new Context(directory, key))
        {
            context.Add(new Holder { Id = 1 });
            context.Add(new Shapes { Id = 1 });
            context.Add(new Exact { Id = 1 });
            context.SaveChanges();
            var before = Files(directory);
            Assert.Equal(0, context.SaveChanges());
            Assert.Equal(before, Files(directory));
        }

        Thread.Sleep(1100);
        using (var context = new Context(directory, key))
        {
            context.Holders.Single();
            context.Shapes.Single();
            context.Exacts.Single();
            var before = Files(directory);
            Assert.Equal(0, context.SaveChanges());
            Assert.Equal(before, Files(directory));
        }
    });

    private static readonly Dictionary<string, Action<Exact>> ExactChanges = new()
    {
        ["offset, new list"] = e => e.Offsets = [e.Offsets[0].ToOffset(TimeSpan.FromHours(2))],
        ["offset, element"] = e => e.Offsets[0] = e.Offsets[0].ToOffset(TimeSpan.FromHours(2)),
        ["kind"] = e => e.Times = [DateTime.SpecifyKind(e.Times[0], DateTimeKind.Unspecified)],
        ["decimal scale"] = e => e.Decimals = [1.00m],
        ["negative zero"] = e => e.Doubles = [-0.0],
        ["decimal scale in a dictionary"] = e => e.Prices["a"] = 1.00m,
        ["struct with its own Equals, new list"] = e => e.Names = [new() { Id = 1, Name = "b" }],
        ["list of structs copied after a change inside"] = e =>
        {
            e.Boxes[0].L.Add(2);
            e.Boxes = e.Boxes.ToList();
        },
    };

    public static TheoryData<string> ExactCases()
    {
        var data = new TheoryData<string>();
        foreach (var name in ExactChanges.Keys)
            data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ExactCases))]
    public void AValueThatIsEqualButStoredDifferentlyIsSaved(string name) => InStore(directory =>
    {
        Seed(directory, new Exact { Id = 1 });
        string expected;
        using (var context = new Context(directory))
        {
            var entity = context.Exacts.Single();
            ExactChanges[name](entity);
            expected = JsonSerializer.Serialize(entity);
            Assert.Equal(1, context.SaveChanges());
        }

        using var reader = new Context(directory);
        Assert.Equal(expected, JsonSerializer.Serialize(reader.Exacts.Single()));
    });

    private static readonly Dictionary<string, Action<Shapes>> ShapeChanges = new()
    {
        ["set add"] = s => s.Set.Add("c"),
        ["sorted set remove"] = s => s.Sorted.Remove(1),
        ["dictionary value"] = s => s.Map["a"] = 9,
        ["sorted dictionary add"] = s => s.SortedMap[2] = "b",
        ["nested list"] = s => s.Nested[0].Add(2),
        ["list in a dictionary"] = s => s.MapOfLists["a"].Add(2),
        ["jagged array"] = s => s.Jagged[0][0] = 2,
        ["uri fragment"] = s => s.Uris[0] = new Uri("http://example.org/#b"),
        ["new stack"] = s => s.Stack = new Stack<int>([4]),
    };

    public static TheoryData<string> ShapeCases()
    {
        var data = new TheoryData<string>();
        foreach (var name in ShapeChanges.Keys)
            data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ShapeCases))]
    public void AChangeInACollectionOfBuiltInValuesIsSaved(string name) => InStore(directory =>
    {
        Seed(directory, new Shapes { Id = 1 });
        string expected;
        using (var context = new Context(directory))
        {
            var entity = context.Shapes.Single();
            ShapeChanges[name](entity);
            expected = Content(entity);
            Assert.Equal(1, context.SaveChanges());
            Assert.Equal(0, context.SaveChanges());
        }

        using var reader = new Context(directory);
        var read = reader.Shapes.Single();
        if (name == "new stack")
            Assert.Equal(new[] { 4 }, read.Stack.ToArray());
        else
            Assert.Equal(expected, Content(read));
    });

    private static string Content(Shapes s) => JsonSerializer.Serialize(
        new { s.Set, s.Sorted, s.Map, s.SortedMap, s.Nested, s.MapOfLists, s.Jagged, s.Uris });

    [Fact]
    public void AChangeInAClassOfOneOwnIsSavedWithWhatItsPrivateSettersHold() => InStore(directory =>
    {
        var holder = new Holder { Id = 1 };
        holder.Town.Move("Split");
        Seed(directory, holder);
        using (var context = new Context(directory))
        {
            context.Holders.Single().Town.Tags.Add("x");
            Assert.Equal(1, context.SaveChanges());
        }

        using var reader = new Context(directory);
        var town = reader.Holders.Single().Town;
        Assert.Equal("Split", town.City);
        Assert.Equal(["x"], town.Tags);
    });

    [Fact]
    public void AValueThatItsOwnConstructorRefusesStopsTheSaveInsteadOfMakingTheRecordUnreadable() => InStore(directory =>
    {
        var holder = new Holder { Id = 1 };
        holder.Strict.Set(-1);
        using (var context = new Context(directory))
        {
            context.Add(holder);
            var error = Assert.Throws<DbUpdateException>(() => context.SaveChanges());
            Assert.Contains("'Strict'", error.Message);
            Assert.Contains(typeof(Strict).FullName!, error.Message);
            Assert.Contains("key 1", error.Message);
            Assert.Contains("Nothing was saved", error.Message);
        }

        using var reader = new Context(directory);
        Assert.Empty(reader.Holders.ToList());
    });

    [Fact]
    public void AChangeInAListInsideAComplexPropertyIsSaved() => InStore(directory =>
    {
        Seed(directory, new Owner { Id = 1 });
        using (var context = new Context(directory))
        {
            context.Owners.Single().Info.Codes.Add(2);
            Assert.Equal(1, context.SaveChanges());
        }

        using var reader = new Context(directory);
        Assert.Equal([1, 2], reader.Owners.Single().Info.Codes);
    });

    [Fact]
    public void AComparerOfTheUsersOwnWins() => InStore(directory =>
    {
        Seed(directory, new Ruled { Id = 1 });
        using var context = new Context(directory);
        context.Ruleds.Single().Nums.Add(2);
        Assert.Equal(0, context.SaveChanges());
    });
}
