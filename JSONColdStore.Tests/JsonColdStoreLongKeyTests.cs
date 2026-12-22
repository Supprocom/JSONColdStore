using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A save that would need a file name longer than the file system takes is refused before it counts.</summary>
public sealed class JsonColdStoreLongKeyTests
{
    // 186 bytes is the longest key whose record file name, "n_" + base64 + ".json", has 255.
    private const int LongestKey = 186;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AKeyIsSavedIfItsFileNameFitsAndRefusedOtherwise(int length, string how)
    {
        var root = NewDirectory();
        await SeedAsync(root);
        var key = new string('k', length);

        var error = await Record.ExceptionAsync(async () =>
        {
            await using var context = new LongContext(root);
            var item = new Item { Id = key, Name = "long" };
            if (how == "update")
            {
                // Update() of a key that fits needs the record to be there.
                if (length <= LongestKey)
                {
                    await using var first = new LongContext(root);
                    first.Items.Add(new Item { Id = key, Name = "first" });
                    await first.SaveChangesAsync();
                }

                context.Items.Update(item);
                await context.SaveChangesAsync();
            }
            else if (how == "transaction")
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                context.Items.Add(item);
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            else
            {
                context.Items.Add(item);
                await context.SaveChangesAsync();
            }
        });

        if (length <= LongestKey)
        {
            Assert.Null(error);
        }
        else
        {
            var refused = Assert.IsType<DbUpdateException>(error);
            Assert.Contains("too long", refused.Message, StringComparison.Ordinal);
            Assert.Single(refused.Entries);
        }

        await AssertReadableAndWritableAsync(root, length <= LongestKey ? [key, "other"] : ["other"]);
    }

    public static TheoryData<int, string> Cases()
    {
        var cases = new TheoryData<int, string>();
        foreach (var length in new[] { LongestKey, LongestKey + 1, 300, 1000 })
        {
            foreach (var how in new[] { "add", "update", "transaction" })
                cases.Add(length, how);
        }

        return cases;
    }

    [Fact]
    public async Task ARefusedSaveInATransactionLeavesTheEarlierSavesOfTheTransaction()
    {
        var root = NewDirectory();
        await SeedAsync(root);

        await using (var context = new LongContext(root))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Items.Add(new Item { Id = "kept", Name = "kept" });
            await context.SaveChangesAsync();
            context.Items.Add(new Item { Id = new string('k', 300), Name = "long" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        await AssertReadableAndWritableAsync(root, ["kept", "other"]);
    }

    [Fact]
    public void ABatchRefusesAStepWithANameThatDoesNotFit()
    {
        var batch = new JsonColdStoreJournalBatch();

        Assert.Throws<InvalidOperationException>(
            () => batch.Stage(["entities", "n_a", "records", new string('k', 251) + ".json"], []));
        Assert.Throws<InvalidOperationException>(
            () => batch.Delete(["entities", new string('k', 256), "hashes.json"]));

        Assert.True(batch.IsEmpty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLongestKeyIsSavedEncryptedUpdatedAndDeleted(bool startPlain)
    {
        var root = NewDirectory();
        var key = new string('k', LongestKey);
        await using (var context = new LongContext(root, encrypted: !startPlain))
        {
            context.Items.Add(new Item { Id = key, Name = "first" });
            await context.SaveChangesAsync();
        }

        // For a plain store this save also encrypts what is there.
        await using (var context = new LongContext(root, encrypted: true))
        {
            var item = await context.Items.SingleAsync(value => value.Id == key);
            item.Name = "second";
            await context.SaveChangesAsync();
        }

        await using (var context = new LongContext(root, encrypted: true))
        {
            var item = await context.Items.SingleAsync(value => value.Id == key);
            Assert.Equal("second", item.Name);
            context.Items.Remove(item);
            await context.SaveChangesAsync();
        }

        await using (var context = new LongContext(root, encrypted: true))
            Assert.Empty(await context.Items.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APendingSaveWithANameThatDoesNotFitIsSetAsideWithItsPayload(bool eventLog)
    {
        var root = NewDirectory();
        await SeedAsync(root);
        // What 0.2.0 leaves behind after Update() with a long key: staged files and a manifest without hashes.
        var (id, staged) = await WritePendingAsync(root, ["entities", "n_a", "records", new string('k', 400) + ".json"]);

        // The first opening says once that a save was set aside; then the store works.
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await using var context = new LongContext(root, eventLog: eventLog);
            await context.Database.EnsureCreatedAsync();
        });
        Assert.Contains("name a file the file system can't hold", error.Message, StringComparison.Ordinal);
        await AssertReadableAndWritableAsync(root, ["other"], eventLog);

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id, staged)));
        var events = Directory.GetFiles(Path.Combine(root, "_events"), "*", SearchOption.AllDirectories);
        Assert.Contains("name-too-long", string.Concat(events.Select(File.ReadAllText)));
    }

    [Fact]
    public async Task APendingSaveThatIsPartlyAppliedIsSetAsideAndReportedOnce()
    {
        var root = NewDirectory();
        await SeedAsync(root);
        var id = Guid.NewGuid();
        // The first step's staged file is gone: it was applied before the step that can't be.
        var manifest = new JsonColdStoreJournalManifest(
            id,
            DateTimeOffset.UtcNow,
            [
                new JsonColdStoreJournalOperation("publish", ["entities", "n_a", "records", "a.json"], ["_transactions", "staged", id.ToString("N"), "0.json"]),
                new JsonColdStoreJournalOperation("publish", ["entities", "n_a", "records", new string('k', 400) + ".json"], ["_transactions", "staged", id.ToString("N"), "1.json"]),
            ]);
        await WriteManifestAsync(root, manifest);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, manifest.Operations[1].Staged!, "{}"u8.ToArray(), fsync: false);

        var error = await Record.ExceptionAsync(async () =>
        {
            await using var context = new LongContext(root);
            context.Items.Add(new Item { Id = "after", Name = "after" });
            await context.SaveChangesAsync();
        });

        Assert.Contains("partly in place", Assert.IsAssignableFrom<Exception>(error).Message, StringComparison.Ordinal);
        await AssertReadableAndWritableAsync(root, ["other"]);
    }

    private static async Task<(string Id, string Staged)> WritePendingAsync(string root, string[] target)
    {
        var id = Guid.NewGuid();
        var staged = new[] { "_transactions", "staged", id.ToString("N"), "0.json" };
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, staged, "{}"u8.ToArray(), fsync: false);
        await WriteManifestAsync(root, new JsonColdStoreJournalManifest(
            id,
            DateTimeOffset.UtcNow,
            [new JsonColdStoreJournalOperation("publish", target, staged)]));
        return (id.ToString("N"), "0.json");
    }

    private static Task WriteManifestAsync(string root, JsonColdStoreJournalManifest manifest) =>
        JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreJournal.GetManifestPathSegments(manifest.JournalId),
            JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            fsync: false);

    private static async Task SeedAsync(string root)
    {
        await using var context = new LongContext(root);
        context.Items.Add(new Item { Id = "other", Name = "other" });
        await context.SaveChangesAsync();
    }

    // Reads everything, changes another record by ExecuteUpdate, then adds and removes one.
    private static async Task AssertReadableAndWritableAsync(string root, string[] ids, bool eventLog = true)
    {
        await using (var context = new LongContext(root, eventLog: eventLog))
        {
            await context.Database.EnsureCreatedAsync();
            Assert.Equal(1, await context.Items.Where(item => item.Id == "other")
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Name, "changed")));
        }

        await using (var context = new LongContext(root, eventLog: eventLog))
        {
            var added = new Item { Id = "added", Name = "added" };
            context.Items.Add(added);
            await context.SaveChangesAsync();
            context.Items.Remove(added);
            await context.SaveChangesAsync();
        }

        await using (var context = new LongContext(root, eventLog: eventLog))
        {
            var items = await context.Items.ToListAsync();
            Assert.Equal(ids.Order(StringComparer.Ordinal), items.Select(item => item.Id).Order(StringComparer.Ordinal));
            Assert.Equal("changed", items.Single(item => item.Id == "other").Name);
        }
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class LongContext(string directory, bool encrypted = false, bool eventLog = true) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (!eventLog)
                    builder.UseEventLog(false, TimeSpan.FromDays(1));
                if (encrypted)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().HasIndex(item => item.Name);
    }

    private sealed class Item
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }
}
