using System.Security.Cryptography;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// Undamaged records are never moved or deleted because of a setting, reading never moves a file,
/// and a repair that somebody asked for moves only what is damaged, into <c>_quarantine/kept</c>.
/// </summary>
public sealed class JsonColdStoreKeepDataTests
{
    public sealed class Item
    {
        public string Id { get; set; } = "";

        public string Tag { get; set; } = "";

        public string Text { get; set; } = "";
    }

    private sealed class Db(string path, string cfg) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(i => i.Id);
            modelBuilder.Entity<Item>().HasIndex(i => i.Tag);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder =>
            {
                builder.UseFsyncOnWrite(false);
                foreach (var part in cfg.Split('+', StringSplitOptions.RemoveEmptyEntries))
                {
                    switch (part)
                    {
                        case "plain": break;
                        case "ck": builder.UseChecksums(verifyOnStartup: true, verifyOnRead: true); break;
                        case "key1": builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(Key(1))); break;
                        case "key2": builder.UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(Key(2))); break;
                        case "brotli": builder.UseCompression(JsonColdStoreCompression.Brotli); break;
                        case "enc": builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Key(7))); break;
                        case "ret30": builder.UseQuarantine(TimeSpan.FromDays(30)); break;
                        case "ret1": builder.UseQuarantine(TimeSpan.FromDays(1)); break;
                        default: throw new ArgumentException(part);
                    }
                }

                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
            });
    }

    private static byte[] Key(byte b) => Enumerable.Repeat(b, 32).ToArray();

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "keep-" + Guid.NewGuid().ToString("N"));

    private static async Task<string> SeedAsync(string cfg, int count = 12)
    {
        var directory = NewDirectory();
        await using var db = new Db(directory, cfg);
        await db.Database.EnsureCreatedAsync();
        for (var i = 0; i < count; i++)
            db.Items.Add(new Item { Id = "i" + i, Tag = "t" + (i % 3), Text = "x" + i });
        await db.SaveChangesAsync();
        return directory;
    }

    private static string RecordsDirectory(string directory) =>
        Directory.GetDirectories(Path.Combine(directory, "entities"))
            .Select(entity => Path.Combine(entity, "records"))
            .Single(Directory.Exists);

    private static Dictionary<string, string> HashRecords(string directory) =>
        Directory.GetFiles(RecordsDirectory(directory))
            .ToDictionary(file => Path.GetFileName(file)!, file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    private static void FlipLastByte(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0x7F;
        File.WriteAllBytes(path, bytes);
    }

    private static string RecordFile(string directory, string id) =>
        Directory.GetFiles(RecordsDirectory(directory)).Single(f => Path.GetFileNameWithoutExtension(f) == id);

    private static async Task<string> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "ok";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }

    private static string[] Kept(string directory) =>
        Directory.Exists(Path.Combine(directory, "_quarantine", "kept"))
            ? Directory.GetFiles(Path.Combine(directory, "_quarantine", "kept"), "*", SearchOption.AllDirectories)
            : [];

    private static string[] InRecords(string directory) =>
        Directory.Exists(Path.Combine(directory, "_quarantine", "records"))
            ? Directory.GetFiles(Path.Combine(directory, "_quarantine", "records"), "*", SearchOption.AllDirectories)
            : [];

    private static string[] Quarantined(string directory) =>
        Directory.Exists(Path.Combine(directory, "_quarantine"))
            ? Directory.GetFiles(Path.Combine(directory, "_quarantine"), "*", SearchOption.AllDirectories)
            : [];

    // ------------------------------------------------------------------ G19

    [Theory]
    [InlineData("ck+key1", "ck+key2")]
    [InlineData("ck+key1", "ck")]
    [InlineData("brotli", "ck")]
    [InlineData("enc", "ck")]
    public async Task TwelveUndamagedRecordsUnderAWrongSettingStayByteForByteWhereTheyAreThroughEveryOperation(
        string written,
        string opened)
    {
        var directory = await SeedAsync(written);
        var before = HashRecords(directory);

        var outcomes = new List<string>();
        async Task Step(string name, Func<Task> action)
        {
            outcomes.Add(name + ": " + (await TryAsync(action)));
            var now = HashRecords(directory);
            foreach (var (file, hash) in before)
            {
                Assert.True(now.TryGetValue(file, out var current), $"{file} is gone after {name}. {string.Join(" | ", outcomes)}");
                Assert.True(hash == current, $"{file} changed after {name}. {string.Join(" | ", outcomes)}");
            }
        }

        await using (var db = new Db(directory, opened))
        {
            await Step("EnsureCreated", async () => await db.Database.EnsureCreatedAsync());
            await Step("Scan", async () => await db.Database.ScanJsonColdStoreAsync<Item>());
            await Step("Verify", async () => await db.Database.VerifyJsonColdStoreAsync());
            await Step("Save", async () =>
            {
                db.Items.Add(new Item { Id = "new1", Tag = "n", Text = "n" });
                await db.SaveChangesAsync();
            });
            await Step("ExecuteUpdate", async () => await db.Items.Where(x => x.Tag == "t0")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Text, "upd")));
            await Step("Repair", async () => await db.Database.RepairJsonColdStoreAsync());
        }

        Assert.Empty(Quarantined(directory));

        // and they open with the settings they were written with
        await using var right = new Db(directory, written);
        for (var i = 0; i < 12; i++)
            Assert.Equal("x" + i, (await right.Database.ReadJsonColdStoreAsync<Item>("i" + i))!.Text);
    }

    [Fact]
    public async Task ReadingADamagedRecordThrowsWithThePathAndMovesNothing()
    {
        var directory = await SeedAsync("ck+key1");
        var path = RecordFile(directory, "i3");
        FlipLastByte(path);
        var before = HashRecords(directory);

        await using var db = new Db(directory, "ck+key1");
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => db.Database.ScanJsonColdStoreAsync<Item>());

        Assert.Contains(path, exception.Message);
        Assert.Contains("payload checksum is invalid", exception.Message);
        Assert.Contains("another integrity key", exception.Message);
        Assert.Contains("Nothing was changed", exception.Message);
        Assert.Equal(before, HashRecords(directory));
        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public void QuarantineIsKeptForeverUnlessAnAppAsksForADeletionTime()
    {
        var defaults = new JsonColdStoreOptionsBuilder(NewDirectory()).Build();
        var set = new JsonColdStoreOptionsBuilder(NewDirectory()).UseQuarantine(TimeSpan.FromDays(30)).Build();

        Assert.Equal(Timeout.InfiniteTimeSpan, defaults.Quarantine.Retention);
        Assert.Equal(TimeSpan.FromDays(30), set.Quarantine.Retention);
    }

    [Fact]
    public async Task RepairMovesOnlyTheDamagedRecordToKeptAndListsIt()
    {
        var directory = await SeedAsync("ck+key1");
        var damaged = RecordFile(directory, "i5");
        FlipLastByte(damaged);

        await using var db = new Db(directory, "ck+key1");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(11, result.VerifiedRecords);
        Assert.Equal(1, result.QuarantinedRecords);
        var kept = Assert.Single(Kept(directory));
        var moved = Assert.Single(result.QuarantinedFiles);
        Assert.Equal(kept, moved.QuarantinePath);
        Assert.Equal(damaged, moved.OriginalPath);
        Assert.Equal("n_" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(typeof(Item).FullName!)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            Path.GetFileName(Path.GetDirectoryName(kept)));
        Assert.False(File.Exists(damaged));
        Assert.Empty(result.RecordsWithoutChecksum);
        await db.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task ARepairNeverDeletesWhatItMovedWhateverTheAge()
    {
        var directory = await SeedAsync("ck+key1");
        FlipLastByte(RecordFile(directory, "i5"));
        await using var db = new Db(directory, "ck+key1");
        await db.Database.RepairJsonColdStoreAsync();
        var kept = Assert.Single(Kept(directory));
        File.SetLastWriteTimeUtc(kept, DateTime.UtcNow.AddDays(-400));
        FlipLastByte(RecordFile(directory, "i6"));

        await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(2, Kept(directory).Length);
    }

    [Fact]
    public async Task RecordsWithoutAChecksumWhileChecksumsAreOnStayAndAreListed()
    {
        var directory = await SeedAsync("brotli");
        var before = HashRecords(directory);

        await using var db = new Db(directory, "ck");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(0, result.QuarantinedRecords);
        Assert.Empty(result.QuarantinedFiles);
        Assert.Equal(12, result.RecordsWithoutChecksum.Count);
        Assert.Equal(before, HashRecords(directory));
        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public async Task WhenNoRecordMatchesTheIntegrityKeyRepairMovesNothingAndSaysSo()
    {
        var directory = await SeedAsync("ck+key1");
        var before = HashRecords(directory);

        await using var db = new Db(directory, "ck+key2");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Database.RepairJsonColdStoreAsync());

        Assert.Contains("12 of 12 records don't match the integrity key", exception.Message);
        Assert.Contains("restore them from a backup", exception.Message);
        Assert.Contains(RecordsDirectory(directory), exception.Message);
        Assert.Contains("Nothing was changed", exception.Message);
        Assert.Equal(before, HashRecords(directory));
        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public async Task OneRecordWithTheWrongIntegrityKeyIsRefusedNotMoved()
    {
        var directory = await SeedAsync("ck+key1", count: 1);
        var before = HashRecords(directory);

        await using var db = new Db(directory, "ck+key2");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.RepairJsonColdStoreAsync());

        Assert.Contains("1 of 1 records don't match the integrity key", exception.Message);
        Assert.Equal(before, HashRecords(directory));
        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public async Task OneDamagedRecordIsMovedWhenAKeyedStoreFileProvesTheKey()
    {
        var directory = await SeedAsync("ck+key1+enc", count: 1);
        FlipLastByte(RecordFile(directory, "i0"));

        await using var db = new Db(directory, "ck+key1+enc");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(1, result.QuarantinedRecords);
        Assert.Single(Kept(directory));
    }

    [Fact]
    public async Task OneDamagedRecordWithoutAKeyedStoreFileIsRefusedWithTheWayOut()
    {
        var directory = await SeedAsync("ck+key1", count: 1);
        FlipLastByte(RecordFile(directory, "i0"));

        await using var db = new Db(directory, "ck+key1");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.RepairJsonColdStoreAsync());

        Assert.Contains("restore them from a backup, or delete their files", exception.Message);
        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public async Task ThreeRecordsWithTheWrongIntegrityKeyAreRefused()
    {
        var directory = await SeedAsync("ck+key1", count: 3);
        var before = HashRecords(directory);

        await using var db = new Db(directory, "ck+key2");
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.RepairJsonColdStoreAsync());

        Assert.Equal(before, HashRecords(directory));
    }

    [Fact]
    public async Task OneRecordThatFailsAmongOthersThatPassIsDamageWhateverTheKey()
    {
        var directory = await SeedAsync("ck+key1");
        FlipLastByte(RecordFile(directory, "i1"));
        FlipLastByte(RecordFile(directory, "i2"));

        await using var db = new Db(directory, "ck+key1");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(2, result.QuarantinedRecords);
    }

    [Fact]
    public async Task AWrongUnkeyedChecksumIsDamageEvenWhenNoRecordPassesAndAKeyIsSet()
    {
        var directory = await SeedAsync("ck", count: 4);
        foreach (var id in new[] { "i0", "i1", "i2", "i3" })
            FlipLastByte(RecordFile(directory, id));

        await using var db = new Db(directory, "ck+key2");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(4, result.QuarantinedRecords);
        Assert.Equal(4, InRecords(directory).Length);
        Assert.Empty(Kept(directory));
    }

    // ------------------------------------------------------------------ G4

    [Fact]
    public async Task RepairMovesBrokenPlainJsonAnInvalidNameAndAReadableEntityFolderToKept()
    {
        var directory = await SeedAsync("plain", count: 4);
        var records = RecordsDirectory(directory);
        var broken = RecordFile(directory, "i2");
        File.WriteAllText(broken, "{ \"Id\": \"i2\", this is somebody's unfinished edit");
        var badName = Path.Combine(records, "not a valid name!.json");
        File.WriteAllText(badName, "{}");
        var readable = Path.Combine(directory, "entities", "Item", "records");
        Directory.CreateDirectory(readable);
        var underReadable = Path.Combine(readable, "x.json");
        File.WriteAllText(underReadable, "{}");

        await using var db = new Db(directory, "plain");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(3, result.QuarantinedRecords);
        Assert.Equal(3, result.QuarantinedFiles.Count);
        Assert.False(File.Exists(broken));
        Assert.False(File.Exists(badName));
        Assert.False(File.Exists(underReadable));
        Assert.Equal(3, Kept(directory).Length);
        Assert.Contains(Kept(directory),
            f => File.ReadAllText(f).Contains("unfinished edit"));
        await db.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AnEncryptedRecordWithAWrongTagIsMovedToKeptBecauseTheStoreFileProvesTheKey()
    {
        var directory = await SeedAsync("enc");
        FlipLastByte(RecordFile(directory, "i4"));

        await using var db = new Db(directory, "enc");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(11, result.VerifiedRecords);
        Assert.Equal(1, result.QuarantinedRecords);
        Assert.Single(InRecords(directory));
        await db.Database.VerifyJsonColdStoreAsync();
    }

    // ------------------------------------------------------------------ G5

    [Fact]
    public async Task RepairRebuildsTheIndexesEvenWhenItMovedNothing()
    {
        var directory = await SeedAsync("plain");
        var index = Directory.GetFiles(Path.Combine(Directory.GetDirectories(Path.Combine(directory, "entities")).Single(), "indexes")).Single();
        File.WriteAllText(index, File.ReadAllText(index).Replace("\"i1\"", "\"gone\""));

        await using var db = new Db(directory, "plain");
        await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.VerifyJsonColdStoreAsync());
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(0, result.QuarantinedRecords);
        Assert.Equal(12, result.RebuiltIndexRecordCount);
        await db.Database.VerifyJsonColdStoreAsync();
    }

    // ------------------------------------------------------------------ places

    public sealed class Note
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }

    private sealed class TwoDb(string path) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(i => i.Id);
            modelBuilder.Entity<Note>().HasKey(n => n.Id);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder => builder.UseFsyncOnWrite(false).UseChecksums());
    }

    [Fact]
    public async Task QuarantinedFilesKeepTheirEntityAndPuttingThemBackByTheFolderGivesTheOriginalStore()
    {
        var directory = NewDirectory();
        await using (var db = new TwoDb(directory))
        {
            await db.Database.EnsureCreatedAsync();
            for (var i = 0; i < 4; i++)
            {
                db.Items.Add(new Item { Id = "same" + i, Text = "item" + i });
                db.Notes.Add(new Note { Id = "same" + i, Text = "note" + i });
            }

            await db.SaveChangesAsync();
        }

        var originals = Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "records")
            .ToDictionary(f => f, f => File.ReadAllBytes(f));
        Assert.Equal(8, originals.Count);
        foreach (var file in originals.Keys)
            FlipLastByte(file);

        await using (var db = new TwoDb(directory))
        {
            var result = await db.Database.RepairJsonColdStoreAsync();
            Assert.Equal(8, result.QuarantinedFiles.Count);
            Assert.Equal(originals.Keys.Order(), result.QuarantinedFiles.Select(f => f.OriginalPath).Order());
            foreach (var moved in result.QuarantinedFiles)
            {
                Assert.True(File.Exists(moved.QuarantinePath));
                Assert.Equal(
                    Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(moved.OriginalPath))),
                    Path.GetFileName(Path.GetDirectoryName(moved.QuarantinePath)));
            }

            // put back by the folder: entities/<folder>/records/<name after time and guid>
            foreach (var moved in result.QuarantinedFiles)
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(moved.QuarantinePath))!;
                var name = string.Join('-', Path.GetFileName(moved.QuarantinePath).Split('-').Skip(2));
                File.Move(moved.QuarantinePath, Path.Combine(directory, "entities", folder, "records", name));
            }
        }

        foreach (var (file, bytes) in originals)
        {
            var expected = (byte[])bytes.Clone();
            expected[^1] ^= 0x7F;
            Assert.Equal(expected, File.ReadAllBytes(file));
        }

        Assert.Empty(Quarantined(directory));
    }

    [Fact]
    public async Task ARetentionTimeDeletesOldFilesInTheEntityFoldersAndTheFlatOnesOf020ButNeverKept()
    {
        var directory = await SeedAsync("ck", count: 2);
        var records = Path.Combine(directory, "_quarantine", "records");
        var kept = Path.Combine(directory, "_quarantine", "kept", "n_SXRlbQ");
        Directory.CreateDirectory(Path.Combine(records, "n_SXRlbQ"));
        Directory.CreateDirectory(kept);
        var files = new[]
        {
            Path.Combine(records, "flat.jcs"),
            Path.Combine(records, "n_SXRlbQ", "nested.jcs"),
            Path.Combine(kept, "kept.jcs"),
        };
        foreach (var file in files)
        {
            File.WriteAllBytes(file, new byte[5]);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
        }

        await using var db = new Db(directory, "ck+ret1");
        await db.Database.RepairJsonColdStoreAsync();

        Assert.False(File.Exists(files[0]));
        Assert.False(File.Exists(files[1]));
        Assert.True(File.Exists(files[2]));
    }

    [Fact]
    public async Task RebuildingTheIndexesOverADamagedRecordThrowsWithThePathAndChangesNothing()
    {
        var directory = await SeedAsync("ck", count: 4);
        var damaged = RecordFile(directory, "i1");
        FlipLastByte(damaged);
        var before = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("_locks") && !f.Contains("_events"))
            .ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

        await using var db = new Db(directory, "ck");
        await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t1"));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.RebuildJsonColdStoreIndexesAsync());
        Assert.Contains(damaged, exception.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t1"));

        var after = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("_locks") && !f.Contains("_events"))
            .ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        Assert.Equal(before, after);

        var repaired = await db.Database.RepairJsonColdStoreAsync();
        Assert.Equal(damaged, Assert.Single(repaired.QuarantinedFiles).OriginalPath);
        Assert.Equal(3, (await db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t0")).Count
            + (await db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t1")).Count
            + (await db.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t2")).Count);
    }

    [Fact]
    public async Task DamagedEnvelopesFollowTheRetentionTimeAndWhatMayBeSomebodysWorkNeverDoes()
    {
        var directory = await SeedAsync("ck+key1");
        FlipLastByte(RecordFile(directory, "i1"));                                  // keyed checksum: kept
        File.WriteAllText(Path.Combine(RecordsDirectory(directory), "i99.json"), "{ not json");  // plain JSON: kept
        File.WriteAllText(Path.Combine(RecordsDirectory(directory), "i98.jcs"), "garbage");      // broken envelope: records
        var flat = Path.Combine(directory, "_quarantine", "records", "from-0-2-0.jcs");
        Directory.CreateDirectory(Path.GetDirectoryName(flat)!);
        File.WriteAllBytes(flat, new byte[3]);

        await using var db = new Db(directory, "ck+key1+ret1");
        var first = await db.Database.RepairJsonColdStoreAsync();
        Assert.Equal(3, first.QuarantinedFiles.Count);
        Assert.Equal(2, Kept(directory).Length);
        Assert.Contains(first.QuarantinedFiles, f => f.OriginalPath.EndsWith("i98.jcs") && f.QuarantinePath.Replace('\\', '/').Contains("_quarantine/records/"));

        foreach (var file in Directory.GetFiles(Path.Combine(directory, "_quarantine"), "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
        await db.Database.RepairJsonColdStoreAsync();

        Assert.Empty(InRecords(directory));
        Assert.Equal(2, Kept(directory).Length);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("ck")]
    public async Task ARepairDuringAHalfFinishedEncryptionOfAPlainStoreLosesNoRecordAndTheConversionFinishes(string seedConfig)
    {
        var directory = await SeedAsync(seedConfig);
        var records = RecordsDirectory(directory);
        var keyOptions = new JsonColdStoreOptionsBuilder(directory)
            .UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Key(7)))
            .UseFsyncOnWrite(false);
        var encode = (seedConfig == "ck" ? keyOptions.UseChecksums() : keyOptions).Build();
        var plainOptions = new JsonColdStoreOptionsBuilder(directory).Build();
        foreach (var file in Directory.GetFiles(records).Order(StringComparer.Ordinal).Take(6))
        {
            var bytes = File.ReadAllBytes(file);
            var payload = JsonColdStorePayloadCodec.IsEnvelope(bytes) ? JsonColdStorePayloadCodec.Decode(bytes, plainOptions, default) : bytes;
            File.WriteAllBytes(Path.ChangeExtension(file, ".jcs"), JsonColdStorePayloadCodec.Encode(payload, encode, default));
            if (!file.EndsWith(".jcs"))
                File.Delete(file);
        }

        var storeFile = Path.Combine(directory, "_store.json");
        var json = File.ReadAllText(storeFile)
            .Replace("\"encryptionEnabled\": false", "\"encryptionEnabled\": true")
            .Replace("\"policy\"", "\"encryptionPending\": true,\n  \"policy\"");
        var metadataOptions = encode with { Encryption = encode.Encryption! with { KeyId = null } };
        File.WriteAllBytes(storeFile, JsonColdStorePayloadCodec.Encode(System.Text.Encoding.UTF8.GetBytes(json), metadataOptions, JsonColdStoreFilePath.Of("_store.json")));

        await using var db = new Db(directory, seedConfig + "+enc");
        var result = await db.Database.RepairJsonColdStoreAsync();

        Assert.Equal(0, result.QuarantinedRecords);
        Assert.Equal(12, Directory.GetFiles(RecordsDirectory(directory)).Length);
        for (var i = 0; i < 12; i++)
            Assert.Equal("x" + i, (await db.Database.ReadJsonColdStoreAsync<Item>("i" + i))!.Text);
        var diagnostics = await db.Database.GetJsonColdStoreDiagnosticsAsync();
        Assert.False(diagnostics.EncryptionPending);
        Assert.Equal(0, diagnostics.PlaintextProtectedDocumentCount);
        Assert.All(Directory.GetFiles(RecordsDirectory(directory)), f => Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(f))));
        await db.Database.VerifyJsonColdStoreAsync();
    }

    // ------------------------------------------------------------------ G22

    private static readonly JsonColdStoreOptions EncOptions =
        new JsonColdStoreOptionsBuilder("x").UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Key(7))).Build();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEncryptedStoreWithoutItsStoreFileNeedsTheKeyBeforeAnythingIsWritten(bool alsoWithoutModelFile)
    {
        var directory = await SeedAsync("enc");
        File.Delete(Path.Combine(directory, "_store.json"));
        if (alsoWithoutModelFile)
            File.Delete(Path.Combine(directory, "_model.json"));
        var before = HashRecords(directory);

        await using var db = new Db(directory, "plain");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            db.Items.Add(new Item { Id = "new1" });
            await db.SaveChangesAsync();
        });

        Assert.Contains("requires a configured encryption key", exception.Message);
        Assert.False(File.Exists(Path.Combine(directory, "_store.json")));
        Assert.Equal(before, HashRecords(directory));

        // The files are a converted store's: only a repair that takes them opens it again.
        await using var right = new Db(directory, "enc");
        await right.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
        right.Items.Add(new Item { Id = "new2", Text = "n" });
        await right.SaveChangesAsync();
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(Path.Combine(directory, "_store.json"))));
        for (var i = 0; i < 12; i++)
            Assert.Equal("x" + i, (await right.Database.ReadJsonColdStoreAsync<Item>("i" + i))!.Text);
        await right.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AStoreThatZeroPointTwoPointZeroLeftWithAPlainStoreFileOpensWithTheRightKey()
    {
        // That release's files: encrypted and not bound, named by their keys, and a plain store file that says
        // nothing of encryption and has no file format.
        var directory = await SeedAsync("plain");
        foreach (var file in Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Append(Path.Combine(directory, "_model.json")))
        {
            var bytes = File.ReadAllBytes(file);
            var payload = JsonColdStorePayloadCodec.IsEnvelope(bytes)
                ? JsonColdStorePayloadCodec.Decode(bytes, new JsonColdStoreOptionsBuilder(directory).Build(), default)
                : bytes;
            var target = Path.GetFileName(Path.GetDirectoryName(file)) == "records"
                ? Path.ChangeExtension(file, ".jcs")
                : file;
            File.WriteAllBytes(target, JsonColdStorePayloadCodec.Encode(payload, EncOptions, default));
            if (target != file)
                File.Delete(file);
        }

        var storeFile = Path.Combine(directory, "_store.json");
        var written = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(storeFile))!.AsObject();
        written.Remove("fileFormat");
        File.WriteAllText(
            storeFile,
            written.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        await using var right = new Db(directory, "enc");
        for (var i = 0; i < 12; i++)
            Assert.Equal("x" + i, (await right.Database.ReadJsonColdStoreAsync<Item>("i" + i))!.Text);
        right.Items.Add(new Item { Id = "new2", Text = "n" });
        await right.SaveChangesAsync();
        await right.Database.VerifyJsonColdStoreAsync();
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(storeFile)));
    }

    // ------------------------------------------------------------------ diagnostics and notice

    [Fact]
    public async Task DiagnosticsShowCountSizeAndOldestOverRecordsAndKept()
    {
        var directory = await SeedAsync("plain", count: 1);
        var records = Path.Combine(directory, "_quarantine", "records");
        var kept = Path.Combine(directory, "_quarantine", "kept");
        Directory.CreateDirectory(records);
        Directory.CreateDirectory(kept);
        File.WriteAllBytes(Path.Combine(records, "a.jcs"), new byte[100]);
        Directory.CreateDirectory(Path.Combine(kept, "n_SXRlbQ"));
        File.WriteAllBytes(Path.Combine(kept, "n_SXRlbQ", "b.json"), new byte[23]);
        var oldest = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(kept, "n_SXRlbQ", "b.json"), oldest);

        await using var db = new Db(directory, "plain");
        var diagnostics = await db.Database.GetJsonColdStoreDiagnosticsAsync();

        Assert.Equal(2, diagnostics.QuarantineFileCount);
        Assert.Equal(123, diagnostics.QuarantineBytes);
        Assert.Equal(new DateTimeOffset(oldest), diagnostics.OldestQuarantineAt);
    }

    [Fact]
    public async Task NoticeIsNullWithoutQuarantineAndNamesCountSizeOldestAndFolderWithIt()
    {
        var directory = await SeedAsync("plain", count: 1);
        Assert.Null(JsonColdStoreQuarantineNotice.Describe(directory));

        Directory.CreateDirectory(Path.Combine(directory, "_quarantine", "kept", "n_SXRlbQ"));
        Assert.Null(JsonColdStoreQuarantineNotice.Describe(directory));

        var file = Path.Combine(directory, "_quarantine", "kept", "n_SXRlbQ", "b.json");
        File.WriteAllBytes(file, new byte[23]);
        Directory.CreateDirectory(Path.Combine(directory, "_quarantine", "records"));
        File.WriteAllBytes(Path.Combine(directory, "_quarantine", "records", "a.jcs"), new byte[100]);
        File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var message = JsonColdStoreQuarantineNotice.Describe(directory);

        Assert.NotNull(message);
        Assert.Contains("2 quarantined files", message);
        Assert.DoesNotContain("never deletes", message);
        Assert.Contains("123 bytes", message);
        Assert.Contains("2020-01-02", message);
        Assert.Contains(Path.Combine(directory, "_quarantine"), message);
    }
}
