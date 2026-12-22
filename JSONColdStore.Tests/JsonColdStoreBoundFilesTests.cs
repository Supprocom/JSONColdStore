using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A store with a key, for encryption or integrity, binds each file to the store and its place.</summary>
public sealed class JsonColdStoreBoundFilesTests
{
    public enum Keys
    {
        None,
        Encryption,
        Integrity,
        Both,
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    [InlineData(Keys.Both)]
    public async Task AStoreWithAKeyWritesBoundFiles(Keys keys)
    {
        var directory = NewDirectory();
        await AddAsync(directory, keys, "a");

        Assert.Equal(["a"], await ReadIdsAsync(directory, keys));
        AssertBound(directory);
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    [InlineData(Keys.Both)]
    public async Task APlainStoreIsConvertedByTheNextSave(Keys keys)
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.None, "a");

        await AddAsync(directory, keys, "b");

        Assert.Equal(["a", "b"], await ReadIdsAsync(directory, keys));
        AssertBound(directory);
        await using var context = new BoundContext(directory, keys, minimumFormat: 2);
        Assert.Equal(2, await context.Notes.CountAsync());
    }

    [Fact]
    public async Task AnIntegrityKeyIsAddedToAnEncryptedStore()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Encryption, "a");

        await AddAsync(directory, Keys.Both, "b");

        Assert.Equal(["a", "b"], await ReadIdsAsync(directory, Keys.Both));
        AssertBound(directory);
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task AFileUnderAnotherNameIsNotRead(Keys keys)
    {
        var directory = NewDirectory();
        await AddAsync(directory, keys, "a");
        await AddAsync(directory, keys, "b");
        var records = Records(directory);
        File.Copy(records[0], records[1], overwrite: true);

        await Assert.ThrowsAnyAsync<Exception>(() => ReadIdsAsync(directory, keys));
    }

    [Fact]
    public async Task ALaterFileFormatIsRefusedAndNothingIsChanged()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.None, "a");
        var storeFile = Path.Combine(directory, "_store.json");
        var json = File.ReadAllText(storeFile).TrimEnd();
        File.WriteAllText(storeFile, json[..^1].TrimEnd() + ",\"fileFormat\":3}");
        var before = Snapshot(directory);

        var read = await Assert.ThrowsAnyAsync<Exception>(() => ReadIdsAsync(directory, Keys.None));
        var save = await Assert.ThrowsAnyAsync<Exception>(() => AddAsync(directory, Keys.None, "b"));

        Assert.Contains("0.2.2", read.ToString(), StringComparison.Ordinal);
        Assert.Contains("0.2.2", save.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task TheMinimumFileFormatRefusesAStoreBelowIt()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.None, "a");
        var before = Snapshot(directory);

        await using var context = new BoundContext(directory, Keys.Encryption, minimumFormat: 2);
        context.Notes.Add(new Note { Id = "b" });
        await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task AWrongIntegrityKeyWritesNoNewStoreFile()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Integrity, "a");
        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        await using var context = new BoundContext(directory, Keys.Integrity, integrityByte: 2);
        context.Notes.Add(new Note { Id = "b" });
        await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Equal(before, Snapshot(directory));
    }

    // ----- helpers ------------------------------------------------------------------------------

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string[] Records(string directory) =>
        Directory.GetFiles(Path.Combine(directory, "entities"), "*.jcs", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

    // Byte 4 of an envelope is its version.
    private static void AssertBound(string directory)
    {
        foreach (var file in Records(directory)
            .Append(Path.Combine(directory, "_store.json"))
            .Append(Path.Combine(directory, "_model.json")))
        {
            var bytes = File.ReadAllBytes(file);
            Assert.Equal("JCS1"u8.ToArray(), bytes[..4]);
            Assert.Equal(2, bytes[4]);
        }
    }

    // Every file of the store but the lock files and the event log, with its bytes.
    private static string[] Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains("_locks", StringComparison.Ordinal)
                && !path.Contains("_events", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + " " + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private static async Task AddAsync(string directory, Keys keys, string id)
    {
        await using var context = new BoundContext(directory, keys);
        context.Notes.Add(new Note { Id = id });
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadIdsAsync(string directory, Keys keys)
    {
        await using var context = new BoundContext(directory, keys);
        return (await context.Notes.AsNoTracking().ToListAsync()).Select(note => note.Id).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class BoundContext(string directory, Keys keys, int minimumFormat = 1, byte integrityByte = 1)
        : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseMinimumFileFormat(minimumFormat);
                if (keys is Keys.Encryption or Keys.Both)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32]));
                if (keys is Keys.Integrity or Keys.Both)
                {
                    var key = new byte[32];
                    key[0] = integrityByte;
                    builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(key));
                }
            });
    }

    private sealed class Note
    {
        public string Id { get; set; } = "";
    }
}
