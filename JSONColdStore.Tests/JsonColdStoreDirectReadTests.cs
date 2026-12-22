using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreDirectReadTests
{
    [Fact]
    public async Task ReadWaitsForAPartlyAppliedSaveAndReturnsTheNewState()
    {
        var root = NewDirectory();
        SeedStore(root);
        var writerLock = await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);
        var read = context.Database.ReadJsonColdStoreAsync<DirectAccount>(2);
        var readNew = context.Database.ReadJsonColdStoreAsync<DirectAccount>(3);
        await FinishTheSaveSoonAsync(root, writerLock);

        Assert.Null(await read);
        Assert.Equal("new", (await readNew)!.Name);
    }

    [Fact]
    public async Task ScanWaitsForAPartlyAppliedSaveAndReturnsTheNewState()
    {
        var root = NewDirectory();
        SeedStore(root);
        var writerLock = await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);
        var scan = context.Database.ScanJsonColdStoreAsync<DirectAccount>();
        await FinishTheSaveSoonAsync(root, writerLock);

        Assert.Equal(["1=overwritten", "3=new"], (await scan).OrderBy(a => a.Id).Select(a => $"{a.Id}={a.Name}"));
    }

    [Fact]
    public async Task ReadIndexWaitsForAPartlyAppliedSaveAndReturnsTheNewState()
    {
        var root = NewDirectory();
        SeedStore(root);
        var writerLock = await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);
        var gone = context.Database.ReadJsonColdStoreIndexAsync<DirectAccount>(nameof(DirectAccount.Name), "b");
        var added = context.Database.ReadJsonColdStoreIndexAsync<DirectAccount>(nameof(DirectAccount.Name), "new");
        await FinishTheSaveSoonAsync(root, writerLock);

        Assert.Empty(await gone);
        Assert.Equal([3], (await added).Select(a => a.Id));
    }

    [Fact]
    public async Task VerifyWaitsForAPartlyAppliedSaveAndPassesOnTheNewState()
    {
        var root = NewDirectory();
        SeedStore(root);
        var writerLock = await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);
        var verify = context.Database.VerifyJsonColdStoreAsync();
        await FinishTheSaveSoonAsync(root, writerLock);

        Assert.Equal(2, (await verify).VerifiedRecords);
    }

    [Fact]
    public async Task ScanDuringSavesOfTwoRecordsWithTheSameNumberNeverSeesTwoNumbers()
    {
        var root = NewDirectory();
        SeedStore(root);
        var writing = true;
        var mixed = new List<string>();
        var scans = 0;

        var writer = Task.Run(async () =>
        {
            try
            {
                for (var number = 1; number <= 150; number++)
                {
                    using var context = NewContext(root);
                    // Both records are always written: a query could come back short while saves run.
                    context.Accounts.UpdateRange(
                        new DirectAccount { Id = 1, Name = "a", Version = number },
                        new DirectAccount { Id = 2, Name = "b", Version = number });

                    await context.SaveChangesAsync();
                }
            }
            finally
            {
                writing = false;
            }
        });
        var reader = Task.Run(async () =>
        {
            using var context = NewContext(root);
            while (writing)
            {
                var accounts = await context.Database.ScanJsonColdStoreAsync<DirectAccount>();
                scans++;
                if (accounts.Where(a => a.Id <= 2).Select(a => a.Version).Distinct().Count() > 1)
                    mixed.Add(string.Join(',', accounts.OrderBy(a => a.Id).Select(a => $"{a.Id}:{a.Version}")));
            }
        });

        await Task.WhenAll(writer, reader);

        Assert.True(scans > 0);
        Assert.Empty(mixed);
    }

    // The entry is committed and its first operations are applied; a writer is "still publishing".
    /// <summary>Leaves a save half applied and returns the writer lock of its writer, who is still alive.</summary>
    private static async Task<JsonColdStoreDatabaseLock> StagePartlyAppliedSaveAsync(string root)
    {
        await StagePartlyAppliedSaveCoreAsync(root);
        return await JsonColdStoreDatabaseLock.AcquireAsync(OptionsFor(root));
    }

    private static async Task StagePartlyAppliedSaveCoreAsync(string root)
    {
        var options = OptionsFor(root);
        using var context = NewContext(root);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var batch = new JsonColdStoreJournalBatch();
        var store = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(context.Model),
            batch);
        await store.WriteEntityAsync(new DirectAccount { Id = 1, Name = "overwritten", Version = 5 }, typeof(DirectAccount));
        await store.DeleteEntityAsync(new DirectAccount { Id = 2 }, typeof(DirectAccount));
        await store.WriteEntityAsync(new DirectAccount { Id = 3, Name = "new", Version = 5 }, typeof(DirectAccount));
        var entry = await session.Records.Journal.StageAsync(batch);

        foreach (var operation in entry.Manifest.Operations.Take(4))
        {
            if (operation.Action == JsonColdStoreJournal.PublishAction)
            {
                File.Move(
                    Path.Combine([root, .. operation.Staged!]),
                    Path.Combine([root, .. operation.Target]),
                    overwrite: true);
            }
            else
            {
                File.Delete(Path.Combine([root, .. operation.Target]));
            }
        }

        Assert.True(JsonColdStoreCommitSequence.HasPendingManifest(options));
    }

    // Opening a session with the writer lock completes the pending manifest, as a restarted writer would.
    private static async Task FinishTheSaveSoonAsync(string root, JsonColdStoreDatabaseLock writerLock)
    {
        await Task.Delay(300);
        await Task.Run(async () =>
        {
            // The writer finishes its own save while it still holds the lock; a reader never takes it from a live writer.
            using (writerLock)
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(OptionsFor(root), writerLock);
                Assert.Equal(1, session.RecoveryResult.CompletedManifests);
            }
        });
    }

    private static void SeedStore(string root)
    {
        using var context = NewContext(root);
        context.Database.EnsureCreated();
        context.Accounts.AddRange(
            new DirectAccount { Id = 1, Name = "a", Version = 0 },
            new DirectAccount { Id = 2, Name = "b", Version = 0 });
        context.SaveChanges();
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-directread-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static JsonColdStoreOptions OptionsFor(string root) =>
        new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();

    private static DirectContext NewContext(string root)
    {
        var builder = new DbContextOptionsBuilder<DirectContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new DirectContext(builder.Options);
    }

    private sealed class DirectContext(DbContextOptions<DirectContext> options) : DbContext(options)
    {
        public DbSet<DirectAccount> Accounts => Set<DirectAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DirectAccount>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Name);
            });
        }
    }

    private sealed class DirectAccount
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Version { get; set; }
    }
}
