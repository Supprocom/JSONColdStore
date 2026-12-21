using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>A save counts from the moment its manifest is in pending/. These tests keep it counted.</summary>
public sealed class JsonColdStoreRecoveryTests
{
    private const int FailedSavesKeptEventId = 63011;

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public async Task AManifestThatCantBeReadStopsTheOpeningAndChangesNothing(int filesInPlace)
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var entry = await StageSaveAsync(options, context.Model);
        foreach (var operation in entry.Manifest.Operations.Take(filesInPlace))
            PutInPlace(root, operation);

        var orphan = Path.Combine(root, "_transactions", "staged", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(orphan);
        await File.WriteAllTextAsync(Path.Combine(orphan, "0.json"), "never counted");
        var before = Snapshot(root);

        var exception = await Assert.ThrowsAsync<IOException>(() => OpenAndDisposeAsync(options, hold: ManifestPath(root, entry.JournalId)));

        Assert.Contains("already counted", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(root));
        Assert.True(Directory.Exists(orphan));

        // Once the file can be read, the save is finished.
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        Assert.Equal(["1", "3"], RecordIds(root, "JournalAccount"));
        using var verify = NewContext(root);
        Assert.Equal("renamed", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("new", verify.Accounts.Single(a => a.Id == 3).Name);
        Assert.Equal("changed", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Theory]
    [InlineData("cut")]
    [InlineData("unknown-step")]
    public async Task ADamagedManifestIsSetAsideWithAllItsFilesThenTheStoreOpensAndWarns(string damage)
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        var oldBytes = await File.ReadAllBytesAsync(RecordPath(root, "JournalAccount", "1"));
        using var seedContext = NewContext(root);
        var entry = await StageSaveAsync(options, seedContext.Model);
        var staged = entry.Manifest.Operations.Where(o => o.Staged is not null).Select(o => o.Staged![^1]).Order().ToArray();
        Assert.True(staged.Length >= 4);
        await DamageManifestAsync(root, entry, damage);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Contains("1 save", exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        var id = entry.JournalId.ToString("N");
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        Assert.Equal(
            staged,
            Directory.GetFiles(Path.Combine(root, "_transactions", "failed", id)).Select(Path.GetFileName).Order().ToArray());
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "staged", id)));
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(RecordPath(root, "JournalAccount", "1")));

        // The next start works, warns that a folder of kept files is waiting, and counts it.
        var logged = new List<EventData>();
        using (var context = NewContext(root, logged.Add))
        {
            context.Accounts.Add(new JournalAccount { Id = 9, Name = "nine", Version = 1 });
            context.SaveChanges();
            Assert.Equal(1, (await context.Database.GetJsonColdStoreDiagnosticsAsync()).FailedManifestCount);
        }

        var warning = Assert.Single(logged, data => data.EventId.Id == FailedSavesKeptEventId);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Contains("failed", warning.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EveryManifestIsProcessedBeforeTheDamagedOneIsReported()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var good = await StageChangesAsync(options, context.Model, async store =>
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "good", Version = 5 }, typeof(JournalAccount)));
        var bad = await StageChangesAsync(options, context.Model, async store =>
            await store.WriteEntityAsync(new JournalNote { Id = 1, Text = "bad", Version = 5 }, typeof(JournalNote)));
        await DamageManifestAsync(root, bad, "cut");

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(Directory.Exists(Path.Combine(root, "_transactions", "failed", bad.JournalId.ToString("N"))));
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "failed", good.JournalId.ToString("N"))));
        using var verify = NewContext(root);
        Assert.Equal("good", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("one", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Fact]
    public async Task ASetAsideThatWasKilledAfterTheFirstMoveLosesNothingAndFinishes()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var entry = await StageSaveAsync(options, context.Model);
        await DamageManifestAsync(root, entry, "cut");
        var id = entry.JournalId.ToString("N");
        var failedDirectory = Path.Combine(root, "_transactions", "failed");
        Directory.CreateDirectory(failedDirectory);
        Directory.Move(Path.Combine(root, "_transactions", "staged", id), Path.Combine(failedDirectory, id));
        var kept = Directory.GetFiles(Path.Combine(failedDirectory, id)).Length;

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(File.Exists(Path.Combine(failedDirectory, id + ".json")));
        Assert.Equal(kept, Directory.GetFiles(Path.Combine(failedDirectory, id)).Length);
        Assert.True(kept >= 4);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    [Fact]
    public async Task ADamagedOldFormatManifestKeepsItsStagedFile()
    {
        var root = NewDirectory();
        var options = FastOptionsFor(root);
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Old", "1", envelope: false);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(targetSegments, payloadLength: 9, envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, manifest.StagedPathSegments!, "{\"v\":2}\n"u8.ToArray(), fsync: false);
        var manifestPath = ManifestPath(root, manifest.ManifestId);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, "{ \"manifestId\": ");
        var id = manifest.ManifestId.ToString("N");

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Equal(
            "{\"v\":2}\n",
            await File.ReadAllTextAsync(Path.Combine(root, "_transactions", "failed", id, Path.GetFileName(manifest.StagedPathSegments![^1]))));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        Assert.False(File.Exists(manifestPath));
    }

    private static async Task OpenAndDisposeAsync(JsonColdStoreOptions options, string hold)
    {
        // A second handle that shares nothing: the manifest can't be read while it is open.
        using var handle = new FileStream(hold, FileMode.Open, FileAccess.Read, FileShare.None);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    private static async Task DamageManifestAsync(string root, JsonColdStoreJournalEntry entry, string damage)
    {
        var path = ManifestPath(root, entry.JournalId);
        if (damage == "cut")
        {
            var bytes = await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)]);
            return;
        }

        var json = JsonNode.Parse(await File.ReadAllBytesAsync(path))!;
        json["operations"]![0]!["action"] = "frobnicate";
        await File.WriteAllTextAsync(path, json.ToJsonString());
    }

    private static void PutInPlace(string root, JsonColdStoreJournalOperation operation)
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

    private static Task<JsonColdStoreJournalEntry> StageSaveAsync(JsonColdStoreOptions options, IModel model) =>
        StageChangesAsync(options, model, async store =>
        {
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "renamed", Version = 9 }, typeof(JournalAccount));
            await store.DeleteEntityAsync(new JournalAccount { Id = 2 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalAccount { Id = 3, Name = "new", Version = 5 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalNote { Id = 1, Text = "changed", Version = 5 }, typeof(JournalNote));
        });

    private static async Task<JsonColdStoreJournalEntry> StageChangesAsync(
        JsonColdStoreOptions options,
        IModel model,
        Func<JsonColdStoreEntityRecordStore, Task> changes)
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var batch = new JsonColdStoreJournalBatch();
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(model), batch);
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

    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Where(file => !file.StartsWith("_locks", StringComparison.Ordinal))
            .ToDictionary(file => file, file => Convert.ToHexString(File.ReadAllBytes(Path.Combine(root, file))));

    /// <summary>Linux: the records folder can't be written. Windows: a handle on a record without delete sharing.</summary>
    private sealed class ReplaceBlocker(string recordsDirectory) : IDisposable
    {
        private FileStream? _handle;

        internal void Block()
        {
            if (OperatingSystem.IsWindows())
            {
                _handle = new FileStream(
                    Path.Combine(recordsDirectory, "1.json"),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);
                return;
            }

            File.SetUnixFileMode(recordsDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            _handle?.Dispose();
            _handle = null;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    recordsDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-recovery-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static JsonColdStoreOptions FastOptionsFor(string root) =>
        new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseReadRetry(0, TimeSpan.Zero)
            .UseTransactionReplay(0)
            .Build();

    private static RecoveryContext NewContext(string root, Action<EventData>? log = null)
    {
        var builder = new DbContextOptionsBuilder<RecoveryContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseTransactionReplay(0)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        if (log is not null)
            builder.LogTo((_, level) => level >= LogLevel.Warning, log);

        return new RecoveryContext(builder.Options);
    }

    private static string ManifestPath(string root, Guid id) =>
        Path.Combine(root, "_transactions", "pending", id.ToString("N") + ".json");

    private static string RecordsDirectory(string root, string entity) =>
        Path.Combine(root, "entities", JsonColdStoreNameEncoder.EncodePathSegment(EntityName(entity)), "records");

    private static string RecordPath(string root, string entity, string id) =>
        Path.Combine(RecordsDirectory(root, entity), id + ".json");

    private static string[] RecordIds(string root, string entity) =>
        Directory.GetFiles(RecordsDirectory(root, entity), "*.json")
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string ReadAccountName(string root, int id) =>
        JsonDocument.Parse(File.ReadAllBytes(RecordPath(root, "JournalAccount", id.ToString()))).RootElement
            .GetProperty("Name").GetString()!;

    private static string EntityName(string entity)
    {
        using var context = NewContext(NewDirectory());
        return JsonColdStoreModelDescriptor.Create(context.Model)
            .FindEntity(entity == "JournalAccount" ? typeof(JournalAccount) : typeof(JournalNote)).EntityName;
    }

    private sealed class RecoveryContext(DbContextOptions<RecoveryContext> options) : DbContext(options)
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
