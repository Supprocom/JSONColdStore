using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreJournalTests
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    [Fact]
    public async Task MultiEntitySaveIsOneJournalEntryAndLeavesMatchingFiles()
    {
        var root = NewDirectory();
        SeedStore(root);
        var before = JsonColdStoreCommitSequence.ReadCount(OptionsFor(root));
        var pending = Path.Combine(root, "_transactions", "pending");
        var seenManifests = new HashSet<string>(StringComparer.Ordinal);
        using var stopWatching = new CancellationTokenSource();
        var watcher = Task.Run(() =>
        {
            while (!stopWatching.IsCancellationRequested)
            {
                if (Directory.Exists(pending))
                {
                    foreach (var file in Directory.GetFiles(pending, "*.json"))
                        seenManifests.Add(Path.GetFileName(file));
                }
            }
        });

        using (var context = NewContext(root))
        {
            var accounts = context.Accounts.OrderBy(a => a.Id).ToList();
            accounts[0].Name = "renamed";
            context.Accounts.Remove(accounts[1]);
            context.Accounts.Add(new JournalAccount { Id = 4, Name = "four", Version = 1 });
            var notes = context.Notes.OrderBy(n => n.Id).ToList();
            notes[0].Text = "changed";
            context.Notes.Remove(notes[1]);
            context.Notes.Add(new JournalNote { Id = 3, Text = "three", Version = 1 });
            Assert.Equal(6, context.SaveChanges());
        }

        await stopWatching.CancelAsync();
        await watcher;

        Assert.True(seenManifests.Count <= 1);
        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(OptionsFor(root)));
        Assert.Empty(Directory.GetFiles(pending));
        Assert.Equal(["1", "4"], RecordIds(root, typeof(JournalAccount)));
        Assert.Equal(["1", "3"], RecordIds(root, typeof(JournalNote)));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        AssertHashesMatchRecords(root, typeof(JournalNote));
        await AssertIndexesMatchRecordsAsync(root);
        using var verify = NewContext(root);
        Assert.Equal("renamed", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("changed", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Fact]
    public async Task OneSaveWritesOnePlainIndentedManifestListingEveryFile()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        using var context = NewContext(root);

        var entry = await StageChangesAsync(options, context.Model, async store =>
        {
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "renamed", Version = 9 }, typeof(JournalAccount));
            await store.DeleteEntityAsync(new JournalAccount { Id = 2 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalNote { Id = 3, Text = "three", Version = 1 }, typeof(JournalNote));
        });

        var manifestFiles = Directory.GetFiles(Path.Combine(root, "_transactions", "pending"));
        var manifestPath = Assert.Single(manifestFiles);
        Assert.Equal(entry.JournalId.ToString("N") + ".json", Path.GetFileName(manifestPath));
        var text = await File.ReadAllTextAsync(manifestPath);
        Assert.Contains(Environment.NewLine + "  ", text);
        var manifest = JsonSerializer.Deserialize<JsonColdStoreJournalManifest>(text, ManifestJsonOptions)!;
        var accountSegment = EntitySegment(typeof(JournalAccount));
        var targets = manifest.Operations.Select(o => string.Join('/', o.Target)).ToArray();
        Assert.Contains($"entities/{accountSegment}/records/1.json", targets);
        Assert.Contains($"entities/{accountSegment}/records/2.json", targets);
        Assert.Contains($"entities/{accountSegment}/hashes.json", targets);
        Assert.Contains(targets, t => t.StartsWith($"entities/{accountSegment}/indexes/", StringComparison.Ordinal));
        Assert.Contains($"entities/{EntitySegment(typeof(JournalNote))}/records/3.json", targets);
        Assert.Equal(
            JsonColdStoreJournal.DeleteAction,
            manifest.Operations.Single(o => o.Target[^1] == "2.json").Action);
        Assert.All(
            manifest.Operations.Where(o => o.Action == JsonColdStoreJournal.PublishAction),
            o => Assert.True(File.Exists(Path.Combine([root, .. o.Staged!]))));

        // Nothing is visible before the entry is published.
        Assert.Equal(["1", "2"], RecordIds(root, typeof(JournalAccount)));

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        Assert.Equal(1, session.RecoveryResult.CompletedManifests);
        Assert.Equal(["1"], RecordIds(root, typeof(JournalAccount)));
        Assert.Equal(["1", "2", "3"], RecordIds(root, typeof(JournalNote)));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        AssertHashesMatchRecords(root, typeof(JournalNote));
    }

    [Fact]
    public async Task StoredHashIsTheSha256OfTheRecordFileBytes()
    {
        var root = NewDirectory();
        SeedStore(root);
        using var context = NewContext(root);
        var account = context.Accounts.Single(a => a.Id == 1);
        account.Name = "hashed";
        context.SaveChanges();

        var options = OptionsFor(root);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context.Model));
        var entityName = EntityName(context.Model, typeof(JournalAccount));
        var bytes = await File.ReadAllBytesAsync(RecordPath(root, typeof(JournalAccount), "1"));

        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            await store.ReadRecordHashAsync(entityName, "1"));
        Assert.Null(await store.ReadRecordHashAsync(entityName, "99"));
    }

    [Fact]
    public async Task StagedFilesWithoutAManifestAreDeletedAndTheOldDataStays()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var oldBytes = await File.ReadAllBytesAsync(RecordPath(root, typeof(JournalAccount), "1"));
        var oldHashes = await File.ReadAllBytesAsync(HashesPath(root, typeof(JournalAccount)));
        using var context = NewContext(root);

        var entry = await StageChangesAsync(options, context.Model, async store =>
        {
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "lost", Version = 7 }, typeof(JournalAccount));
            await store.DeleteEntityAsync(new JournalAccount { Id = 2 }, typeof(JournalAccount));
        });

        // The crash happened before the manifest was renamed into place.
        File.Delete(Path.Combine(root, "_transactions", "pending", entry.JournalId.ToString("N") + ".json"));
        var stagedDirectory = Path.Combine(root, "_transactions", "staged", entry.JournalId.ToString("N"));
        Assert.True(Directory.Exists(stagedDirectory));

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
        {
            Assert.Equal(0, session.RecoveryResult.CompletedManifests);
            Assert.Equal(1, session.RecoveryResult.DeletedOrphanedStagedWrites);
        }

        Assert.False(Directory.Exists(stagedDirectory));
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(RecordPath(root, typeof(JournalAccount), "1")));
        Assert.Equal(oldHashes, await File.ReadAllBytesAsync(HashesPath(root, typeof(JournalAccount))));
        Assert.Equal(["1", "2"], RecordIds(root, typeof(JournalAccount)));
        using var verify = NewContext(root);
        Assert.Equal("a", verify.Accounts.Single(a => a.Id == 1).Name);
    }

    [Fact]
    public async Task ACommittedEntryIsAppliedInFullAfterACrashDuringPublish()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using var context = NewContext(root);

        var entry = await StageChangesAsync(options, context.Model, async store =>
        {
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "overwritten", Version = 5 }, typeof(JournalAccount));
            await store.DeleteEntityAsync(new JournalAccount { Id = 2 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalAccount { Id = 3, Name = "new", Version = 5 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalNote { Id = 1, Text = "overwritten", Version = 5 }, typeof(JournalNote));
        });

        // The crash happened after the manifest existed, with the first four steps already published.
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

        Assert.True(File.Exists(Path.Combine(root, "_transactions", "pending", entry.JournalId.ToString("N") + ".json")));
        Assert.Equal(before, JsonColdStoreCommitSequence.ReadCount(options));

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(options));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "_transactions", "staged")));
        Assert.Equal(["1", "3"], RecordIds(root, typeof(JournalAccount)));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        AssertHashesMatchRecords(root, typeof(JournalNote));
        await AssertIndexesMatchRecordsAsync(root);
        using var verify = NewContext(root);
        Assert.Equal("overwritten", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("new", verify.Accounts.Single(a => a.Id == 3).Name);
        Assert.Equal("overwritten", verify.Notes.Single(n => n.Id == 1).Text);
        Assert.Equal(["overwritten", "new"], verify.Accounts.OrderBy(a => a.Id).Select(a => a.Name).ToArray());
    }

    [Fact]
    public async Task ReplayingACommittedEntryTwiceChangesNothingTheSecondTime()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        using var context = NewContext(root);
        var entry = await StageChangesAsync(options, context.Model, async store =>
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "twice", Version = 2 }, typeof(JournalAccount)));

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var recordBytes = await File.ReadAllBytesAsync(RecordPath(root, typeof(JournalAccount), "1"));
        await session.Records.Journal.ReplayAsync(entry.Manifest);

        Assert.Equal(recordBytes, await File.ReadAllBytesAsync(RecordPath(root, typeof(JournalAccount), "1")));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
    }

    [Fact]
    public async Task AnOldFormatManifestIsStillRecoveredAndItsStagedPayloadReplacesAnExistingTarget()
    {
        var root = NewDirectory();
        var options = OptionsFor(root);
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Old", "1", envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, targetSegments, "{\"v\":1}"u8.ToArray(), fsync: false);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(targetSegments, payloadLength: 9, envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, manifest.StagedPathSegments!, "{\"v\":2}\n"u8.ToArray(), fsync: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions),
            fsync: false);

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);

        Assert.Equal(1, session.RecoveryResult.CompletedManifests);
        Assert.Equal("{\"v\":2}\n", await File.ReadAllTextAsync(Path.Combine([root, .. targetSegments])));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
    }

    [Fact]
    public void TransactionCommitIsOneJournalEntry()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using (var context = NewContext(root))
        {
            using var transaction = context.Database.BeginTransaction();
            context.Accounts.Add(new JournalAccount { Id = 10, Name = "ten", Version = 1 });
            var note = context.Notes.Single(n => n.Id == 1);
            note.Text = "in transaction";
            context.Remove(context.Accounts.Single(a => a.Id == 2));
            context.SaveChanges();
            Assert.Equal(before, JsonColdStoreCommitSequence.ReadCount(options));
            transaction.Commit();
        }

        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(options));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Equal(["1", "10"], RecordIds(root, typeof(JournalAccount)));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        AssertHashesMatchRecords(root, typeof(JournalNote));
        using var verify = NewContext(root);
        Assert.Equal("in transaction", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Fact]
    public void SeveralSavesInOneTransactionAreOneJournalEntryOnCommit()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using (var context = NewContext(root))
        {
            using var transaction = context.Database.BeginTransaction();
            var twenty = new JournalAccount { Id = 20, Name = "twenty", Version = 1 };
            context.Accounts.Add(twenty);
            context.SaveChanges();
            twenty.Name = "renamed";
            context.Notes.Add(new JournalNote { Id = 30, Text = "thirty", Version = 1 });
            context.SaveChanges();
            context.Remove(context.Accounts.Single(a => a.Id == 1));
            context.SaveChanges();
            Assert.Equal(before, JsonColdStoreCommitSequence.ReadCount(options));
            Assert.Equal(["1", "2"], RecordIds(root, typeof(JournalAccount)));
            transaction.Commit();
        }

        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(options));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Equal(["2", "20"], RecordIds(root, typeof(JournalAccount)));
        Assert.Equal(["1", "2", "30"], RecordIds(root, typeof(JournalNote)));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        AssertHashesMatchRecords(root, typeof(JournalNote));
        using var verify = NewContext(root);
        Assert.Equal("renamed", verify.Accounts.Single(a => a.Id == 20).Name);
    }

    [Fact]
    public void ARolledBackTransactionWritesNothing()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using (var context = NewContext(root))
        {
            using var transaction = context.Database.BeginTransaction();
            context.Accounts.Add(new JournalAccount { Id = 20, Name = "twenty", Version = 1 });
            context.SaveChanges();
            context.Remove(context.Accounts.Single(a => a.Id == 1));
            context.SaveChanges();
            transaction.Rollback();
        }

        Assert.Equal(before, JsonColdStoreCommitSequence.ReadCount(options));
        Assert.Equal(["1", "2"], RecordIds(root, typeof(JournalAccount)));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
    }

    [Fact]
    public void ExecuteUpdateIsOneJournalEntry()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = OptionsFor(root);
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using (var context = NewContext(root))
        {
            var updated = context.Accounts
                .Where(a => a.Version == 0)
                .ExecuteUpdate(setters => setters.SetProperty(a => a.Version, 3));
            Assert.Equal(2, updated);
        }

        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(options));
        AssertHashesMatchRecords(root, typeof(JournalAccount));
        using var verify = NewContext(root);
        Assert.All(verify.Accounts.AsNoTracking().ToList(), a => Assert.Equal(3, a.Version));
    }

    [Fact]
    public async Task ReadersNeverSeeAHalfAppliedSave()
    {
        var root = NewDirectory();
        using (var seed = NewContext(root))
        {
            seed.Database.EnsureCreated();
            for (var id = 1; id <= 6; id++)
                seed.Accounts.Add(new JournalAccount { Id = id, Name = "n" + id, Version = 0 });

            seed.SaveChanges();
        }

        const int Needed = 50;
        var saves = 0;
        var reads = 0;
        var mixed = 0;
        var stop = false;
        var writer = Task.Run(() =>
        {
            using var context = NewContext(root);
            var accounts = context.Accounts.OrderBy(a => a.Id).ToList();
            for (var version = 1; !Volatile.Read(ref stop) && !(Volatile.Read(ref saves) >= Needed && Volatile.Read(ref reads) >= Needed); version++)
            {
                foreach (var account in accounts)
                    account.Version = version;

                context.SaveChanges();
                Interlocked.Increment(ref saves);
            }
        });

        Exception? readerFailure = null;
        try
        {
            using var reader = NewContext(root);
            while (!writer.IsFaulted && !(Volatile.Read(ref saves) >= Needed && Volatile.Read(ref reads) >= Needed))
            {
                var versions = reader.Accounts.AsNoTracking().Select(a => a.Version).ToList();
                if (versions.Count != 6 || versions.Distinct().Count() != 1)
                    Interlocked.Increment(ref mixed);

                Interlocked.Increment(ref reads);
            }
        }
        catch (Exception ex)
        {
            readerFailure = ex;
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }

        Exception? writerFailure = null;
        try
        {
            await writer;
        }
        catch (Exception ex)
        {
            writerFailure = ex;
        }

        if (writerFailure is not null
            || readerFailure is not null
            || Volatile.Read(ref mixed) != 0
            || Volatile.Read(ref reads) < Needed
            || Volatile.Read(ref saves) < Needed)
        {
            var pendingDirectory = Path.Combine(root, "_transactions", "pending");
            var pendingNames = Directory.Exists(pendingDirectory)
                ? string.Join(", ", Directory.GetFiles(pendingDirectory).Select(Path.GetFileName))
                : "(no folder)";
            Assert.Fail(
                $"saves {Volatile.Read(ref saves)}, reads {Volatile.Read(ref reads)}, mixed reads {Volatile.Read(ref mixed)}, pending: [{pendingNames}]\n"
                + $"writer: {writerFailure?.ToString() ?? "no exception"}\n"
                + $"reader: {readerFailure?.ToString() ?? "no exception"}");
        }
    }

    [Fact]
    public void AReadOnlyQueryOnAFreshStoreCreatesNothing()
    {
        var root = NewDirectory();

        using (var context = NewContext(root))
            Assert.Empty(context.Accounts.AsNoTracking().ToList());

        Assert.False(Directory.Exists(Path.Combine(root, "_transactions")));
        Assert.False(Directory.Exists(Path.Combine(root, "_locks")));
        Assert.Empty(Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories));
    }

    private static async Task<JsonColdStoreJournalEntry> StageChangesAsync(
        JsonColdStoreOptions options,
        IModel model,
        Func<JsonColdStoreEntityRecordStore, Task> changes)
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var batch = new JsonColdStoreJournalBatch();
        var store = new JsonColdStoreEntityRecordStore(
            session,
            JsonColdStoreModelDescriptor.Create(model),
            batch);
        await changes(store);
        return await session.Records.Journal.StageAsync(batch);
    }

    private static void SeedStore(string root)
    {
        using var context = NewContext(root);
        context.Database.EnsureCreated();
        context.Accounts.AddRange(
            new JournalAccount { Id = 1, Name = "a", Version = 0 },
            new JournalAccount { Id = 2, Name = "b", Version = 0 });
        context.Notes.AddRange(
            new JournalNote { Id = 1, Text = "one", Version = 0 },
            new JournalNote { Id = 2, Text = "two", Version = 0 });
        context.SaveChanges();
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-journal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static JsonColdStoreOptions OptionsFor(string root) =>
        new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();

    private static JournalContext NewContext(string root)
    {
        var builder = new DbContextOptionsBuilder<JournalContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new JournalContext(builder.Options);
    }

    private static string EntityName(IModel model, Type type) =>
        JsonColdStoreModelDescriptor.Create(model).FindEntity(type).EntityName;

    private static string EntitySegment(Type type)
    {
        using var context = NewContext(NewDirectory());
        return JsonColdStoreNameEncoder.EncodePathSegment(EntityName(context.Model, type));
    }

    private static string EntityDirectory(string root, Type type) =>
        Path.Combine(root, "entities", EntitySegment(type));

    private static string RecordPath(string root, Type type, string id) =>
        Path.Combine(EntityDirectory(root, type), "records", id + ".json");

    private static string HashesPath(string root, Type type) =>
        Path.Combine(EntityDirectory(root, type), "hashes.json");

    private static string[] RecordIds(string root, Type type) =>
        Directory.GetFiles(Path.Combine(EntityDirectory(root, type), "records"), "*.json")
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static void AssertHashesMatchRecords(string root, Type type)
    {
        var text = File.ReadAllText(HashesPath(root, type));
        Assert.Contains(Environment.NewLine + "  ", text);
        var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(text)!;
        var ids = RecordIds(root, type);
        Assert.Equal(ids, hashes.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var id in ids)
        {
            var bytes = File.ReadAllBytes(RecordPath(root, type, id));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), hashes[id]);
        }
    }

    private static async Task AssertIndexesMatchRecordsAsync(string root)
    {
        using var context = NewContext(root);
        var descriptors = JsonColdStoreModelDescriptor.Create(context.Model);
        var indexStore = new JsonColdStoreIndexStore(OptionsFor(root), protectDocuments: false);
        foreach (var type in new[] { typeof(JournalAccount), typeof(JournalNote) })
        {
            var descriptor = descriptors.FindEntity(type);
            foreach (var index in descriptor.Indexes)
            {
                var indexed = await indexStore.ReadAllRecordIdsAsync(descriptor.EntityName, index.StorageName);
                Assert.Equal(RecordIds(root, type), indexed);
            }
        }
    }

    private sealed class JournalContext(DbContextOptions<JournalContext> options) : DbContext(options)
    {
        public DbSet<JournalAccount> Accounts => Set<JournalAccount>();

        public DbSet<JournalNote> Notes => Set<JournalNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<JournalAccount>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Name);
            });
            modelBuilder.Entity<JournalNote>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Version);
            });
        }
    }

    private sealed class JournalAccount
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Version { get; set; }
    }

    private sealed class JournalNote
    {
        public int Id { get; set; }

        public string Text { get; set; } = string.Empty;

        public int Version { get; set; }
    }
}
