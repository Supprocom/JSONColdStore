using System.Collections.Concurrent;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using static JSONColdStore.Tests.JsonColdStoreSavedFilesTests;

namespace JSONColdStore.Tests;

/// <summary>
/// A store with a key writes down what it saved (hashes.json, _heads.json) and applies the files of a save as one
/// unit: a file put back is refused, and a save stopped anywhere is either finished or not made.
/// </summary>
public sealed class JsonColdStoreSavedFilesTests
{
    public enum Keys
    {
        Encryption,
        Integrity,
    }

    [Theory]
    [InlineData(Keys.Encryption, "records")]
    [InlineData(Keys.Integrity, "records")]
    [InlineData(Keys.Encryption, "indexes")]
    [InlineData(Keys.Integrity, "indexes")]
    [InlineData(Keys.Encryption, "_model.json")]
    [InlineData(Keys.Encryption, "counters.json")]
    [InlineData(Keys.Integrity, "counters.json")]
    [InlineData(Keys.Integrity, "hashes.json")]
    public async Task AFilePutBackFromBeforeIsRefused(Keys keys, string kind)
    {
        var directory = await SeedAsync(keys);
        var file = FileOf(directory, kind);
        var earlier = File.ReadAllBytes(file);
        if (kind == "_model.json")
        {
            // The model is written once, so another writing of the same model stands for an earlier one.
            await using var context = new SavedContext(directory, keys);
            var options = context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options, acquireWriterLock: false);
            var place = JsonColdStoreFilePath.Of("_model.json");
            var json = JsonColdStorePayloadCodec.Decode(earlier, session.Options, place);
            earlier = JsonColdStorePayloadCodec.Encode(json, session.Options, place);
        }
        else
        {
            await ChangeAsync(directory, keys, "a", "later");
        }

        File.WriteAllBytes(file, earlier);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            if (kind == "counters.json")
                await AddAsync(directory, keys, "b");
            else
                await ReadByTextAsync(directory, keys, "later");
        });
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ARepairAskedToTakeTheFilesTakesARecordPutBack(Keys keys)
    {
        var directory = await SeedAsync(keys);
        var file = FileOf(directory, "records");
        var earlier = File.ReadAllBytes(file);
        await ChangeAsync(directory, keys, "a", "later");
        File.WriteAllBytes(file, earlier);

        await using (var context = new SavedContext(directory, keys))
            await Assert.ThrowsAnyAsync<Exception>(() => context.Database.RepairJsonColdStoreAsync());
        await using (var context = new SavedContext(directory, keys))
            _ = await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        Assert.Equal(["a:first"], await ReadAsync(directory, keys));
        Assert.Single(await ReadByTextAsync(directory, keys, "first"));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ASaveStoppedBeforeItsManifestIsNotMade(Keys keys)
    {
        var directory = await SeedAsync(keys);
        var entry = await StageAsync(directory, keys, "b");
        File.Delete(Path.Combine([directory, .. JsonColdStoreJournal.GetManifestPathSegments(entry.JournalId)]));

        Assert.Equal(["a:first"], await ReadAsync(directory, keys));
        await AddAsync(directory, keys, "c");
        Assert.Equal(["a:first", "c:first"], await ReadAsync(directory, keys));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task AReaderBesideAWriterIsNeverRefused(Keys keys)
    {
        var directory = await SeedAsync(keys);

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
                await ChangeAsync(directory, keys, "a", "text" + i);
        });
        while (!writer.IsCompleted)
            Assert.Single(await ReadAsync(directory, keys));

        await writer;
    }

    // One store with the note "a" for each kind of key, built once; every test gets a copy.
    private static readonly ConcurrentDictionary<Keys, Lazy<Task<string>>> Seeds = new();

    internal static async Task<string> SeedAsync(Keys keys)
    {
        var built = await Seeds.GetOrAdd(keys, kind => new Lazy<Task<string>>(async () =>
        {
            var first = NewDirectory();
            await AddAsync(first, kind, "a");
            return first;
        })).Value;
        var directory = NewDirectory();
        JsonColdStoreStoreCopies.Copy(built, directory);
        return directory;
    }

    // Stages the save of one added note up to its commit point and applies none of it.
    internal static async Task<JsonColdStoreJournalEntry> StageAsync(string directory, Keys keys, string id)
    {
        await using var context = new SavedContext(directory, keys);
        var options = context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options, acquireWriterLock: true);
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context));
        await store.WriteEntityAsync(new SavedNote { Id = id, Text = "first" });
        return await session.Records.Journal.StageAsync(session.Records.Overlay!);
    }

    private static string FileOf(string directory, string kind) => kind switch
    {
        "_model.json" => Path.Combine(directory, "_model.json"),
        "counters.json" => Path.Combine(directory, "_transactions", "counters.json"),
        "hashes.json" => Directory.GetFiles(Path.Combine(directory, "entities"), "hashes.json", SearchOption.AllDirectories).Single(),
        _ => Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == kind),
    };

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task AddAsync(string directory, Keys keys, string id)
    {
        await using var context = new SavedContext(directory, keys);
        context.Notes.Add(new SavedNote { Id = id, Text = "first" });
        await context.SaveChangesAsync();
    }

    private static async Task ChangeAsync(string directory, Keys keys, string id, string text)
    {
        await using var context = new SavedContext(directory, keys);
        var note = await context.Notes.SingleAsync(item => item.Id == id);
        note.Text = text;
        await context.SaveChangesAsync();
    }

    internal static async Task<string[]> ReadAsync(string directory, Keys keys)
    {
        await using var context = new SavedContext(directory, keys);
        return (await context.Notes.AsNoTracking().ToListAsync())
            .Select(note => note.Id + ":" + note.Text)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // Through the index on Text.
    internal static async Task<SavedNote[]> ReadByTextAsync(string directory, Keys keys, string text)
    {
        await using var context = new SavedContext(directory, keys);
        return await context.Notes.AsNoTracking().Where(note => note.Text == text).ToArrayAsync();
    }

    private sealed class SavedContext(string directory, Keys keys) : DbContext
    {
        public DbSet<SavedNote> Notes => Set<SavedNote>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                var key = new byte[32];
                if (keys == Keys.Encryption)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(key));
                else
                    builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(key));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SavedNote>().HasIndex(note => note.Text);
            modelBuilder.Entity<SavedNote>().Property(note => note.Version).IsRowVersion();
        }
    }

    internal sealed class SavedNote
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";

        public ulong Version { get; set; }
    }
}

public sealed class JsonColdStoreSavedFilesStoppedSaveTests
{
    // The save of "b" is stopped after its manifest is written and after each number of its steps.
    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task ASaveStoppedAfterAnyStepIsFinishedByTheNextAccess(Keys keys)
    {
        var steps = (await StageAsync(await SeedAsync(keys), keys, "b")).Manifest.Operations.Length;
        // From none of the steps applied to all of them.
        await JsonColdStoreStoreCopies.AtPointsAsync(0, steps, async applied =>
        {
            var directory = await SeedAsync(keys);
            var entry = await StageAsync(directory, keys, "b");
            Assert.Equal(steps, entry.Manifest.Operations.Length);
            foreach (var operation in entry.Manifest.Operations.Take(applied))
            {
                var target = Path.Combine([directory, .. operation.Target]);
                if (operation.Staged is null)
                {
                    File.Delete(target);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(Path.Combine([directory, .. operation.Staged]), target, overwrite: true);
            }

            Assert.Equal(["a:first", "b:first"], await ReadAsync(directory, keys));
            Assert.Equal(2, (await ReadByTextAsync(directory, keys, "first")).Length);
        });
    }
}
