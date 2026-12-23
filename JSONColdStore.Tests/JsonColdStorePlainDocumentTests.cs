using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Tests;

/// <summary>
/// A plain file in the place of the model catalog or a hash file of an encrypted store is not used: it is not what
/// was saved. With RequireEncryptedStore the refusal says that it is not encrypted.
/// </summary>
public sealed class JsonColdStorePlainDocumentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainModelFileIsNotUsedWhenEncryptionIsRequired(bool required)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var directory = NewDirectory();
        await AddAsync(directory, key, required: false, "a");
        var model = Path.Combine(directory, "_model.json");
        ReplaceWithPlainForm(model, Options(directory, key));
        var before = Snapshot(directory);

        if (!required)
        {
            var refusedRead = await Assert.ThrowsAsync<InvalidDataException>(() => ReadIdsAsync(directory, key, required));
            Assert.Contains(model, refusedRead.Message, StringComparison.Ordinal);
            var refusedSave = await Assert.ThrowsAsync<InvalidDataException>(() => AddAsync(directory, key, required, "b"));
            Assert.Contains(model, refusedSave.Message, StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(directory));
            return;
        }

        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadIdsAsync(directory, key, required));
        AssertRefusal(read, model);
        var save = await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(directory, key, required, "b"));
        AssertRefusal(save, model);
        Assert.Equal(before, Snapshot(directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainHashFileIsNotUsedWhenEncryptionIsRequired(bool required)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var directory = NewDirectory();
        await AddAsync(directory, key, required: false, "a");
        var hashes = Directory.GetFiles(directory, "hashes.json", SearchOption.AllDirectories).Single();
        ReplaceWithPlainForm(hashes, Options(directory, key));
        var before = Snapshot(directory);

        if (!required)
        {
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() => AddAsync(directory, key, required, "b"));
            Assert.Contains(hashes, refused.Message, StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(directory));
            return;
        }

        var save = await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(directory, key, required, "b"));
        AssertRefusal(save, hashes);
        Assert.Equal(before, Snapshot(directory));
    }

    // Recovery reads a hash file too: to check the records of the steps a stopped save had already applied. It does so
    // for a manifest of 0.2.0, which has no sha256; one with sha256 is checked against that, not against the hash file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainHashFileIsNotUsedByRecoveryWhenEncryptionIsRequired(bool required)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var directory = NewDirectory();
        await AddAsync(directory, key, required: false, "a");
        var options = Options(directory, key);
        JsonColdStoreJournalEntry entry;
        {
            await using var context = new DocumentContext(directory, key, required: false);
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
            var batch = new JsonColdStoreJournalBatch();
            var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context), batch);
            await store.WriteEntityAsync(new Note { Id = "b" }, typeof(Note));
            entry = await session.Records.Journal.StageAsync(batch);
        }

        // The manifest as 0.2.0 wrote it.
        await JsonColdStoreManifestTestHelper.StripSha256Async(directory, entry, options, encrypted: true);

        // Every step is applied, the manifest is still pending, and then hashes.json is replaced by its plain form.
        foreach (var step in entry.Manifest.Operations.Where(o => o.Action == JsonColdStoreJournal.PublishAction))
            File.Move(Path.Combine([directory, .. step.Staged!]), Path.Combine([directory, .. step.Target]), overwrite: true);
        var hashes = Directory.GetFiles(directory, "hashes.json", SearchOption.AllDirectories).Single();
        ReplaceWithPlainForm(hashes, options);
        var before = Snapshot(directory);

        if (!required)
        {
            // The records are compared by content where that can be read, so the save is finished; the next read
            // then refuses the file.
            await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
                Assert.Equal(1, session.RecoveryResult.CompletedManifests);

            var plain = await File.ReadAllBytesAsync(hashes);
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() => ReadIdsAsync(directory, key, required));
            Assert.Contains(hashes, refused.Message, StringComparison.Ordinal);
            Assert.Equal(plain, await File.ReadAllBytesAsync(hashes));
            return;
        }

        var requiring = options with { Encryption = options.Encryption! with { RequireEncryptedStore = true } };
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(requiring);
        });
        AssertRefusal(exception, hashes);
        Assert.Equal(before, Snapshot(directory));
    }

    // ----- helpers ------------------------------------------------------------------------------

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static JsonColdStoreOptions Options(string directory, JsonColdStoreEncryptionKey key)
    {
        using var context = new DocumentContext(directory, key, required: false);
        return context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;
    }

    private static void ReplaceWithPlainForm(string path, JsonColdStoreOptions options)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes));
        File.WriteAllBytes(path, JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.In(options.DatabaseDirectory, path)));
    }

    private static void AssertRefusal(InvalidOperationException exception, string path)
    {
        Assert.Contains(path, exception.Message, StringComparison.Ordinal);
        Assert.Contains("is not encrypted", exception.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", exception.Message, StringComparison.Ordinal);
    }

    // Every file of the store but the lock files and the event log, with its bytes.
    private static string[] Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains("lock", StringComparison.OrdinalIgnoreCase)
                && !path.Contains("_events", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + " " + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private static async Task AddAsync(string directory, JsonColdStoreEncryptionKey key, bool required, string id)
    {
        await using var context = new DocumentContext(directory, key, required);
        context.Notes.Add(new Note { Id = id });
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadIdsAsync(string directory, JsonColdStoreEncryptionKey key, bool required)
    {
        await using var context = new DocumentContext(directory, key, required);
        return (await context.Notes.AsNoTracking().ToListAsync()).Select(note => note.Id).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class DocumentContext(string directory, JsonColdStoreEncryptionKey key, bool required) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                builder.UseEncryption(new JsonColdStoreEncryptionOptions
                {
                    Key = key,
                    RequireEncryptedStore = required,
                });
            });
    }

    private sealed class Note
    {
        public string Id { get; set; } = "";
    }
}
