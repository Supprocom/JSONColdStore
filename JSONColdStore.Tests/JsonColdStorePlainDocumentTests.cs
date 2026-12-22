using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Tests;

/// <summary>With RequireEncryptedStore, a model catalog file that is not encrypted is not used.</summary>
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
            // It isn't the file that was last saved either, so it is not used without the requirement.
            var changed = await Assert.ThrowsAnyAsync<Exception>(() => AddAsync(directory, key, required, "b"));
            Assert.Contains("is not what was last saved", changed.ToString(), StringComparison.Ordinal);
            await Assert.ThrowsAnyAsync<Exception>(() => ReadIdsAsync(directory, key, required));
            Assert.Equal(before, Snapshot(directory));
            return;
        }

        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadIdsAsync(directory, key, required));
        AssertRefusal(read, model);
        var save = await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(directory, key, required, "b"));
        AssertRefusal(save, model);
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
        File.WriteAllBytes(path, JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.Of("_model.json")));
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
