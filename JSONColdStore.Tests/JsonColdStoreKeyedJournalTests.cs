using System.Collections.Concurrent;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Keys = JSONColdStore.Tests.JsonColdStoreSavedFilesTests.Keys;
using static JSONColdStore.Tests.JsonColdStoreKeyedJournalTests;

namespace JSONColdStore.Tests;

/// <summary>
/// The journal of a store with a key: one save or transaction is one commit, a cancellation after the commit
/// point doesn't lose it, a commit whose files can't be put in place is finished later, and no step goes
/// through a linked folder.
/// </summary>
public sealed class JsonColdStoreKeyedJournalTests
{
    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ASaveCancelledBeforeItsCommitThrowsAndLeavesTheOldState(Keys keys)
    {
        var root = await SeedAsync(keys);
        using var cancellation = new CancellationTokenSource();
        await using (var context = new KeyedContext(root, keys))
        {
            context.Items.Add(new Item { Id = 3, Name = "three" });
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        }

        Assert.Empty(PendingManifests(root));
        Assert.Equal(["one", "two"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task OneSaveOneTransactionAndOneExecuteUpdateAreOneCommitEach(Keys keys)
    {
        var root = await SeedAsync(keys);
        var before = Commits(root);

        await using (var context = new KeyedContext(root, keys))
        {
            (await context.Items.SingleAsync(item => item.Id == 1)).Name = "renamed";
            context.Items.Remove(await context.Items.SingleAsync(item => item.Id == 2));
            context.Items.Add(new Item { Id = 3, Name = "three" });
            context.Others.Add(new Other { Id = 1, Text = "other" });
            Assert.Equal(4, await context.SaveChangesAsync());
        }

        Assert.Equal(before + 1, Commits(root));
        Assert.Empty(PendingManifests(root));
        Assert.Equal(["renamed", "three"], await NamesAsync(root, keys));

        await using (var context = new KeyedContext(root, keys))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Items.Add(new Item { Id = 4, Name = "four" });
            context.Others.Add(new Other { Id = 2, Text = "second" });
            await context.SaveChangesAsync();
            Assert.Equal(before + 1, Commits(root));
            await transaction.CommitAsync();
        }

        Assert.Equal(before + 2, Commits(root));
        Assert.Equal(["four", "renamed", "three"], await NamesAsync(root, keys));

        await using (var context = new KeyedContext(root, keys))
            Assert.Equal(3, await context.Items.Where(item => item.Id > 0)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.Name, "all")));

        Assert.Equal(before + 3, Commits(root));
        Assert.Equal(["all", "all", "all"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ARolledBackTransactionWritesNothing(Keys keys)
    {
        var root = await SeedAsync(keys);
        var before = Commits(root);

        await using (var context = new KeyedContext(root, keys))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Items.Add(new Item { Id = 3, Name = "three" });
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Equal(before, Commits(root));
        Assert.Empty(PendingManifests(root));
        Assert.Equal(["one", "two"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task StagedFilesWithoutAManifestAreRemovedByTheNextSave(Keys keys)
    {
        var root = await SeedAsync(keys);
        var entry = await StageAsync(root, keys, new Item { Id = 3, Name = "lost" });
        File.Delete(Path.Combine([root, .. JsonColdStoreJournal.GetManifestPathSegments(entry.JournalId)]));
        var staged = Path.Combine(root, "_transactions", "staged", entry.JournalId.ToString("N"));
        Assert.True(Directory.Exists(staged));

        await using (var context = new KeyedContext(root, keys))
        {
            context.Items.Add(new Item { Id = 4, Name = "four" });
            await context.SaveChangesAsync();
        }

        Assert.False(Directory.Exists(staged));
        Assert.Equal(["four", "one", "two"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ReplayingACommittedSaveTwiceChangesNothingTheSecondTime(Keys keys)
    {
        var root = await SeedAsync(keys);
        var entry = await StageAsync(root, keys, new Item { Id = 3, Name = "three" });

        await using var context = new KeyedContext(root, keys);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(OptionsOf(context), acquireWriterLock: true);
        var before = FilesBesidesLog(root);
        await session.Records.Journal.ReplayAsync(entry.Manifest);

        Assert.Equal(before, FilesBesidesLog(root));
        Assert.Equal(["one", "three", "two"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ReadersNeverSeeAHalfAppliedSave(Keys keys)
    {
        var root = await SeedAsync(keys);
        var writer = Task.Run(async () =>
        {
            await using var context = new KeyedContext(root, keys);
            var items = await context.Items.ToListAsync();
            for (var version = 0; version < 50; version++)
            {
                foreach (var item in items)
                    item.Name = "v" + version;

                await context.SaveChangesAsync();
            }
        });

        while (!writer.IsCompleted)
        {
            var names = await NamesAsync(root, keys);
            Assert.Equal(2, names.Length);
            Assert.True(names.Distinct().Count() == 1 || names[0] == "one", string.Join(",", names));
        }

        await writer;
    }

    [Theory]
    [InlineData(Keys.Encryption, "save")]
    [InlineData(Keys.Integrity, "save")]
    [InlineData(Keys.Encryption, "transaction")]
    [InlineData(Keys.Encryption, "ExecuteUpdate")]
    public async Task ASaveWhoseFilesCantBePutInPlaceCountsWarnsAndIsFinishedByTheNextAccess(Keys keys, string how)
    {
        var root = await SeedAsync(keys);
        var records = Directory.EnumerateDirectories(root, "records", SearchOption.AllDirectories).Single();
        var logged = new List<EventData>();
        using (var blocker = new FolderBlocker(records))
        {
            await using var context = new KeyedContext(root, keys, logged.Add);
            var item = await context.Items.SingleAsync(item => item.Id == 1);
            blocker.Block();
            if (how == "ExecuteUpdate")
            {
                Assert.Equal(1, await context.Items
                    .Where(other => other.Id == 1)
                    .ExecuteUpdateAsync(set => set.SetProperty(other => other.Name, "after")));
            }
            else if (how == "transaction")
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                item.Name = "after";
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            else
            {
                item.Name = "after";
                Assert.Equal(1, await context.SaveChangesAsync());
            }

            Assert.Single(PendingManifests(root));
        }

        var warning = Assert.Single(logged, data => data.EventId.Id == 63012);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Contains("The save counted, but its files can't be put in place yet", warning.ToString(), StringComparison.Ordinal);
        Assert.Equal(["after", "two"], await NamesAsync(root, keys));
        await using (var context = new KeyedContext(root, keys))
        {
            context.Items.Add(new Item { Id = 3, Name = "three" });
            await context.SaveChangesAsync();
        }

        Assert.Empty(PendingManifests(root));
        Assert.Equal(["after", "three", "two"], await NamesAsync(root, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption, "rebuild one")]
    [InlineData(Keys.Encryption, "rebuild all")]
    [InlineData(Keys.Encryption, "repair")]
    [InlineData(Keys.Integrity, "rebuild all")]
    public async Task ARebuildOrRepairThrowsWhenItsIndexFilesCantBePutInPlace(Keys keys, string operation)
    {
        var root = await SeedAsync(keys);
        var indexes = Directory.EnumerateDirectories(root, "indexes", SearchOption.AllDirectories).First();
        using var blocker = new FolderBlocker(indexes);
        await using var context = new KeyedContext(root, keys);
        blocker.Block();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            if (operation == "rebuild one")
                await context.Database.RebuildJsonColdStoreIndexesAsync<Item>();
            else if (operation == "rebuild all")
                await context.Database.RebuildJsonColdStoreIndexesAsync();
            else
                await context.Database.RepairJsonColdStoreAsync();
        });
    }

    [Theory]
    [InlineData("linked/keep.json")]
    [InlineData("linked/inner/keep.json")]
    public async Task ADeleteStepWithALinkedParentFolderIsRefused(string target)
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, target.Split('/')[1..]);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("delete", target.Split('/')))));

        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task NoStepIsAppliedWhenALaterOneHasALinkedParentFolder()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");
        var record = await WriteOutsideAsync(root, "entities", "n_a", "records", "r1.jcs");

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("delete", ["entities", "n_a", "records", "r1.jcs"]),
            new JsonColdStoreJournalOperation("delete", ["linked", "keep.json"]))));

        Assert.True(File.Exists(record));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task APublishStepWhoseStagedPathHasALinkedParentFolderMovesNothing()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("publish", ["entities", "n_a", "records", "r1.jcs"], ["linked", "keep.json"]))));

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(root, "entities", "n_a", "records", "r1.jcs")));
    }

    [Fact]
    public async Task APublishStepWhoseTargetHasALinkedParentFolderWritesNothing()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var staged = await WriteOutsideAsync(root, "_transactions", "staged", "j1", "0.json");

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("publish", ["linked", "r1.jcs"], ["_transactions", "staged", "j1", "0.json"]))));

        Assert.Empty(Directory.GetFiles(outside));
        Assert.True(File.Exists(staged));
    }

    // One seeded store for each kind of key, built once; every test gets a copy.
    private static readonly ConcurrentDictionary<Keys, Lazy<Task<string>>> Seeds = new();

    internal static async Task<string> SeedAsync(Keys keys)
    {
        var built = await Seeds.GetOrAdd(keys, kind => new Lazy<Task<string>>(() => BuildSeedAsync(kind))).Value;
        var root = NewDirectory();
        JsonColdStoreStoreCopies.Copy(built, root);
        return root;
    }

    private static async Task<string> BuildSeedAsync(Keys keys)
    {
        var root = NewDirectory();
        await using var context = new KeyedContext(root, keys);
        context.Items.AddRange(new Item { Id = 1, Name = "one" }, new Item { Id = 2, Name = "two" });
        await context.SaveChangesAsync();
        return root;
    }

    private static async Task<string[]> NamesAsync(string root, Keys keys)
    {
        await using var context = new KeyedContext(root, keys);
        return (await context.Items.AsNoTracking().ToListAsync())
            .Select(item => item.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // Stages the save of one added item up to its commit point and applies none of it.
    private static async Task<JsonColdStoreJournalEntry> StageAsync(string root, Keys keys, Item item)
    {
        await using var context = new KeyedContext(root, keys);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(OptionsOf(context), acquireWriterLock: true);
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context));
        await store.WriteEntityAsync(item);
        return await session.Records.Journal.StageAsync(session.Records.Overlay!);
    }

    private static JsonColdStoreOptions OptionsOf(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;

    private static long Commits(string root) =>
        JsonColdStoreCommitSequence.ReadCount(new JsonColdStoreOptionsBuilder(root).Build());

    internal static string[] PendingManifests(string root)
    {
        var pending = Path.Combine(root, "_transactions", "pending");
        return Directory.Exists(pending) ? Directory.GetFiles(pending, "*.json") : [];
    }

    // Every file but the locks and the event log, with its content.
    private static string[] FilesBesidesLog(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "_locks" + Path.DirectorySeparatorChar)
                && !path.Contains(Path.DirectorySeparatorChar + "_events" + Path.DirectorySeparatorChar)
                && !path.EndsWith("commits.json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(path => path + " " + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static JsonColdStoreJournal Journal(string root) =>
        new(new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build(), protectManifests: false);

    private static JsonColdStoreJournalManifest Manifest(params JsonColdStoreJournalOperation[] operations) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, operations);

    private static async Task<(string Root, string Outside)> NewStoreWithLinkAsync()
    {
        var root = await SeedAsync(Keys.Integrity);
        var outside = NewDirectory();
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(root, "linked"),
            outside,
            nameof(JsonColdStoreKeyedJournalTests));
        return (root, outside);
    }

    private static async Task<string> WriteOutsideAsync(string directory, params string[] segments)
    {
        var file = Path.Combine([directory, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "{}");
        return file;
    }

    // Takes away write access to a folder; on Windows, holds the files in it, one of which the commit has to replace.
    // All of them: the names of an encrypted store depend on its random id, so the first one can be any record's.
    private sealed class FolderBlocker(string directory) : IDisposable
    {
        private readonly List<FileStream> _handles = [];
        private bool _blocked;

        internal void Block()
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var held in Directory.GetFiles(directory))
                    _handles.Add(new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            else
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            _blocked = true;
        }

        public void Dispose()
        {
            if (!_blocked)
                return;

            foreach (var handle in _handles)
                handle.Dispose();
            _handles.Clear();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            _blocked = false;
        }
    }

    internal sealed class KeyedContext(string directory, Keys keys, Action<EventData>? log = null) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Other> Others => Set<Other>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (log is not null)
                optionsBuilder.LogTo((_, level) => level >= LogLevel.Warning, log);
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false).UseReadRetry(0, TimeSpan.Zero).UseTransactionReplay(0);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                var key = new byte[32];
                if (keys == Keys.Encryption)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(key));
                else
                    builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(key));
            });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.HasIndex(item => item.Name);
            });
            modelBuilder.Entity<Other>().Property(other => other.Id).ValueGeneratedNever();
        }
    }

    internal sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    internal sealed class Other
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }
}

public sealed class JsonColdStoreKeyedJournalCancellationTests
{
    private const int Records = 200;

    [Theory]
    [InlineData(Keys.Encryption, false)]
    [InlineData(Keys.Integrity, false)]
    [InlineData(Keys.Encryption, true)]
    [InlineData(Keys.Integrity, true)]
    public async Task ASaveCancelledOnceItsManifestExistsCommitsAndKeepsTheData(Keys keys, bool inTransaction)
    {
        var root = await SeedAsync(keys);
        var pending = Path.Combine(root, "_transactions", "pending");
        Directory.CreateDirectory(pending);
        using var cancellation = new CancellationTokenSource();
        using var watcher = new FileSystemWatcher(pending, "*.json");
        watcher.Created += (_, _) => cancellation.Cancel();
        watcher.Renamed += (_, _) => cancellation.Cancel();
        watcher.EnableRaisingEvents = true;

        await using (var context = new KeyedContext(root, keys))
        {
            context.Items.AddRange(Enumerable.Range(10, Records).Select(id => new Item { Id = id, Name = "n" + id }));
            if (inTransaction)
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                await context.SaveChangesAsync();
                await transaction.CommitAsync(cancellation.Token);
            }
            else
            {
                Assert.Equal(Records, await context.SaveChangesAsync(cancellation.Token));
            }
        }

        Assert.True(cancellation.IsCancellationRequested, "the token was never cancelled, so the test proves nothing");
        Assert.Empty(PendingManifests(root));
        await using var verify = new KeyedContext(root, keys);
        Assert.Equal(Records + 2, await verify.Items.CountAsync());
    }
}
