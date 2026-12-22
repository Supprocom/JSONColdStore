using System.Text;
using System.Text.Json.Nodes;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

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
        Assert.True(File.Exists(Path.Combine(directory, "_heads.json")));
        await using var context = new BoundContext(directory, keys, minimumFormat: 3);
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
        File.WriteAllText(storeFile, json[..^1].TrimEnd() + ",\"fileFormat\":4}");
        var before = Snapshot(directory);

        var read = await Assert.ThrowsAnyAsync<Exception>(() => ReadIdsAsync(directory, Keys.None));
        var save = await Assert.ThrowsAnyAsync<Exception>(() => AddAsync(directory, Keys.None, "b"));

        Assert.Contains("file format 4", read.ToString(), StringComparison.Ordinal);
        Assert.Contains("file format 4", save.ToString(), StringComparison.Ordinal);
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AWrongIntegrityKeyWritesNoNewStoreFile(int minimumFormat)
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Integrity, "a");
        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        await using var context = new BoundContext(directory, Keys.Integrity, minimumFormat, integrityByte: 2);
        context.Notes.Add(new Note { Id = "b" });
        await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task AFileThatCannotBeDecryptedIsKeptAndTheOthersAreConverted()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Encryption, "a", checksums: false);
        await AddAsync(directory, Keys.Encryption, "b", checksums: false);
        MakeVersion1(directory);
        var records = Records(directory);
        var damaged = File.ReadAllBytes(records[1]);
        damaged[^1] ^= 1;
        File.WriteAllBytes(records[1], damaged);
        var name = Path.GetFileName(records[1]);

        await AddAsync(directory, Keys.Encryption, "c", checksums: false);

        Assert.Equal(damaged, File.ReadAllBytes(records[1]));
        Assert.All(Records(directory).Where(file => file != records[1]), file => Assert.Equal(2, File.ReadAllBytes(file)[4]));
        var read = await Assert.ThrowsAnyAsync<Exception>(() => ReadIdsAsync(directory, Keys.Encryption));
        Assert.Contains("couldn't be decrypted with the store's key and wasn't converted", read.ToString(), StringComparison.Ordinal);
        Assert.Contains(name, read.ToString(), StringComparison.Ordinal);
        Assert.Equal(damaged, File.ReadAllBytes(records[1]));
        var named = Assert.Single(Events(directory), line => line.Contains("store.kept-undecryptable-files", StringComparison.Ordinal));
        Assert.Contains(name, named, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWrongEncryptionKeyWritesNoNewStoreFile()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Encryption, "a");
        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        await using (var context = new BoundContext(directory, Keys.Encryption, encryptionByte: 2))
        {
            context.Notes.Add(new Note { Id = "b" });
            var save = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            Assert.Contains("no _store.json", save.ToString(), StringComparison.Ordinal);
        }

        Assert.False(File.Exists(Path.Combine(directory, "_store.json")));
        Assert.Equal(before, Snapshot(directory));
        // The files are a converted store's: with the right key, only a repair that takes them opens it again.
        await TakeFilesAsync(directory, Keys.Encryption);
        await AddAsync(directory, Keys.Encryption, "b");
        Assert.Equal(["a", "b"], await ReadIdsAsync(directory, Keys.Encryption));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostStoreFileDoesNotGoAroundTheMinimumFileFormat(bool planted)
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Integrity, "a");
        File.Delete(Path.Combine(directory, "_store.json"));
        if (planted)
        {
            var model = Path.Combine(directory, "_model.json");
            var options = Options(directory, Keys.Integrity);
            var place = JsonColdStoreFilePath.Of("_model.json");
            var json = JsonColdStorePayloadCodec.Decode(File.ReadAllBytes(model), options, place);
            File.WriteAllBytes(model, JsonColdStorePayloadCodec.Encode(json, options with
            {
                Integrity = options.Integrity with { Key = null },
                Files = new JsonColdStoreFileBinding { Format = 2, StoreId = Guid.NewGuid() },
            }, place));
        }

        var before = Snapshot(directory);
        await using var context = new BoundContext(directory, Keys.Integrity, minimumFormat: 2);
        context.Notes.Add(new Note { Id = "b" });

        if (!planted)
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            Assert.Contains("takeFilesAsTheyAre", refused.ToString(), StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(directory));
            await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
            await context.SaveChangesAsync();
            Assert.Equal(["a", "b"], await ReadIdsAsync(directory, Keys.Integrity));
            return;
        }

        var save = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        Assert.Contains("takeFilesAsTheyAre", save.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(directory));

        // The repair that takes the files is held to the minimum format too.
        var repair = await Assert.ThrowsAnyAsync<Exception>(
            () => context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true));
        Assert.Contains("minimum file format", repair.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(directory));
    }

    [Theory]
    [InlineData(Keys.Encryption)]
    [InlineData(Keys.Integrity)]
    public async Task AReaderWithoutAStoreFileRefusesAnOldRecordUnderTheMinimumFormat(Keys keys)
    {
        var directory = NewDirectory();
        await AddAsync(directory, keys, "a");
        await AddAsync(directory, keys, "b");
        var options = Options(directory, keys);
        var record = Records(directory)[1];
        var plain = JsonColdStorePayloadCodec.Decode(
            File.ReadAllBytes(record), options, JsonColdStoreFilePath.In(directory, record));
        File.WriteAllBytes(record, JsonColdStorePayloadCodec.Encode(plain, options));
        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        await using var context = new BoundContext(directory, keys, minimumFormat: 2);
        await Assert.ThrowsAnyAsync<Exception>(() => context.Notes.AsNoTracking().ToListAsync());

        Assert.False(File.Exists(Path.Combine(directory, "_store.json")));
        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task AStoreInTheFirstFormatIsNotConvertedUnderAnotherKeyId()
    {
        var directory = NewDirectory();
        await AddAsync(directory, Keys.Encryption, "a");
        MakeVersion1(directory);
        var options = Options(directory, Keys.Encryption);
        var first = options with { Encryption = options.Encryption! with { KeyId = "first" } };
        foreach (var file in Records(directory).Append(Path.Combine(directory, "_model.json")))
        {
            var json = JsonColdStorePayloadCodec.Decode(
                await File.ReadAllBytesAsync(file),
                options with { Integrity = options.Integrity with { VerifyOnRead = false } });
            await File.WriteAllBytesAsync(file, JsonColdStorePayloadCodec.Encode(json, first));
        }

        var before = Snapshot(directory);

        await using (var context = new BoundContext(directory, Keys.Encryption, keyId: "second"))
        {
            context.Notes.Add(new Note { Id = "b" });
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            Assert.Contains("another key id", exception.ToString());
        }

        Assert.Equal(before, Snapshot(directory));

        await using (var context = new BoundContext(directory, Keys.Encryption, keyId: "first"))
        {
            context.Notes.Add(new Note { Id = "b" });
            await context.SaveChangesAsync();
        }

        Assert.Equal(["a", "b"], await ReadIdsAsync(directory, Keys.Encryption));
    }

    // ----- helpers ------------------------------------------------------------------------------

    private static async Task TakeFilesAsync(string directory, Keys keys)
    {
        await using var context = new BoundContext(directory, keys);
        await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
    }

    private static JsonColdStoreOptions Options(string directory, Keys keys, bool checksums = true)
    {
        using var context = new BoundContext(directory, keys, checksums: checksums);
        return context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;
    }

    // The store as a version before file format 2 wrote it: envelopes of version 1 and no format in _store.json.
    private static void MakeVersion1(string directory)
    {
        var options = Options(directory, Keys.Encryption, checksums: false);
        var storeFile = Path.Combine(directory, "_store.json");
        File.Delete(Path.Combine(directory, "_heads.json"));
        foreach (var file in Directory.GetFiles(directory, "hashes.json", SearchOption.AllDirectories))
            File.Delete(file);
        foreach (var file in Records(directory).Append(Path.Combine(directory, "_model.json")).Append(storeFile))
        {
            var place = JsonColdStoreFilePath.In(directory, file);
            var plain = JsonColdStorePayloadCodec.Decode(File.ReadAllBytes(file), options, place);
            if (file == storeFile)
            {
                var metadata = JsonNode.Parse(plain)!.AsObject();
                metadata.Remove("fileFormat");
                metadata.Remove("keyedChecksums");
                plain = Encoding.UTF8.GetBytes(metadata.ToJsonString());
            }

            File.WriteAllBytes(file, JsonColdStorePayloadCodec.Encode(plain, options));
            // A store of format 1 names its record files by the key.
            if (Path.GetFileName(Path.GetDirectoryName(file)) == "records")
            {
                var id = (string)JsonNode.Parse(plain)!["Id"]!;
                File.Move(file, Path.Combine(
                    Path.GetDirectoryName(file)!,
                    JsonColdStoreNameEncoder.EncodeRecordName(id) + ".jcs"));
            }
        }
    }

    // The event log's lines, decoded.
    private static List<string> Events(string directory)
    {
        var options = Options(directory, Keys.Encryption, checksums: false);
        var events = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(directory, "_events"), "*.jsonl"))
        {
            var place = JsonColdStoreFilePath.Of("_events", Path.GetFileName(file));
            foreach (var line in File.ReadAllLines(file))
            {
                var payload = (string?)JsonNode.Parse(line.TrimStart('\uFEFF'))!["payload"];
                events.Add(payload is null
                    ? line
                    : Encoding.UTF8.GetString(
                        JsonColdStorePayloadCodec.Decode(Convert.FromBase64String(payload), options, place)));
            }
        }

        return events;
    }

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

    private static async Task AddAsync(string directory, Keys keys, string id, bool checksums = true)
    {
        await using var context = new BoundContext(directory, keys, checksums: checksums);
        context.Notes.Add(new Note { Id = id });
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadIdsAsync(string directory, Keys keys)
    {
        await using var context = new BoundContext(directory, keys);
        return (await context.Notes.AsNoTracking().ToListAsync()).Select(note => note.Id).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class BoundContext(
        string directory,
        Keys keys,
        int minimumFormat = 1,
        byte integrityByte = 1,
        byte encryptionByte = 0,
        bool checksums = true,
        string? keyId = null)
        : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                builder.UseMinimumFileFormat(minimumFormat);
                if (!checksums)
                    builder.DisableChecksums();
                if (keys is Keys.Encryption or Keys.Both)
                {
                    var key = new byte[32];
                    key[0] = encryptionByte;
                    builder.UseEncryption(new JsonColdStoreEncryptionOptions
                    {
                        Key = JsonColdStoreEncryptionKey.FromBytes(key),
                        KeyId = keyId,
                    });
                }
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
