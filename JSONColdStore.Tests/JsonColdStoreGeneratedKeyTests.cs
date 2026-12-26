using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Keys the provider numbers itself. Every expected value is what EF Core's in-memory provider returns for the
// same steps, except where a test says that it looks at the numbers of the store.
public sealed class JsonColdStoreGeneratedKeyTests
{
    public class Line { public string Text { get; set; } = ""; public List<Mark> Marks { get; set; } = new(); }
    public class Mark { public string V { get; set; } = ""; }
    public class Doc { public string Id { get; set; } = ""; public List<Line> Lines { get; set; } = new(); }
    public class Special : Doc { public List<Mark> Notes { get; set; } = new(); }
    public class Post { public int Id { get; set; } public int BlogId { get; set; } public string T { get; set; } = ""; }
    public class Blog { public int Id { get; set; } public string Name { get; set; } = ""; public List<Post> Posts { get; set; } = new(); }
    public class Big { public long Id { get; set; } public string Name { get; set; } = ""; }

    public sealed class Ctx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Doc>(x =>
            {
                x.HasKey(y => y.Id);
                x.OwnsMany(y => y.Lines, l => l.OwnsMany(z => z.Marks));
            });
            b.Entity<Special>().OwnsMany(y => y.Notes);
            b.Entity<Blog>().HasMany(y => y.Posts).WithOne().HasForeignKey(p => p.BlogId);
            b.Entity<Big>();
        }
    }

    private sealed class Stores : IDisposable
    {
        private readonly string _memory = "g-" + Guid.NewGuid().ToString("N");
        public string Path { get; } = Directory.CreateTempSubdirectory("jcs-gen-").FullName;

        public Ctx Memory() => new(new DbContextOptionsBuilder().UseInMemoryDatabase(_memory).Options);

        public Ctx Jcs() => new(new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(Path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options);

        public void Dispose() => Directory.Delete(Path, true);
    }

    private static string Read(Ctx c)
    {
        c.ChangeTracker.Clear();
        return JsonSerializer.Serialize(new
        {
            Docs = c.Set<Doc>().AsNoTracking().OrderBy(x => x.Id).ToList().Select(d => new
            {
                d.Id,
                Lines = d.Lines.Select(l => new { l.Text, Marks = l.Marks.Select(m => m.V).ToList() }).ToList(),
                Notes = d is Special s ? s.Notes.Select(n => n.V).ToList() : null,
            }),
            Blogs = c.Set<Blog>().AsNoTracking().Include(b => b.Posts).OrderBy(b => b.Id).ToList()
                .Select(b => new { b.Id, b.Name, Posts = b.Posts.OrderBy(p => p.Id).Select(p => new { p.Id, p.BlogId, p.T }).ToList() }),
            Bigs = c.Set<Big>().AsNoTracking().OrderBy(x => x.Id).ToList(),
        });
    }

    private static Line NewLine(string text, params string[] marks) =>
        new() { Text = text, Marks = marks.Select(v => new Mark { V = v }).ToList() };

    private static readonly Action<Ctx>[] Steps =
    [
        c =>
        {
            c.Add(new Doc { Id = "d1", Lines = { NewLine("z", "m2", "m1"), NewLine("a") } });
            c.Add(new Special { Id = "s1", Lines = { NewLine("s") }, Notes = { new Mark { V = "n2" }, new Mark { V = "n1" } } });
            c.Add(new Blog { Name = "one", Posts = { new Post { T = "p1" }, new Post { T = "p2" } } });
            c.Add(new Blog { Name = "two", Posts = { new Post { T = "p3" } } });
            c.Add(new Big { Name = "b1" });
        },
        c => c.Set<Doc>().Single(x => x.Id == "d1").Lines.Add(NewLine("m", "x")),
        c => c.Set<Doc>().Single(x => x.Id == "d1").Lines[0].Marks.Add(new Mark { V = "m0" }),
        c => c.Set<Doc>().Single(x => x.Id == "d1").Lines[1].Text = "changed",
        c => { var d = c.Set<Doc>().Single(x => x.Id == "d1"); d.Lines.RemoveAt(0); },
        c => c.Set<Doc>().Single(x => x.Id == "d1").Lines = new List<Line> { NewLine("r2", "q"), NewLine("r1") },
        c => ((Special)c.Set<Doc>().Single(x => x.Id == "s1")).Notes.Add(new Mark { V = "n0" }),
        c => c.Set<Blog>().Single(b => b.Name == "two").Posts.Add(new Post { T = "p4" }),
        c => c.Add(new Big { Name = "b2" }),
        c => c.Remove(c.Set<Doc>().Single(x => x.Id == "d1")),
        c => c.Add(new Doc { Id = "d1", Lines = { NewLine("again") } }),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItemsAndKeysAreNumberedAndReadInTheOrderTheyWereAdded(bool inTransaction)
    {
        using var stores = new Stores();
        using var memory = stores.Memory();
        using (var jcs = stores.Jcs())
        {
            using var transaction = inTransaction ? jcs.Database.BeginTransaction() : null;
            foreach (var step in Steps)
            {
                foreach (var c in new[] { memory, jcs })
                {
                    c.ChangeTracker.Clear();
                    step(c);
                    c.SaveChanges();
                }

                Assert.Equal(Read(memory), Read(jcs));
            }

            transaction?.Commit();
        }

        using var after = stores.Jcs();
        Assert.Equal(Read(memory), Read(after));
    }

    [Fact]
    public async Task RepairWritesAnUnreadableCounterFileAnewFromTheStoredKeys()
    {
        using var stores = new Stores();
        using (var c = stores.Jcs())
        {
            c.Add(new Big { Name = "b1" });
            c.Add(new Big { Name = "b2" });
            c.Add(new Doc { Id = "d1", Lines = { NewLine("a") } });
            c.SaveChanges();
        }

        File.WriteAllText(Path.Combine(stores.Path, "_transactions", "counters.json"), "{");
        using var context = stores.Jcs();
        await context.Database.RepairJsonColdStoreAsync();

        var counters = await JSONColdStore.Storage.JsonColdStoreCounters.ReadAsync(
            new JsonColdStoreOptions { DatabaseDirectory = stores.Path }, default);
        Assert.Equal(2UL, counters[$"key:{context.Model.FindEntityType(typeof(Big))!.Name}.Id"]);
        Assert.Equal(2, counters.Count(counter => counter.Key.StartsWith("key:", StringComparison.Ordinal) && counter.Value > 0));
        var added = new Big { Name = "b3" };
        context.Add(added);
        context.SaveChanges();
        Assert.Equal(3L, added.Id);
    }

    // The numbers of the store: per type, one more than the highest ever given.
    [Fact]
    public void ItemsOfAllOwnersAreNumberedInOneSequence()
    {
        using var stores = new Stores();
        using (var c = stores.Jcs())
        {
            c.Add(new Doc { Id = "d1", Lines = { NewLine("a"), NewLine("b") } });
            c.Add(new Doc { Id = "d2", Lines = { NewLine("c") } });
            c.SaveChanges();
        }

        using (var c = stores.Jcs())
        {
            var first = c.Set<Doc>().Single(x => x.Id == "d1");
            var added = NewLine("d");
            first.Lines.Add(added);
            c.SaveChanges();
            Assert.Equal(4, c.Entry(added).Property<int>("Id").CurrentValue);
        }

        using var read = stores.Jcs();
        Assert.Equal(
            new[] { 1, 2, 4, 3 },
            read.Set<Doc>().OrderBy(x => x.Id).ToList().SelectMany(d => d.Lines)
                .Select(l => read.Entry(l).Property<int>("Id").CurrentValue));
    }

    private static int AddBlog(Ctx c)
    {
        var blog = new Blog { Name = "n" };
        c.Add(blog);
        c.SaveChanges();
        return blog.Id;
    }

    private static void RemoveBlog(Ctx c, int id)
    {
        c.Remove(c.Set<Blog>().Single(b => b.Id == id));
        c.SaveChanges();
    }

    // A record that still refers to a removed one must not come to point at a new one.
    [Fact]
    public void TheNumberOfARemovedRecordIsNotGivenAgain()
    {
        using var stores = new Stores();
        using var memory = stores.Memory();
        using (var jcs = stores.Jcs())
        {
            foreach (var c in new[] { memory, jcs })
            {
                Assert.Equal(1, AddBlog(c));
                Assert.Equal(2, AddBlog(c));
                RemoveBlog(c, 2);
                Assert.Equal(3, AddBlog(c));
                RemoveBlog(c, 3);
            }
        }

        using var restarted = stores.Jcs();
        Assert.Equal(AddBlog(memory), AddBlog(restarted));
    }

    [Fact]
    public void TheNumberGivenInATransactionThatWasRolledBackIsNotGivenAgain()
    {
        using var stores = new Stores();
        using (var c = stores.Jcs())
        {
            Assert.Equal(1, AddBlog(c));
            using var transaction = c.Database.BeginTransaction();
            Assert.Equal(2, AddBlog(c));
            Assert.Equal(3, AddBlog(c));
            transaction.Rollback();
        }

        using var after = stores.Jcs();
        Assert.Equal(4, AddBlog(after));
    }

    // Two contexts that are open at the same time: the counter is read from the store at every save.
    [Fact]
    public void TwoWritersShareOneSequence()
    {
        using var stores = new Stores();
        using var one = stores.Jcs();
        using var two = stores.Jcs();
        Assert.Equal(1, AddBlog(one));
        Assert.Equal(2, AddBlog(two));
        RemoveBlog(two, 2);
        Assert.Equal(3, AddBlog(one));
        Assert.Equal(4, AddBlog(two));
    }

    [Fact]
    public void ANumberTheApplicationSetsRaisesTheCounter()
    {
        using var stores = new Stores();
        using (var c = stores.Jcs())
        {
            Assert.Equal(1, AddBlog(c));
            c.Add(new Blog { Id = 10, Name = "set" });
            c.SaveChanges();
            RemoveBlog(c, 10);
        }

        using var after = stores.Jcs();
        Assert.Equal(11, AddBlog(after));
    }

    // A store of an older version has no counter file: the records say what was given, also the one being removed.
    [Fact]
    public void AStoreWithoutACounterDoesNotGiveTheNumberOfARemovedRecordAgain()
    {
        using var stores = new Stores();
        using (var c = stores.Jcs())
        {
            Assert.Equal(1, AddBlog(c));
            Assert.Equal(2, AddBlog(c));
        }

        var counters = System.IO.Path.Combine(stores.Path, "_transactions", "counters.json");
        File.Delete(counters);
        using (var c = stores.Jcs())
            Assert.Equal(3, AddBlog(c));

        File.Delete(counters);
        using (var c = stores.Jcs())
            RemoveBlog(c, 3);

        using var after = stores.Jcs();
        Assert.Equal(4, AddBlog(after));
    }

    private static string CounterFile(Stores stores) =>
        System.IO.Path.Combine(stores.Path, "_transactions", "counters.json");

    private static void AddTwoBlogsAndForgetTheCounter(Stores stores)
    {
        using (var c = stores.Jcs())
        {
            Assert.Equal(1, AddBlog(c));
            Assert.Equal(2, AddBlog(c));
        }

        File.Delete(CounterFile(stores));
    }

    // ExecuteDelete is not supported: it stops before anything is removed, so no number leaves the store that way.
    [Fact]
    public void ExecuteDeleteInAStoreWithoutACounterRemovesNothing()
    {
        using var stores = new Stores();
        AddTwoBlogsAndForgetTheCounter(stores);
        using var after = stores.Jcs();
        Assert.ThrowsAny<Exception>(() => after.Set<Blog>().Where(b => b.Id == 2).ExecuteDelete());
        Assert.Equal(3, AddBlog(after));
        Assert.Equal(3, after.Set<Blog>().AsNoTracking().Count());
    }

    [Fact]
    public async Task ARecordThatRepairSetsAsideKeepsItsNumber()
    {
        using var stores = new Stores();
        AddTwoBlogsAndForgetTheCounter(stores);
        var record = Assert.Single(Directory.EnumerateFiles(stores.Path, "2.json", SearchOption.AllDirectories));
        File.WriteAllText(record, "damaged");
        using var after = stores.Jcs();
        var result = await after.Database.RepairJsonColdStoreAsync();
        Assert.Equal(1, result.QuarantinedRecords);
        Assert.Equal(3, AddBlog(after));
    }

    public sealed class NeverCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<Big>().Property(x => x.Id).ValueGeneratedNever();
    }

    [Fact]
    public void KeysTheApplicationSetsNeedNoCounter()
    {
        using var stores = new Stores();
        using var c = new NeverCtx(new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(stores.Path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options);
        var big = new Big { Id = 7, Name = "a" };
        c.Add(big);
        c.SaveChanges();
        c.Remove(big);
        c.SaveChanges();
        Assert.False(File.Exists(CounterFile(stores)));
    }

    public class Small { public short Id { get; set; } public string Name { get; set; } = ""; }

    public sealed class SmallCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) => b.Entity<Small>();
    }

    [Fact]
    public void AKeyTypeWithNoNumberLeftIsNamedAndNothingIsSaved()
    {
        using var stores = new Stores();
        SmallCtx Open() => new(new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(stores.Path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options);
        using (var c = Open())
        {
            c.Add(new Small { Id = short.MaxValue, Name = "last" });
            c.SaveChanges();
        }

        var counters = File.ReadAllText(CounterFile(stores));
        using (var c = Open())
        {
            c.Add(new Small { Name = "one more" });
            var error = Assert.Throws<InvalidOperationException>(() => c.SaveChanges());
            Assert.Contains("Small.Id", error.Message);
            Assert.Contains("long", error.Message);
        }

        Assert.Equal(counters, File.ReadAllText(CounterFile(stores)));
        using var read = Open();
        Assert.Equal("last", Assert.Single(read.Set<Small>().AsNoTracking().ToList()).Name);
    }

    public class Item { public string Name { get; set; } = ""; }
    public class Owner { public string Id { get; set; } = ""; public List<Item> Items { get; set; } = new(); }

    public sealed class ZeroCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<Owner>(x => { x.HasKey(y => y.Id); x.OwnsMany(y => y.Items, i => i.Property<int>("Id").ValueGeneratedNever()); });
    }

    public sealed class OneCtx(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<Owner>(x => { x.HasKey(y => y.Id); x.OwnsMany(y => y.Items); });
    }

    // 0.2.0 and 0.2.1 stored one item per owner, with Id 0. The first context writes that same record.
    [Fact]
    public void AnItemStoredWithTheNumberZeroStaysReadableAndTheNextOneComesAfterIt()
    {
        var path = Directory.CreateTempSubdirectory("jcs-zero-").FullName;
        try
        {
            static DbContextOptions Options(string path) => new DbContextOptionsBuilder()
                .UseJsonColdStoreDatabase(path, o => o.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
                .Options;
            using (var c = new ZeroCtx(Options(path)))
            {
                c.Add(new Owner { Id = "o1", Items = { new Item { Name = "old" } } });
                c.SaveChanges();
            }

            using (var c = new OneCtx(Options(path)))
            {
                var owner = c.Set<Owner>().Single();
                Assert.Equal("old", Assert.Single(owner.Items).Name);
                owner.Items.Add(new Item { Name = "new" });
                c.SaveChanges();
            }

            using var read = new OneCtx(Options(path));
            Assert.Equal(new[] { "old", "new" }, read.Set<Owner>().Single().Items.Select(i => i.Name));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }
}
