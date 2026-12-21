using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// The other ways to read a store, while a save is half applied (records 1 and 3 written, 2 deleted, as in
// JsonColdStoreDirectReadTests). Old state: records 1=a, 2=b. New state: records 1=overwritten, 3=new.
public sealed class JsonColdStoreReaderAuditTests
{
    [Fact]
    public async Task QueriesCountAnyAndFindWaitForTheSaveAndSeeTheNewState()
    {
        var root = NewDirectory();
        SeedStore(root);
        await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);
        var count = Task.Run(() => context.Accounts.AsNoTracking().Count());
        var any = Task.Run(() => context.Accounts.AsNoTracking().Any(a => a.Id == 2));
        var found = Task.Run(() => context.Accounts.AsNoTracking().FirstOrDefault(a => a.Id == 3)?.Name);
        var indexed = Task.Run(() => context.Accounts.AsNoTracking().Where(a => a.Name == "b").Count());
        await FinishTheSaveSoonAsync(root);

        Assert.Equal(2, await count);
        Assert.False(await any);
        Assert.Equal("new", await found);
        Assert.Equal(0, await indexed);
    }

    [Fact]
    public async Task CanConnectDoesNotLookAtRecordsSoItAnswersTheSameDuringTheSave()
    {
        var root = NewDirectory();
        SeedStore(root);
        await StagePartlyAppliedSaveAsync(root);

        using var context = NewContext(root);

        Assert.True(await context.Database.CanConnectAsync());
    }

    [Fact]
    public async Task DiagnosticsCountFilesNotSavesSoTheyShowTheHalfStateAndReportThePendingSaveAlongside()
    {
        var root = NewDirectory();
        SeedStore(root);
        using var context = NewContext(root);
        var before = await context.Database.GetJsonColdStoreDiagnosticsAsync();
        await StagePartlyAppliedSaveAsync(root);

        var during = await context.Database.GetJsonColdStoreDiagnosticsAsync();

        Assert.Equal(2, before.RecordFileCount);
        Assert.Equal(1, during.PendingManifestCount);
        // Neither the old (2) nor the new (2) number of records: diagnostics census the files as they are.
        Assert.Equal(1, during.RecordFileCount);
    }

    // The entry is committed and its first operations are applied; a writer is "still publishing".
    private static async Task StagePartlyAppliedSaveAsync(string root)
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
    private static async Task FinishTheSaveSoonAsync(string root)
    {
        await Task.Delay(300);
        await Task.Run(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(OptionsFor(root));
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);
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
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-readeraudit-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static JsonColdStoreOptions OptionsFor(string root) =>
        new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();

    private static AuditContext NewContext(string root)
    {
        var builder = new DbContextOptionsBuilder<AuditContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new AuditContext(builder.Options);
    }

    private sealed class AuditContext(DbContextOptions<AuditContext> options) : DbContext(options)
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
