using System.Data;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// Inside a transaction a context sees its own saves in every read; other contexts and processes see only the store,
/// before the commit and after a rollback. Only the public API is used, so the same tests run on 0.2.0.
/// Each time the tracker is cleared or not is written down: without Clear, EF answers a Find from the tracker.
/// </summary>
public sealed class JsonColdStoreTransactionReadsTests
{
    public sealed class Item
    {
        public int Id { get; set; }

        public string Tag { get; set; } = "";

        public string Text { get; set; } = "";
    }

    public sealed class Rec
    {
        public string Id { get; set; } = "";

        public string Value { get; set; } = "";
    }

    public sealed class Idx
    {
        public Guid Id { get; set; }

        public string RecordKey { get; set; } = "";

        public string Kind { get; set; } = "";
    }

    public sealed class Parent
    {
        public int Id { get; set; }

        public List<Child> Children { get; set; } = [];
    }

    public sealed class Child
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public Parent? Parent { get; set; }
    }

    private sealed class Db(string path, bool encrypted) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Rec> Recs => Set<Rec>();

        public DbSet<Idx> Idxs => Set<Idx>();

        public DbSet<Parent> Parents => Set<Parent>();

        public DbSet<Child> Children => Set<Child>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(x => x.Id);
            modelBuilder.Entity<Item>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().HasIndex(x => x.Tag);
            modelBuilder.Entity<Rec>().HasKey(x => x.Id);
            modelBuilder.Entity<Idx>().HasKey(x => x.Id);
            modelBuilder.Entity<Idx>().HasIndex(x => x.RecordKey);
            modelBuilder.Entity<Parent>().HasKey(x => x.Id);
            modelBuilder.Entity<Parent>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Child>().HasKey(x => x.Id);
            modelBuilder.Entity<Child>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Child>().HasOne(x => x.Parent).WithMany(x => x.Children).HasForeignKey(x => x.ParentId);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (encrypted)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()));
            });
    }

    public static TheoryData<bool> Both => new() { false, true };

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "txr-" + Guid.NewGuid().ToString("N"));

    private static Guid G(int n) => new(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);

    private static async Task SeedItemsAsync(string directory, bool encrypted)
    {
        await using var db = new Db(directory, encrypted);
        db.Items.AddRange(
            new Item { Id = 1, Tag = "a", Text = "one" },
            new Item { Id = 2, Tag = "a", Text = "two" });
        await db.SaveChangesAsync();
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AnAddedRecordIsSeenByCountFindWhereAndTheDirectReadsOfTheSameContext(bool encrypted)
    {
        var directory = NewDirectory();
        await using var db = new Db(directory, encrypted);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Items.Add(new Item { Id = 35, Tag = "t", Text = "mine" });
        await db.SaveChangesAsync();

        // With the tracker still holding the entity, EF answers Find itself.
        Assert.NotNull(await db.Items.FindAsync(35));
        db.ChangeTracker.Clear();

        // Tracker cleared: every answer has to come from the provider.
        Assert.Equal(1, await db.Items.CountAsync(x => x.Id == 35));
        Assert.True(await db.Items.AnyAsync(x => x.Id == 35));
        Assert.Equal("mine", (await db.Items.FindAsync(35))?.Text);
        db.ChangeTracker.Clear();
        Assert.Equal("mine", (await db.Items.AsNoTracking().SingleAsync(x => x.Tag == "t")).Text);
        Assert.Equal("mine", (await db.Database.ReadJsonColdStoreAsync<Item>(35))?.Text);
        Assert.Single(await db.Database.ScanJsonColdStoreAsync<Item>());
        Assert.Single(await db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t"));
        await transaction.RollbackAsync();
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AnotherContextSeesNothingBeforeTheCommitAndEverythingAfter(bool encrypted)
    {
        var directory = NewDirectory();
        await SeedItemsAsync(directory, encrypted);
        await using var db = new Db(directory, encrypted);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Items.Add(new Item { Id = 3, Tag = "a", Text = "three" });
        db.Items.Remove(await db.Items.SingleAsync(x => x.Id == 1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Items.CountAsync());

        await using (var other = new Db(directory, encrypted))
        {
            Assert.Equal(2, await other.Items.CountAsync());
            Assert.NotNull(await other.Items.FindAsync(1));
            Assert.Null(await other.Items.FindAsync(3));
            Assert.Equal([1, 2], (await other.Items.AsNoTracking().Where(x => x.Tag == "a").ToListAsync()).Select(x => x.Id).Order());
        }

        await transaction.CommitAsync();
        await using var after = new Db(directory, encrypted);
        Assert.Equal([2, 3], (await after.Items.AsNoTracking().Where(x => x.Tag == "a").ToListAsync()).Select(x => x.Id).Order());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AfterARollbackNobodySeesTheSavesAndTheContextSeesTheStoreAgain(bool encrypted)
    {
        var directory = NewDirectory();
        await SeedItemsAsync(directory, encrypted);
        await using var db = new Db(directory, encrypted);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Items.Add(new Item { Id = 3, Tag = "a", Text = "three" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(3, await db.Items.CountAsync());
        await transaction.RollbackAsync();

        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Items.CountAsync());
        Assert.Null(await db.Items.FindAsync(3));
        await using var other = new Db(directory, encrypted);
        Assert.Equal(2, await other.Items.CountAsync());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AnIndexFilterSeesAValueThatWasOnlyChangedInTheTransaction(bool encrypted)
    {
        var directory = NewDirectory();
        await SeedItemsAsync(directory, encrypted);
        await using var db = new Db(directory, encrypted);
        await using var transaction = await db.Database.BeginTransactionAsync();
        (await db.Items.SingleAsync(x => x.Id == 1)).Tag = "b";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal([1], (await db.Items.AsNoTracking().Where(x => x.Tag == "b").ToListAsync()).Select(x => x.Id));
        Assert.Equal([2], (await db.Items.AsNoTracking().Where(x => x.Tag == "a").ToListAsync()).Select(x => x.Id));
        Assert.Equal([1], (await db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "b")).Select(x => x.Id));
        await transaction.RollbackAsync();
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ExecuteUpdateInsideATransactionSeesItsSavesAndIsCommittedOrRolledBackWithThem(bool encrypted)
    {
        foreach (var commit in new[] { true, false })
        {
            var directory = NewDirectory();
            await SeedItemsAsync(directory, encrypted);
            await using (var db = new Db(directory, encrypted))
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                db.Items.Add(new Item { Id = 3, Tag = "a", Text = "three" });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                Assert.Equal(3, await db.Items.Where(x => x.Tag == "a").ExecuteUpdateAsync(s => s.SetProperty(x => x.Text, "updated")));
                Assert.Equal(3, await db.Items.CountAsync(x => x.Text == "updated"));
                if (commit)
                    await transaction.CommitAsync();
                else
                    await transaction.RollbackAsync();
            }

            await using var read = new Db(directory, encrypted);
            Assert.Equal(commit ? 3 : 0, await read.Items.CountAsync(x => x.Text == "updated"));
            Assert.Equal(commit ? 3 : 2, await read.Items.CountAsync());
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task IncludeSeesAChildThatWasAddedInTheTransaction(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var seed = new Db(directory, encrypted))
        {
            seed.Parents.Add(new Parent { Id = 1 });
            await seed.SaveChangesAsync();
        }

        await using var db = new Db(directory, encrypted);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Children.Add(new Child { Id = 10, ParentId = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var parent = await db.Parents.Include(p => p.Children).SingleAsync(p => p.Id == 1);
        Assert.Equal([10], parent.Children.Select(c => c.Id));
        await transaction.RollbackAsync();
        await using var other = new Db(directory, encrypted);
        Assert.Empty((await other.Parents.Include(p => p.Children).SingleAsync(p => p.Id == 1)).Children);
    }

    // The sequence of ScopedStorageGateway.ClaimRecordsAsync: serializable; in ONE save records change, their old
    // index entries are deleted and new ones with new ids and the same RecordKey are added.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task TheClaimSequenceSeesExactlyTheNewIndexEntriesBeforeTheCommit(bool encrypted, bool commit)
    {
        var directory = NewDirectory();
        await using (var seed = new Db(directory, encrypted))
        {
            seed.Recs.AddRange(new Rec { Id = "r1", Value = "old" }, new Rec { Id = "r2", Value = "old" });
            seed.Idxs.AddRange(
                new Idx { Id = G(1), RecordKey = "k", Kind = "old" },
                new Idx { Id = G(2), RecordKey = "k", Kind = "old" });
            await seed.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var olds = await db.Idxs.Where(x => x.RecordKey == "k").ToListAsync();
            foreach (var rec in await db.Recs.ToListAsync())
                rec.Value = "new";
            db.Idxs.RemoveRange(olds);
            db.Idxs.AddRange(
                new Idx { Id = G(11), RecordKey = "k", Kind = "new" },
                new Idx { Id = G(12), RecordKey = "k", Kind = "new" });
            await db.SaveChangesAsync();

            // Tracked, the tracker as the save left it.
            Assert.Equal([G(11), G(12)], (await db.Idxs.Where(x => x.RecordKey == "k").ToListAsync()).Select(x => x.Id).Order());
            Assert.DoesNotContain(db.ChangeTracker.Entries<Idx>(), e => e.Entity.Id == G(1) || e.Entity.Id == G(2));
            // Tracker cleared, then AsNoTracking.
            db.ChangeTracker.Clear();
            Assert.Equal([G(11), G(12)], (await db.Idxs.AsNoTracking().Where(x => x.RecordKey == "k").ToListAsync()).Select(x => x.Id).Order());
            Assert.Equal(2, await db.Idxs.CountAsync(x => x.RecordKey == "k"));
            Assert.All(await db.Recs.AsNoTracking().ToListAsync(), r => Assert.Equal("new", r.Value));

            if (commit)
                await transaction.CommitAsync();
            else
            {
                await transaction.RollbackAsync();
                db.ChangeTracker.Clear();
                Assert.Equal([G(1), G(2)], (await db.Idxs.Where(x => x.RecordKey == "k").ToListAsync()).Select(x => x.Id).Order());
            }
        }

        await using var read = new Db(directory, encrypted);
        var ids = (await read.Idxs.AsNoTracking().Where(x => x.RecordKey == "k").ToListAsync()).Select(x => x.Id).Order().ToArray();
        Assert.Equal(commit ? [G(11), G(12)] : [G(1), G(2)], ids);
        Assert.All(await read.Recs.AsNoTracking().ToListAsync(), r => Assert.Equal(commit ? "new" : "old", r.Value));
    }

    // A store in the old layout: <entity>/<id>.json at the top of the folder.
    private static async Task<string> SeedOldLayoutAsync(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var init = new Db(directory, encrypted))
            await init.Database.EnsureCreatedAsync();
        Directory.CreateDirectory(Path.Combine(directory, "Item"));
        // An encrypted store keeps its old-layout files in the old encrypted envelope.
        var legacy = new Storage.JsonColdStoreLegacyRecordStore(
            encrypted
                ? new JsonColdStoreOptionsBuilder(directory)
                    .UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()))
                    .Build()
                : new JsonColdStoreOptionsBuilder(directory).Build());
        foreach (var (id, text) in new[] { (5, "legacy five"), (6, "legacy six") })
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{{\"Id\":{id},\"Tag\":\"old\",\"Text\":\"{text}\"}}");
            File.WriteAllBytes(Path.Combine(directory, "Item", id + ".json"), encrypted ? legacy.Encrypt(bytes) : bytes);
        }

        // A converted store has its old-layout files listed: these are put there by hand.
        if (encrypted)
        {
            await using var take = new Db(directory, encrypted);
            await take.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
        }

        return directory;
    }

    [Theory]
    [InlineData(false, "delete")]
    [InlineData(false, "change")]
    [InlineData(false, "delete-add-back")]
    [InlineData(false, "all")]
    [InlineData(true, "delete")]
    [InlineData(true, "change")]
    [InlineData(true, "delete-add-back")]
    public async Task ARecordOfTheOldLayoutThatTheTransactionDeletedOrChangedIsReadAsThePostTransactionStore(
        bool encrypted,
        string scenario)
    {
        foreach (var outcome in new[] { "before", "rollback", "commit" })
        {
            var directory = await SeedOldLayoutAsync(encrypted);
            await using (var db = new Db(directory, encrypted))
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var five = await db.Items.SingleAsync(x => x.Id == 5);
                switch (scenario)
                {
                    case "delete" or "all":
                        db.Items.Remove(five);
                        break;
                    case "change":
                        five.Text = "changed five";
                        five.Tag = "new";
                        break;
                    case "delete-add-back":
                        db.Items.Remove(five);
                        await db.SaveChangesAsync();
                        db.ChangeTracker.Clear();
                        db.Items.Add(new Item { Id = 5, Tag = "back", Text = "back five" });
                        break;
                }

                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();

                var expected = scenario switch
                {
                    "delete" or "all" => (IReadOnlyList<string>)["legacy six"],
                    "change" => ["changed five", "legacy six"],
                    _ => ["back five", "legacy six"],
                };
                var all = (await db.Items.AsNoTracking().ToListAsync()).Select(x => x.Text).Order().ToArray();
                Assert.Equal(expected, all);
                Assert.Equal(scenario is "delete" or "all" ? null : expected[0], (await db.Items.FindAsync(5))?.Text);
                db.ChangeTracker.Clear();
                Assert.Equal(expected.Count, await db.Items.CountAsync());

                if (outcome == "commit")
                    await transaction.CommitAsync();
                else if (outcome == "rollback")
                    await transaction.RollbackAsync();
                else
                {
                    await using var other = new Db(directory, encrypted);
                    Assert.Equal(["legacy five", "legacy six"], (await other.Items.AsNoTracking().ToListAsync()).Select(x => x.Text).Order());
                    await transaction.RollbackAsync();
                }
            }

            await using var read = new Db(directory, encrypted);
            var final = (await read.Items.AsNoTracking().ToListAsync()).Select(x => x.Text).Order().ToArray();
            Assert.Equal(
                outcome == "commit" && scenario == "delete" || outcome == "commit" && scenario == "all" ? ["legacy six"]
                : outcome == "commit" && scenario == "change" ? ["changed five", "legacy six"]
                : outcome == "commit" ? ["back five", "legacy six"]
                : ["legacy five", "legacy six"],
                final);
        }
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AReadOnlyQueryInATransactionThatHasNotSavedYetWorksWhileAnotherContextWaitsForTheLock(bool encrypted)
    {
        var directory = NewDirectory();
        await SeedItemsAsync(directory, encrypted);
        await using var first = new Db(directory, encrypted);
        await using var transaction = await first.Database.BeginTransactionAsync();
        await using var second = new Db(directory, encrypted);
        second.Items.Add(new Item { Id = 9, Tag = "x", Text = "waiting" });
        var waiting = second.SaveChangesAsync();

        Assert.Equal(2, await first.Items.CountAsync());
        Assert.Equal("one", (await first.Items.AsNoTracking().SingleAsync(x => x.Id == 1)).Text);
        Assert.False(waiting.IsCompleted);

        await transaction.CommitAsync();
        await waiting;
        await using var read = new Db(directory, encrypted);
        Assert.Equal(3, await read.Items.CountAsync());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ARefusedSaveInTheMiddleThenACorrectedSaveStoresExactlyTheAcceptedChanges(bool encrypted)
    {
        var directory = NewDirectory();
        await SeedItemsAsync(directory, encrypted);
        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Items.Add(new Item { Id = 3, Tag = "a", Text = "three" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Items.Add(new Item { Id = 3, Tag = "a", Text = "three again" });
            db.Items.Add(new Item { Id = 4, Tag = "a", Text = "four" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            db.Items.Add(new Item { Id = 4, Tag = "a", Text = "four corrected" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.Equal(["four corrected", "one", "three", "two"], (await db.Items.AsNoTracking().ToListAsync()).Select(x => x.Text).Order());
            await transaction.CommitAsync();
        }

        await using var read = new Db(directory, encrypted);
        Assert.Equal(["four corrected", "one", "three", "two"], (await read.Items.AsNoTracking().ToListAsync()).Select(x => x.Text).Order());
    }

}
