using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Every expected value is what EF Core's in-memory provider returns for the same data and the same query.
public sealed class JsonColdStoreOwnedTypeTests
{
    public class OPart
    {
        public string? Code { get; set; }
        public string? Note { get; set; }
        public bool IsBig { get; set; }
        public int N { get; set; }
        public string? Name { get; set; }
        public int? Maybe { get; set; }
    }

    public class ODef { public string? V { get; set; } }
    public class OTag { public string Name { get; set; } = ""; }
    public class ODto { public int N { get; set; } }
    public class OItem { public string Sku { get; set; } = ""; public int Qty { get; set; } }
    public class ONum { public int No { get; set; } public string V { get; set; } = ""; }
    public class OLine { public string Text { get; set; } = ""; }
    public class OInner { public string? Deep { get; set; } }
    public class OOuter { public string? Tag { get; set; } public OInner? Inner { get; set; } }
    public class OAddr { public string? Street { get; set; } }
    public class OSecret
    {
        public string Code { get; private set; } = "";
        public OSecret() { }
        public OSecret(string code) { Code = code; }
        public void Change(string code) { Code = code; }
    }

    public class OOwner
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public OPart? Part { get; set; }
        public List<OItem> Items { get; set; } = new();
        public List<OLine> Lines { get; set; } = new();
        public List<ONum> Nums { get; set; } = new();
        public OOuter? Nested { get; set; }
        public OAddr? Home { get; set; }
        public OAddr? Work { get; set; }
        public OPart Req { get; set; } = new();
        public ODef? Def { get; set; } = new();
        public OSecret? Secret { get; private set; }
        private readonly List<OTag> _tags = new();
        public IReadOnlyList<OTag> Tags => _tags;
        public void AddTag(string name) => _tags.Add(new OTag { Name = name });
        public void SetSecret(OSecret? secret) { Secret = secret; }
    }

    public sealed class OCtx(DbContextOptions options) : DbContext(options)
    {
        public DbSet<OOwner> Owners => Set<OOwner>();

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<OOwner>(x =>
            {
                x.HasKey(y => y.Id);
                x.OwnsOne(y => y.Part);
                x.OwnsOne(y => y.Req);
                x.OwnsOne(y => y.Def);
                x.Navigation(y => y.Req).IsRequired();
                x.OwnsMany(y => y.Items, i =>
                {
                    i.WithOwner().HasForeignKey("OwnerId");
                    i.HasKey("OwnerId", "Sku");
                });
                x.OwnsMany(y => y.Lines, l =>
                {
                    l.WithOwner().HasForeignKey("OwnerId");
                    l.HasKey("OwnerId", "Text");
                });
                x.OwnsMany(y => y.Nums, l =>
                {
                    l.WithOwner().HasForeignKey("OwnerId");
                    l.HasKey("OwnerId", "No");
                });
                x.OwnsMany(y => y.Tags, t =>
                {
                    t.WithOwner().HasForeignKey("OwnerId");
                    t.HasKey("OwnerId", "Name");
                });
                x.OwnsOne(y => y.Nested, n => n.OwnsOne(z => z.Inner));
                x.OwnsOne(y => y.Home);
                x.OwnsOne(y => y.Work);
                x.OwnsOne(y => y.Secret);
            });
        }
    }

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private sealed class Store(string kind, string path) : IDisposable
    {
        public string Kind { get; } = kind;
        public string Path { get; } = path;

        public OCtx Open()
        {
            var builder = new DbContextOptionsBuilder();
            if (Kind == "mem")
                builder.UseInMemoryDatabase(Path);
            else
            {
                builder.UseJsonColdStoreDatabase(Path, o =>
                {
                    o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                    if (Kind == "enc")
                        o.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Key));
                });
            }

            return new OCtx(builder.Options);
        }

        public void Dispose()
        {
            if (Kind != "mem" && Directory.Exists(Path))
                Directory.Delete(Path, true);
        }
    }

    private static Store Seeded(string kind)
    {
        var path = kind == "mem"
            ? "mem-" + Guid.NewGuid().ToString("N")
            : Directory.CreateTempSubdirectory("jcs-owned-").FullName;
        var store = new Store(kind, path);
        using var c = store.Open();
        c.Owners.AddRange(
            new OOwner
            {
                Id = "o1", Name = "n1", Part = new OPart { Code = "P1", Note = "pn", IsBig = true, N = 5, Name = "abcd", Maybe = 3 },
                Items = { new OItem { Sku = "a", Qty = 1 }, new OItem { Sku = "b", Qty = 2 } },
                Lines = { new OLine { Text = "l1" }, new OLine { Text = "l2" } },
                Nums = Enumerable.Range(1, 12).Select(n => new ONum { No = n, V = "v" + n }).ToList(),
                Nested = new OOuter { Tag = "T", Inner = new OInner { Deep = "D" } },
                Home = new OAddr { Street = "h1" }, Work = new OAddr { Street = "w1" },
                Req = new OPart { Code = "R1" }, Def = new ODef { V = "d1" },
            },
            new OOwner { Id = "o2", Name = "n2", Def = null, Home = new OAddr { Street = "h2" }, Work = new OAddr { Street = "w2" }, Req = new OPart { Code = "R2" } },
            new OOwner
            {
                Id = "o3", Name = "n3", Part = new OPart { Code = "P3", IsBig = false, N = -2, Name = "ab", Maybe = null },
                Items = { new OItem { Sku = "a", Qty = 5 }, new OItem { Sku = "c", Qty = 3 }, new OItem { Sku = "d", Qty = 4 } },
                Nested = new OOuter { Tag = "T3" }, Work = new OAddr { Street = "w3" }, Req = new OPart { Code = "R3" },
            });
        c.Owners.Local.First(x => x.Id == "o1").SetSecret(new OSecret("s1"));
        c.Owners.Local.First(x => x.Id == "o1").AddTag("t1");
        c.Owners.Local.First(x => x.Id == "o1").AddTag("t2");
        c.SaveChanges();
        return store;
    }

    private static string Render(object? value) => JsonSerializer.Serialize(value);

    private static readonly Dictionary<string, Func<IQueryable<OOwner>, object?>> Cells = new()
    {
        ["all"] = q => q.OrderBy(x => x.Id).ToList(),
        ["unordered"] = q => q.ToList(),
        ["where-part-code"] = q => q.Where(x => x.Part!.Code == "P1").ToList(),
        ["where-part-code-none"] = q => q.Where(x => x.Part!.Code == "ZZZ").ToList(),
        ["where-part-null"] = q => q.Where(x => x.Part == null).Select(x => x.Id).ToList(),
        ["where-items-any"] = q => q.Where(x => x.Items.Any(i => i.Sku == "a")).Select(x => x.Id).ToList(),
        ["where-items-any-c"] = q => q.Where(x => x.Items.Any(i => i.Sku == "c")).ToList(),
        ["where-items-count"] = q => q.Where(x => x.Items.Count > 1).Select(x => x.Id).ToList(),
        ["where-items-all"] = q => q.Where(x => x.Items.All(i => i.Qty > 1)).Select(x => x.Id).ToList(),
        ["where-nested-deep"] = q => q.Where(x => x.Nested!.Inner!.Deep == "D").ToList(),
        ["where-nested-tag"] = q => q.Where(x => x.Nested!.Tag == "T3").ToList(),
        ["where-home"] = q => q.Where(x => x.Home!.Street == "h1").ToList(),
        ["where-work"] = q => q.Where(x => x.Work!.Street == "w3").ToList(),
        ["where-req"] = q => q.Where(x => x.Req.Code == "R2").ToList(),
        ["where-secret"] = q => q.Where(x => x.Secret!.Code == "s1").ToList(),
        ["where-lines"] = q => q.Where(x => x.Lines.Any(l => l.Text == "l2")).ToList(),
        ["where-isbig"] = q => q.Where(x => x.Part!.IsBig).Select(x => x.Id).ToList(),
        ["where-not-isbig"] = q => q.Where(x => !x.Part!.IsBig).Select(x => x.Id).ToList(),
        ["where-n-plus"] = q => q.Where(x => x.Part!.N + 1 > 2).Select(x => x.Id).ToList(),
        ["where-n-lt"] = q => q.Where(x => x.Part!.N < 3).Select(x => x.Id).ToList(),
        ["where-abs"] = q => q.Where(x => Math.Abs(x.Part!.N) > 1).Select(x => x.Id).ToList(),
        ["where-name-length"] = q => q.Where(x => x.Part!.Name!.Length > 2).Select(x => x.Id).ToList(),
        ["where-name-startswith"] = q => q.Where(x => x.Part!.Name!.StartsWith("ab")).Select(x => x.Id).ToList(),
        ["where-cond"] = q => q.Where(x => (x.Part!.IsBig ? x.Part.N : 0) > 1).Select(x => x.Id).ToList(),
        ["where-maybe-hasvalue"] = q => q.Where(x => x.Part!.Maybe.HasValue).Select(x => x.Id).ToList(),
        ["where-maybe-gt"] = q => q.Where(x => x.Part!.Maybe > 2).Select(x => x.Id).ToList(),
        ["select-dto"] = q => q.OrderBy(x => x.Id).Select(x => new ODto { N = x.Part!.N }).ToList(),
        ["select-n-nullable"] = q => q.OrderBy(x => x.Id).Select(x => (int?)x.Part!.N).ToList(),
        ["where-tags"] = q => q.Where(x => x.Tags.Any(t => t.Name == "t2")).Select(x => x.Id).ToList(),
        ["where-and-abs"] = q => q.Where(x => x.Part!.IsBig && Math.Abs(x.Part.N) > 2).Select(x => x.Id).ToList(),
        ["where-or-abs"] = q => q.Where(x => x.Part!.IsBig || Math.Abs(x.Part.N) > 2).Select(x => x.Id).ToList(),
        ["where-def"] = q => q.Where(x => x.Def!.V == "d1").Select(x => x.Id).ToList(),
        ["orderby-part-code"] = q => q.OrderBy(x => x.Part!.Code).Select(x => x.Id).ToList(),
        ["orderbydesc-part-code"] = q => q.OrderByDescending(x => x.Part!.Code).ThenBy(x => x.Id).Select(x => x.Id).ToList(),
        ["select-part-code"] = q => q.OrderBy(x => x.Id).Select(x => x.Part!.Code).ToList(),
        ["select-anon"] = q => q.OrderBy(x => x.Id).Select(x => new { x.Id, x.Part!.Code }).ToList(),
        ["select-part"] = q => q.OrderBy(x => x.Id).Select(x => x.Part).ToList(),
        ["select-items-count"] = q => q.OrderBy(x => x.Id).Select(x => x.Items.Count).ToList(),
        ["select-items"] = q => q.OrderBy(x => x.Id).Select(x => x.Items).ToList(),
        ["select-nested-deep"] = q => q.OrderBy(x => x.Id).Select(x => x.Nested!.Inner!.Deep).ToList(),
        ["count-filter"] = q => q.Count(x => x.Part!.Code == "P1"),
        ["count-items-filter"] = q => q.Count(x => x.Items.Any(i => i.Qty > 2)),
        ["count"] = q => q.Count(),
        ["any-filter"] = q => q.Any(x => x.Part!.Code == "P3"),
        ["any-filter-none"] = q => q.Any(x => x.Part!.Code == "ZZ"),
        ["first"] = q => q.OrderBy(x => x.Id).First(x => x.Part!.Code != null),
        ["single"] = q => q.Single(x => x.Id == "o1"),
        ["single-part"] = q => q.Single(x => x.Part!.Code == "P3"),
        ["skip-take"] = q => q.OrderBy(x => x.Id).Skip(1).Take(1).ToList(),
        ["skip-take-part"] = q => q.OrderBy(x => x.Part!.Code).ThenBy(x => x.Id).Skip(1).Take(1).Select(x => x.Id).ToList(),
        ["include-part"] = q => q.Include(x => x.Part).OrderBy(x => x.Id).ToList(),
        ["include-all"] = q => q.Include(x => x.Part).Include(x => x.Items).Include(x => x.Nested).Include(x => x.Home).OrderBy(x => x.Id).ToList(),
        ["include-nested-inner"] = q => q.Include(x => x.Nested!.Inner).OrderBy(x => x.Id).ToList(),
    };

    // xunit runs the tests of one class one after another, so the cells and changes are shared out among four classes.
    public static IEnumerable<object[]> CellsOf(int part) => AllCells().Where((_, index) => index % 4 == part);

    public static IEnumerable<object[]> MutationsOf(int part) => Mutations().Where((_, index) => index % 4 == part);

    public sealed class Part2
    {
        [Theory]
        [MemberData(nameof(CellsOf), 1, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void QueryAnswersLikeInMemory(string cell, string tracking) => CheckCell(cell, tracking);

        [Theory]
        [MemberData(nameof(MutationsOf), 1, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void SavedChangesAreReadBackLikeInMemory(string kind, string mutation) => CheckMutation(kind, mutation);
    }

    public sealed class Part3
    {
        [Theory]
        [MemberData(nameof(CellsOf), 2, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void QueryAnswersLikeInMemory(string cell, string tracking) => CheckCell(cell, tracking);

        [Theory]
        [MemberData(nameof(MutationsOf), 2, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void SavedChangesAreReadBackLikeInMemory(string kind, string mutation) => CheckMutation(kind, mutation);
    }

    public sealed class Part4
    {
        [Theory]
        [MemberData(nameof(CellsOf), 3, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void QueryAnswersLikeInMemory(string cell, string tracking) => CheckCell(cell, tracking);

        [Theory]
        [MemberData(nameof(MutationsOf), 3, MemberType = typeof(JsonColdStoreOwnedTypeTests))]
        public void SavedChangesAreReadBackLikeInMemory(string kind, string mutation) => CheckMutation(kind, mutation);
    }

    private static TheoryData<string, string> AllCells()
    {
        var data = new TheoryData<string, string>();
        foreach (var name in Cells.Keys)
        {
            data.Add(name, "track");
            data.Add(name, "notrack");
        }

        return data;
    }

    // byId: an encrypted store's file names don't show the keys, so an unordered query gives no key order there.
    private static string Outcome(Store store, string cell, string tracking, bool byId = false)
    {
        try
        {
            using var c = store.Open();
            IQueryable<OOwner> q = tracking == "track" ? c.Owners : c.Owners.AsNoTracking();
            return Render(Cells[cell](byId ? q.OrderBy(x => x.Id) : q));
        }
        catch (Exception e)
        {
            return "EXC " + e.GetType().Name + " " + e.Message.Replace("\n", " ");
        }
    }

    [Theory]
    [MemberData(nameof(CellsOf), 0)]
    public void QueryAnswersLikeInMemory(string cell, string tracking) => CheckCell(cell, tracking);

    private static void CheckCell(string cell, string tracking)
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        var expected = Outcome(mem, cell, tracking);
        var actual = Outcome(jcs, cell, tracking);
        if (expected.StartsWith("EXC"))
        {
            // InMemory stops: JSONColdStore stops too, or answers; it never fails with a NullReferenceException.
            Assert.DoesNotContain("NullReferenceException", actual);
            return;
        }

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EncryptedStoreAnswersLikeInMemory()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("enc");
        foreach (var cell in new[] { "all", "where-part-code", "where-items-any", "where-nested-deep", "select-part-code", "include-all" })
            Assert.Equal(Outcome(mem, cell, "track", byId: true), Outcome(jcs, cell, "track", byId: true));
    }

    [Fact]
    public void FindLoadsOwnedObjects()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        using var m = mem.Open();
        using var j = jcs.Open();
        Assert.Equal(Render(m.Owners.Find("o1")), Render(j.Owners.Find("o1")));
        Assert.Equal(Render(m.Owners.Find("o3")), Render(j.Owners.Find("o3")));
        Assert.Null(j.Owners.Find("zz"));
    }

    [Fact]
    public async Task DirectReadsLoadOwnedObjects()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        using var m = mem.Open();
        using var j = jcs.Open();
        var expected = Render(m.Owners.AsNoTracking().OrderBy(x => x.Id).ToList());
        var scanned = (await j.Database.ScanJsonColdStoreAsync<OOwner>()).OrderBy(x => x.Id).ToList();
        Assert.Equal(expected, Render(scanned));
        var one = await j.Database.ReadJsonColdStoreAsync<OOwner>("o1");
        Assert.Equal(Render(m.Owners.AsNoTracking().Single(x => x.Id == "o1")), Render(one));
    }

    [Fact]
    public void ExecuteUpdateFiltersOnOwnedProperties()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        static int Run(Store s)
        {
            using var c = s.Open();
            return c.Owners.Where(x => x.Part!.Code == "P3").ExecuteUpdate(u => u.SetProperty(x => x.Name, "changed"));
        }

        // InMemory has no ExecuteUpdate: the expected result is the same update applied to what InMemory holds.
        string Names(Store s) { using var c = s.Open(); return Render(c.Owners.AsNoTracking().OrderBy(x => x.Id).ToList()); }
        List<OOwner> expected;
        using (var c = mem.Open())
        {
            expected = c.Owners.AsNoTracking().OrderBy(x => x.Id).ToList();
            foreach (var owner in expected.Where(x => x.Part?.Code == "P3"))
                owner.Name = "changed";
        }

        Assert.Equal(1, Run(jcs));
        Assert.Equal(Render(expected), Names(jcs));
    }

    private static TheoryData<string, string> Mutations()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "jcs", "enc" })
            foreach (var m in new[] { "name", "part-inplace", "part-replace", "part-null", "item-remove", "item-add", "item-change", "item-replace-list",
                "nested-inplace", "nested-replace", "home-change", "work-replace", "req-change", "secret-change", "remove-owner", "remove-owner-addback", "line-add" })
                data.Add(kind, m);
        return data;
    }

    private static void Mutate(OCtx c, string mutation)
    {
        var o = c.Owners.Single(x => x.Id == "o1");
        switch (mutation)
        {
            case "name": o.Name = "changed"; break;
            case "part-inplace": o.Part!.Code = "P9"; break;
            case "part-replace": o.Part = new OPart { Code = "P2", Note = "new" }; break;
            case "part-null": o.Part = null; break;
            case "item-remove": o.Items.RemoveAt(0); break;
            case "item-add": o.Items.Add(new OItem { Sku = "z", Qty = 9 }); break;
            case "item-change": o.Items[1].Qty = 77; break;
            case "item-replace-list": o.Items = new List<OItem> { new() { Sku = "q", Qty = 1 } }; break;
            case "nested-inplace": o.Nested!.Inner!.Deep = "D2"; break;
            case "nested-replace": o.Nested = new OOuter { Tag = "T2", Inner = new OInner { Deep = "X" } }; break;
            case "home-change": o.Home!.Street = "h9"; break;
            case "work-replace": o.Work = new OAddr { Street = "w9" }; break;
            case "req-change": o.Req.Code = "R9"; break;
            case "secret-change": o.Secret!.Change("s9"); break;
            case "remove-owner": c.Owners.Remove(o); break;
            case "remove-owner-addback":
                c.Owners.Remove(o);
                c.SaveChanges();
                c.Owners.Add(new OOwner { Id = "o1", Name = "again", Req = new OPart { Code = "RA" }, Items = { new OItem { Sku = "n", Qty = 1 } } });
                break;
            case "line-add": o.Lines.Add(new OLine { Text = "l3" }); break;
        }

        c.SaveChanges();
    }

    [Theory]
    [MemberData(nameof(MutationsOf), 0)]
    public void SavedChangesAreReadBackLikeInMemory(string kind, string mutation) => CheckMutation(kind, mutation);

    private static void CheckMutation(string kind, string mutation)
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded(kind);
        using (var c = mem.Open()) Mutate(c, mutation);
        using (var c = jcs.Open()) Mutate(c, mutation);
        // A new context reads the store again: no tracked object helps.
        string Read(Store s) { using var c = s.Open(); return Render(c.Owners.AsNoTracking().OrderBy(x => x.Id).ToList()); }
        Assert.Equal(Read(mem), Read(jcs));
        // Read tracked, then a save with no change writes nothing.
        using (var c = jcs.Open())
        {
            var tracked = c.Owners.OrderBy(x => x.Id).ToList();
            Assert.Equal(0, c.SaveChanges());
            Assert.Equal(Render(tracked), Read(jcs));
        }

        if (mutation == "remove-owner" && kind == "jcs")
        {
            // Nothing of the removed owner is left in any record file.
            var leftovers = Directory.EnumerateFiles(jcs.Path, "*.json", SearchOption.AllDirectories)
                .Where(f => f.Contains("records") && File.ReadAllText(f).Contains("\"o1\""))
                .ToList();
            Assert.Empty(leftovers);
        }
    }

    [Fact]
    public void TrackedQueryTracksTheOwnedObjectsLikeInMemory()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        string States(Store s)
        {
            using var c = s.Open();
            _ = c.Owners.OrderBy(x => x.Id).ToList();
            return string.Join(",", c.ChangeTracker.Entries().Select(e => e.Metadata.ShortName() + ":" + e.State).OrderBy(x => x, StringComparer.Ordinal));
        }

        Assert.Equal(States(mem), States(jcs));
        using var c = jcs.Open();
        _ = c.Owners.AsNoTracking().ToList();
        Assert.Empty(c.ChangeTracker.Entries());
    }

    [Fact]
    public void AnOwnerAlreadyTrackedKeepsItsOwnedObjects()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        string Run(Store s)
        {
            using var c = s.Open();
            var first = c.Owners.Single(x => x.Id == "o1");
            first.Part!.Code = "edited";
            var again = c.Owners.Where(x => x.Id == "o1").ToList();
            return Render(again) + "|" + ReferenceEquals(first, again[0]);
        }

        Assert.Equal(Run(mem), Run(jcs));
    }

    [Fact]
    public void ANavigationWithoutASetterIsLoadedAndSaved()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        string Tags(Store s) { using var c = s.Open(); return string.Join(",", c.Owners.Single(x => x.Id == "o1").Tags.Select(t => t.Name)); }
        Assert.Equal("t1,t2", Tags(mem));
        Assert.Equal("t1,t2", Tags(jcs));
        using (var c = jcs.Open()) { c.Owners.Single(x => x.Id == "o1").AddTag("t3"); c.SaveChanges(); }
        Assert.Equal("t1,t2,t3", Tags(jcs));
    }

    [Fact]
    public void AnOwnerRemovedByAStubTakesItsOwnedRecordsWithIt()
    {
        using var jcs = Seeded("jcs");
        using (var c = jcs.Open())
        {
            c.Owners.Remove(new OOwner { Id = "o1" });
            c.SaveChanges();
        }

        var left = Directory.EnumerateFiles(jcs.Path, "*.json", SearchOption.AllDirectories)
            .Where(f => f.Contains("records") && File.ReadAllText(f).Contains("\"o1\"")).ToList();
        Assert.Empty(left);
        using var read = jcs.Open();
        Assert.Equal(new[] { "o2", "o3" }, read.Owners.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).ToArray());
        Assert.Equal(3, read.Owners.AsNoTracking().Single(x => x.Id == "o3").Items.Count);
    }

    [Fact]
    public void AnInsertedOwnerStartsWithNoOwnedRecordsOfItsKey()
    {
        using var jcs = Seeded("jcs");
        // The owner's own record goes, as an older version leaves it: the owned records stay.
        var ownerFolder = Directory.EnumerateDirectories(Path.Combine(jcs.Path, "entities"))
            .Single(d => File.Exists(Path.Combine(d, "records", "o1.json")) && File.ReadAllText(Path.Combine(d, "records", "o1.json")).Contains("\"Id\""));
        File.Delete(Path.Combine(ownerFolder, "records", "o1.json"));
        using (var c = jcs.Open())
        {
            c.Owners.Add(new OOwner { Id = "o1", Name = "again", Req = new OPart { Code = "RA" } });
            c.SaveChanges();
        }

        using var read = jcs.Open();
        var again = read.Owners.AsNoTracking().Single(x => x.Id == "o1");
        Assert.Null(again.Part);
        Assert.Empty(again.Items);
        Assert.Empty(again.Nums);
        Assert.Null(again.Nested);
        Assert.Equal("RA", again.Req.Code);
    }

    [Fact]
    public void OwnedCollectionIsInKeyOrderAsNumbers()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        string Nums(Store s) { using var c = s.Open(); return string.Join(",", c.Owners.AsNoTracking().Single(x => x.Id == "o1").Nums.Select(n => n.No)); }
        Assert.Equal("1,2,3,4,5,6,7,8,9,10,11,12", Nums(mem));
        Assert.Equal(Nums(mem), Nums(jcs));
    }

    public class GItem { public string Name { get; set; } = ""; }
    public class GOwner { public string Id { get; set; } = ""; public List<GItem> Items { get; set; } = new(); }
    public sealed class GCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<GOwner>(x =>
            {
                x.HasKey(y => y.Id);
                x.OwnsMany(y => y.Items, i => { i.WithOwner().HasForeignKey("OwnerId"); i.Property<Guid>("Id"); i.HasKey("Id"); });
            });
    }

    [Fact]
    public void ItemsWithAGeneratedGuidKeyKeepWorking()
    {
        var path = Directory.CreateTempSubdirectory("jcs-guid-").FullName;
        try
        {
            GCtx Open() => new(new DbContextOptionsBuilder().UseJsonColdStoreDatabase(path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options);
            using (var c = Open())
            {
                c.Add(new GOwner { Id = "o1", Items = { new GItem { Name = "a" }, new GItem { Name = "b" } } });
                c.SaveChanges();
            }

            using (var c = Open())
            {
                var owner = c.Set<GOwner>().Single();
                owner.Items.Add(new GItem { Name = "c" });
                c.SaveChanges();
            }

            using (var c = Open())
                Assert.Equal(new[] { "a", "b", "c" }, c.Set<GOwner>().Single().Items.Select(i => i.Name).OrderBy(n => n).ToArray());
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    private static int Saved(Store s, Action<OCtx> change, bool inTransaction = false)
    {
        using var c = s.Open();
        change(c);
        if (!inTransaction)
            return c.SaveChanges();

        using var transaction = c.Database.BeginTransaction();
        var saved = c.SaveChanges();
        transaction.Commit();
        return saved;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveChangesCountsOnlyTheEntriesOfTheApp(bool inTransaction)
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        void Stub(OCtx c) => c.Owners.Remove(new OOwner { Id = "o1" });
        void Loaded(OCtx c) => c.Owners.Remove(c.Owners.Single(x => x.Id == "o3"));
        Assert.Equal(Saved(mem, Stub), Saved(jcs, Stub, inTransaction));
        Assert.Equal(Saved(mem, Loaded), Saved(jcs, Loaded, inTransaction));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingAStubAndAddingAnOwnerOfTheSameKeyInOneSaveStartsWithoutTheOldOwnedRecords(bool inTransaction)
    {
        using var jcs = Seeded("jcs");
        Saved(jcs, c =>
        {
            c.Owners.Remove(new OOwner { Id = "o3" });
            c.Owners.Add(new OOwner { Id = "o3", Name = "new", Req = new OPart { Code = "RN" } });
        }, inTransaction);
        using var read = jcs.Open();
        var again = read.Owners.AsNoTracking().Single(x => x.Id == "o3");
        Assert.Equal("new", again.Name);
        Assert.Null(again.Part);
        Assert.Empty(again.Items);
        Assert.Null(again.Nested);
        Assert.Null(again.Work);
    }

    [Fact]
    public void ExecuteDeleteAndExecuteUpdateOnOwnedValuesAreRightOrStop()
    {
        using var jcs = Seeded("jcs");
        string Files() => string.Join("|", Directory.EnumerateFiles(jcs.Path, "*.json", SearchOption.AllDirectories)
            .Where(f => f.Contains("records")).OrderBy(f => f).Select(f => Path.GetFileName(f) + File.ReadAllText(f).Length));
        var before = Files();
        using (var c = jcs.Open())
            Assert.ThrowsAny<Exception>(() => c.Owners.Where(x => x.Part!.Code == "P3").ExecuteDelete());
        Assert.Equal(before, Files());
        using (var c = jcs.Open())
        {
            try
            {
                c.Owners.ExecuteUpdate(u => u.SetProperty(x => x.Part!.Code, "z"));
            }
            catch (Exception)
            {
                Assert.Equal(before, Files());
                return;
            }
        }

        using var read = jcs.Open();
        Assert.Equal(new[] { "z", null, "z" }, read.Owners.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Part!.Code).ToArray());
    }

    [Fact]
    public void ADefaultOwnedObjectThatWasNeverStoredReadsAndSavesLikeInMemory()
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded("jcs");
        string Run(Store s)
        {
            string tracked;
            using (var c = s.Open())
            {
                var o2 = c.Owners.Single(x => x.Id == "o2");
                tracked = string.Join(",", c.ChangeTracker.Entries().Where(e => e.Metadata.ShortName() == "ODef").Select(e => e.State));
                tracked += "|" + (o2.Def is null ? "null" : "default");
                if (o2.Def is not null)
                    o2.Def.V = "changed";
                tracked += "|" + c.SaveChanges();
            }

            using var read = s.Open();
            return tracked + "|" + Render(read.Owners.AsNoTracking().Single(x => x.Id == "o2").Def);
        }

        Assert.Equal(Run(mem), Run(jcs));
    }

    public class XItem { public string Code { get; set; } = ""; }
    public class XOwner { public string Id { get; set; } = ""; public List<XItem> Items { get; set; } = new(); public List<XItem> Swapped { get; set; } = new(); }
    public sealed class XCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<XOwner>(x =>
            {
                x.HasKey(y => y.Id);
                x.OwnsMany(y => y.Items, i => { i.WithOwner().HasForeignKey("OwnerId"); i.HasKey("OwnerId", "Code"); });
                x.OwnsMany(y => y.Swapped, i => { i.WithOwner().HasForeignKey("OwnerId"); i.HasKey("Code", "OwnerId"); });
            });
    }

    [Fact]
    public void OwnedItemsAreFoundWhateverTheOwnerKeyAndTheOrderOfTheirKeyParts()
    {
        var memName = "x-" + Guid.NewGuid().ToString("N");
        var path = Directory.CreateTempSubdirectory("jcs-x-").FullName;
        try
        {
            XCtx OpenMem() => new(new DbContextOptionsBuilder().UseInMemoryDatabase(memName).Options);
            XCtx OpenJcs() => new(new DbContextOptionsBuilder().UseJsonColdStoreDatabase(path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options);
            foreach (var open in new Func<XCtx>[] { OpenMem, OpenJcs })
            {
                using var c = open();
                c.AddRange(
                    new XOwner { Id = "a", Items = { new XItem { Code = "1" }, new XItem { Code = "2" } }, Swapped = { new XItem { Code = "s1" } } },
                    new XOwner { Id = "a\u001Fb", Items = { new XItem { Code = "3" } }, Swapped = { new XItem { Code = "s2" }, new XItem { Code = "s3" } } },
                    new XOwner { Id = "b", Items = { new XItem { Code = "4" } } });
                c.SaveChanges();
            }

            string Read(Func<XCtx> open) { using var c = open(); return Render(c.Set<XOwner>().AsNoTracking().OrderBy(x => x.Id).ToList()); }
            Assert.Equal(Read(OpenMem), Read(OpenJcs));
            foreach (var open in new Func<XCtx>[] { OpenJcs })
            {
                using var c = open();
                c.Remove(new XOwner { Id = "a\u001Fb" });
                c.SaveChanges();
            }

            using var check = OpenJcs();
            Assert.Equal(new[] { "a", "b" }, check.Set<XOwner>().AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).ToArray());
            Assert.Equal(2, check.Set<XOwner>().AsNoTracking().Single(x => x.Id == "a").Items.Count);
            Assert.DoesNotContain(
                Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Where(f => f.Contains("records")),
                f => File.ReadAllText(f).Contains("a\\u001Fb"));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    public class HPart { public string? V { get; set; } }
    public class HBase { public string Id { get; set; } = ""; public HPart? Own { get; set; } public List<HPart> Many { get; set; } = new(); }
    public class HDerived : HBase { public HPart? Extra { get; set; } }
    public sealed class HCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<HBase>(x =>
            {
                x.HasKey(y => y.Id);
                x.OwnsOne(y => y.Own);
                x.OwnsMany(y => y.Many, m => { m.WithOwner().HasForeignKey("OwnerId"); m.HasKey("OwnerId", "V"); });
            });
            b.Entity<HDerived>(x => x.OwnsOne(y => y.Extra));
        }
    }

    [Fact]
    public void OwnedObjectsOfABaseAndOfADerivedTypeAreLoadedThroughTheBaseType()
    {
        var memName = "h-" + Guid.NewGuid().ToString("N");
        var path = Directory.CreateTempSubdirectory("jcs-h-").FullName;
        try
        {
            HCtx OpenMem() => new(new DbContextOptionsBuilder().UseInMemoryDatabase(memName).Options);
            HCtx OpenJcs() => new(new DbContextOptionsBuilder().UseJsonColdStoreDatabase(path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options);
            foreach (var open in new Func<HCtx>[] { OpenMem, OpenJcs })
            {
                using var c = open();
                c.AddRange(
                    new HBase { Id = "b1", Own = new HPart { V = "bo" }, Many = { new HPart { V = "m1" } } },
                    new HDerived { Id = "d1", Own = new HPart { V = "do" }, Many = { new HPart { V = "m2" }, new HPart { V = "m3" } }, Extra = new HPart { V = "dx" } });
                c.SaveChanges();
            }

            string ReadBase(Func<HCtx> open) { using var c = open(); return Render(c.Set<HBase>().AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, Own = x.Own!.V, Many = x.Many.Count }).ToList()); }
            string ReadAll(Func<HCtx> open) { using var c = open(); return Render(c.Set<HBase>().OrderBy(x => x.Id).ToList()); }
            Assert.Equal(ReadBase(OpenMem), ReadBase(OpenJcs));
            Assert.Equal(ReadAll(OpenMem), ReadAll(OpenJcs));
            foreach (var open in new Func<HCtx>[] { OpenMem, OpenJcs })
            {
                using var c = open();
                var derived = (HDerived)c.Set<HBase>().Single(x => x.Id == "d1");
                derived.Extra!.V = "dx2";
                derived.Own!.V = "do2";
                c.SaveChanges();
            }

            Assert.Equal(ReadAll(OpenMem), ReadAll(OpenJcs));
            using (var c = OpenJcs())
            {
                c.Remove(c.Set<HBase>().Single(x => x.Id == "d1"));
                c.SaveChanges();
            }

            using var check = OpenJcs();
            Assert.Equal(new[] { "b1" }, check.Set<HBase>().AsNoTracking().Select(x => x.Id).ToArray());
            Assert.DoesNotContain(
                Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Where(f => f.Contains("records")),
                f => File.ReadAllText(f).Contains("d1"));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    // A transaction reads its own saved owned items, and not the ones it removed.
    [Theory]
    [InlineData("jcs")]
    [InlineData("enc")]
    public void OwnedItemsOfATransactionAreReadBeforeTheCommit(string kind)
    {
        using var mem = Seeded("mem");
        using var jcs = Seeded(kind);
        static string Read(OCtx c)
        {
            c.ChangeTracker.Clear();
            return Render(c.Owners.AsNoTracking().Where(x => x.Id == "o1" || x.Id == "o4").OrderBy(x => x.Id).ToList()
                .Select(x => new { x.Id, Items = x.Items.Select(i => i.Sku + i.Qty).ToList() }));
        }

        static void Change(OCtx c, Action<OCtx> change)
        {
            c.ChangeTracker.Clear();
            change(c);
            c.SaveChanges();
        }

        var steps = new Action<OCtx>[]
        {
            c => c.Add(new OOwner { Id = "o4", Items = { new OItem { Sku = "a", Qty = 1 }, new OItem { Sku = "b", Qty = 2 } } }),
            c => c.Owners.Single(x => x.Id == "o4").Items.Add(new OItem { Sku = "c", Qty = 3 }),
            c => c.Owners.Single(x => x.Id == "o4").Items.RemoveAll(i => i.Sku == "a"),
            c => c.Owners.Single(x => x.Id == "o1").Items.RemoveAll(i => i.Sku == "a"),
            c => c.Remove(c.Owners.Single(x => x.Id == "o4")),
            c => c.Add(new OOwner { Id = "o4" }),
        };
        using var m = mem.Open();
        using (var j = jcs.Open())
        {
            using var transaction = j.Database.BeginTransaction();
            foreach (var step in steps)
            {
                Change(m, step);
                Change(j, step);
                Assert.Equal(Read(m), Read(j));
            }

            transaction.Commit();
        }

        using var after = jcs.Open();
        Assert.Equal(Read(m), Read(after));
    }

    public class PPart { public string? V { get; set; } }
    public class PBase { public string Id { get; set; } = ""; }
    public class PDerived : PBase { public PPart? Extra { get; set; } public List<PPart> Many { get; set; } = new(); }
    public sealed class PCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<PBase>().HasKey(y => y.Id);
            b.Entity<PDerived>(x =>
            {
                x.OwnsOne(y => y.Extra);
                x.OwnsMany(y => y.Many, m => { m.WithOwner().HasForeignKey("OwnerId"); m.HasKey("OwnerId", "V"); });
            });
        }
    }

    // The base type owns nothing: an owner read through it still comes with the owned objects of its own type.
    [Fact]
    public async Task OwnedObjectsOfADerivedTypeAreLoadedThroughABaseThatOwnsNothing()
    {
        var memName = "p-" + Guid.NewGuid().ToString("N");
        var path = Directory.CreateTempSubdirectory("jcs-p-").FullName;
        try
        {
            PCtx OpenMem() => new(new DbContextOptionsBuilder().UseInMemoryDatabase(memName).Options);
            PCtx OpenJcs() => new(new DbContextOptionsBuilder().UseJsonColdStoreDatabase(path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options);
            var both = new Func<PCtx>[] { OpenMem, OpenJcs };
            foreach (var open in both)
            {
                using var c = open();
                c.AddRange(
                    new PBase { Id = "b1" },
                    new PDerived { Id = "d1", Extra = new PPart { V = "x" }, Many = { new PPart { V = "m1" }, new PPart { V = "m2" } } });
                c.SaveChanges();
            }

            static string Shape(IEnumerable<PBase> rows) => Render(rows.OrderBy(x => x.Id).Select(x => x is PDerived d
                ? new { d.Id, Extra = d.Extra?.V, Many = string.Join(",", d.Many.Select(p => p.V)) }
                : new { x.Id, Extra = (string?)null, Many = "" }));
            string Untracked(Func<PCtx> open) { using var c = open(); return Shape(c.Set<PBase>().AsNoTracking().ToList()); }
            string Tracked(Func<PCtx> open) { using var c = open(); return Shape(c.Set<PBase>().ToList()); }
            string Included(Func<PCtx> open) { using var c = open(); return Shape(c.Set<PBase>().Include(x => ((PDerived)x).Extra).ToList()); }
            Assert.Equal(Untracked(OpenMem), Untracked(OpenJcs));
            Assert.Equal(Tracked(OpenMem), Tracked(OpenJcs));
            Assert.Equal(Included(OpenMem), Included(OpenJcs));

            using (var j = OpenJcs())
            {
                Assert.Equal(Untracked(OpenMem), Shape(await j.Database.ScanJsonColdStoreAsync<PBase>()));
                var one = await j.Database.ReadJsonColdStoreAsync<PDerived>("d1");
                Assert.Equal("x", one!.Extra?.V);
            }

            foreach (var open in both)
            {
                using var c = open();
                var derived = (PDerived)c.Set<PBase>().Single(x => x.Id == "d1");
                derived.Extra!.V = "x2";
                derived.Many.RemoveAll(p => p.V == "m1");
                c.SaveChanges();
            }

            Assert.Equal(Untracked(OpenMem), Untracked(OpenJcs));
            using (var c = OpenJcs())
            {
                c.Remove(c.Set<PBase>().Single(x => x.Id == "d1"));
                c.SaveChanges();
            }

            Assert.DoesNotContain(
                Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Where(f => f.Contains("records")),
                f => File.ReadAllText(f).Contains("d1"));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }
}
