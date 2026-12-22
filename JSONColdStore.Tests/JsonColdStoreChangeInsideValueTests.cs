using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A change inside a list, an array, a Dictionary or a class of one's own is saved, and an unchanged one writes
// nothing. The expected value of every list case is taken from EF Core's InMemory provider in the same test.
public sealed class JsonColdStoreChangeInsideValueTests
{
    public sealed class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "n";
        public List<int>? Nums { get; set; } = [3, 1, 2];
        public int[] Arr { get; set; } = [1, 2, 3];
        public string[] Strs { get; set; } = ["a", "b"];
        public ObservableCollection<int> Obs { get; set; } = [1, 2];
        public List<int?> NullNums { get; set; } = [1, null];
        public List<int> Priv { get; private set; } = [5];
        public byte[] Blob { get; set; } = [1, 2, 3];
    }

    public sealed class Address
    {
        public string Street { get; set; } = "s";
        public int Number { get; set; } = 1;
    }

    public sealed class Holder
    {
        public int Id { get; set; }
        public Dictionary<string, int> Dict { get; set; } = new() { ["a"] = 1 };
        public Address Home { get; set; } = new();
        public JsonDocument Doc { get; set; } = JsonDocument.Parse("{\"x\":1}");
    }

    private sealed class ListContext(string? directory, string? inMemoryName, string? key = null) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (directory is null)
                options.UseInMemoryDatabase(inMemoryName!);
            else
                options.UseJsonColdStoreDatabase(directory, store =>
                {
                    store.UseFsyncOnWrite(false);
                    store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                    if (key is not null)
                        store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(key));
                });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
    }

    private sealed class HolderContext(string directory, string? key = null) : DbContext
    {
        public DbSet<Holder> Holders => Set<Holder>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                    store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(key));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Holder>().Property(holder => holder.Id).ValueGeneratedNever();
    }

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string NewDirectory() =>
        Directory.CreateTempSubdirectory("jsoncoldstore-inside-value-").FullName;

    private static string Dump(Item item) => JsonSerializer.Serialize(new
    {
        item.Id, item.Name, item.Nums, item.Arr, item.Strs, Obs = item.Obs.ToList(), item.NullNums, item.Priv, item.Blob,
    });

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var encrypted in new[] { false, true })
        {
            foreach (var name in Mutations.Keys)
                data.Add(name, encrypted);
        }

        return data;
    }

    private static readonly Dictionary<string, Action<ListContext>> Mutations = new()
    {
        ["Add"] = c => c.Items.Single().Nums!.Add(9),
        ["Remove"] = c => c.Items.Single().Nums!.Remove(1),
        ["list[0] = x"] = c => c.Items.Single().Nums![0] = 7,
        ["Clear"] = c => c.Items.Single().Nums!.Clear(),
        ["Sort"] = c => c.Items.Single().Nums!.Sort(),
        ["string[] element"] = c => c.Items.Single().Strs[0] = "z",
        ["int[] element"] = c => c.Items.Single().Arr[1] = 99,
        ["ObservableCollection add"] = c => c.Items.Single().Obs.Add(7),
        ["nullable add null"] = c => c.Items.Single().NullNums.Add(null),
        ["nullable element to null"] = c => c.Items.Single().NullNums[0] = null,
        ["byte[] element"] = c => c.Items.Single().Blob[0] = 9,
        ["list with another property"] = c =>
        {
            var item = c.Items.Single();
            item.Name = "x";
            item.Nums!.Add(9);
        },
        ["null to list"] = c => c.Items.Single().Nums = null,
        ["detached Update"] = c =>
        {
            c.Entry(c.Items.Single()).State = EntityState.Detached;
            c.Update(new Item { Id = 1, Nums = [3, 1, 2, 9] });
        },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void AChangeInsideAListOrArrayIsSavedAsInMemorySavesIt(string name, bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        var inMemory = Guid.NewGuid().ToString();
        try
        {
            string[] results = new string[2];
            for (var provider = 0; provider < 2; provider++)
            {
                ListContext New() => provider == 0 ? new ListContext(directory, null, key) : new ListContext(null, inMemory);
                using (var context = New())
                {
                    context.Items.Add(new Item { Id = 1 });
                    context.SaveChanges();
                }

                using (var context = New())
                {
                    context.Items.Single();
                    Mutations[name](context);
                    context.SaveChanges();
                }

                using (var context = New())
                    results[provider] = Dump(context.Items.Single());
            }

            Assert.Equal(results[1], results[0]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AChangeInAListWithAPrivateSetterIsSeenAndWritten()
    {
        // Reading that list back is not part of this: System.Text.Json does not set a private setter.
        var directory = NewDirectory();
        try
        {
            using (var context = new ListContext(directory, null))
            {
                context.Items.Add(new Item { Id = 1 });
                context.SaveChanges();
            }

            using (var context = new ListContext(directory, null))
            {
                context.Items.Single().Priv.Add(6);
                Assert.Equal(1, context.SaveChanges());
            }

            var record = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
            Assert.Equal([5, 6], JsonDocument.Parse(File.ReadAllText(record)).RootElement.GetProperty("Priv").EnumerateArray().Select(e => e.GetInt32()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListChangedInATransactionIsSavedAsInMemorySavesIt(bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        try
        {
            using (var context = new ListContext(directory, null, key))
            {
                context.Items.Add(new Item { Id = 1 });
                context.SaveChanges();
            }

            using (var context = new ListContext(directory, null, key))
            {
                using var transaction = context.Database.BeginTransaction();
                context.Items.Single().Nums!.Add(9);
                context.SaveChanges();
                transaction.Commit();
            }

            using var reader = new ListContext(directory, null, key);
            Assert.Equal([3, 1, 2, 9], reader.Items.Single().Nums);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NullToAListAndBackIsSavedAsInMemorySavesIt(bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        var inMemory = Guid.NewGuid().ToString();
        try
        {
            var results = new string[2];
            for (var provider = 0; provider < 2; provider++)
            {
                ListContext New() => provider == 0 ? new ListContext(directory, null, key) : new ListContext(null, inMemory);
                using (var context = New())
                {
                    context.Items.Add(new Item { Id = 1 });
                    context.SaveChanges();
                }

                using (var context = New())
                {
                    var item = context.Items.Single();
                    item.Nums = null;
                    context.SaveChanges();
                    item.Nums = [1];
                    context.SaveChanges();
                    item.Nums!.Add(2);
                    context.SaveChanges();
                }

                using (var context = New())
                    results[provider] = Dump(context.Items.Single());
            }

            Assert.Equal(results[1], results[0]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string Files(string directory) => string.Join('\n', Directory
        .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetRelativePath(directory, file)}|{new FileInfo(file).Length}|"
            + $"{new FileInfo(file).LastWriteTimeUtc.Ticks}|{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnchangedListWritesNothing(bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        try
        {
            using (var context = new ListContext(directory, null, key))
            {
                context.Items.Add(new Item { Id = 1 });
                context.SaveChanges();
            }

            Thread.Sleep(1100);
            using (var context = new ListContext(directory, null, key))
            {
                var item = context.Items.Single();
                _ = item.Nums!.Count + item.Arr.Length + item.Blob.Length;
                var before = Files(directory);

                Assert.Equal(0, context.SaveChanges());
                Assert.Equal(before, Files(directory));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    public static TheoryData<string, bool> HolderCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var encrypted in new[] { false, true })
        {
            foreach (var name in HolderMutations.Keys)
                data.Add(name, encrypted);
        }

        return data;
    }

    private static readonly Dictionary<string, (Action<Holder> Mutate, string Expected)> HolderMutations = new()
    {
        ["Dictionary add key"] = (h => h.Dict["b"] = 2, """{"a":1,"b":2}|s|1|{"x":1}"""),
        ["Dictionary change value"] = (h => h.Dict["a"] = 5, """{"a":5}|s|1|{"x":1}"""),
        ["Dictionary remove"] = (h => h.Dict.Remove("a"), """{}|s|1|{"x":1}"""),
        ["class property"] = (h => h.Home.Street = "t", """{"a":1}|t|1|{"x":1}"""),
        ["JsonDocument replaced"] = (h => h.Doc = JsonDocument.Parse("{\"y\":2}"), """{"a":1}|s|1|{"y":2}"""),
    };

    private static string Dump(Holder holder) =>
        $"{JsonSerializer.Serialize(holder.Dict)}|{holder.Home.Street}|{holder.Home.Number}|{holder.Doc.RootElement.GetRawText()}";

    [Theory]
    [MemberData(nameof(HolderCases))]
    public void AChangeInsideADictionaryOrAClassOfOneOwnIsSaved(string name, bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        try
        {
            using (var context = new HolderContext(directory, key))
            {
                context.Holders.Add(new Holder { Id = 1 });
                context.SaveChanges();
            }

            using (var context = new HolderContext(directory, key))
            {
                HolderMutations[name].Mutate(context.Holders.Single());
                Assert.Equal(1, context.SaveChanges());
            }

            using var reader = new HolderContext(directory, key);
            Assert.Equal(HolderMutations[name].Expected, Dump(reader.Holders.Single()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnchangedDictionaryOrClassWritesNothing(bool encrypted)
    {
        var directory = NewDirectory();
        var key = encrypted ? NewKey() : null;
        try
        {
            using (var context = new HolderContext(directory, key))
            {
                context.Holders.Add(new Holder { Id = 1 });
                context.SaveChanges();
            }

            Thread.Sleep(1100);
            using (var context = new HolderContext(directory, key))
            {
                var holder = context.Holders.Single();
                _ = holder.Dict.Count + holder.Home.Number;
                var before = Files(directory);

                Assert.Equal(0, context.SaveChanges());
                Assert.Equal(before, Files(directory));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
