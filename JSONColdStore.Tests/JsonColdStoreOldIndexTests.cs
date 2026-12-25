using System.Security.Cryptography;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// A store created before 0.2.0 has no journal, so a crash can leave an index without a record. Its indexes are
/// rebuilt once by the first writer, and no reader answers from them before.
/// </summary>
public sealed class JsonColdStoreOldIndexTests
{
    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Tag { get; set; } = "";
    }

    public sealed class Uq
    {
        public string Id { get; set; } = "";
        public string Code { get; set; } = "";
    }

    public sealed class Fragile
    {
        public static bool Break;

        public Fragile()
        {
            if (Break)
                throw new InvalidOperationException("the constructor of Fragile fails");
        }

        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class Db(string directory, JsonColdStoreEncryptionKey? key = null, List<string>? log = null) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();
        public DbSet<Uq> Uqs => Set<Uq>();
        public DbSet<Fragile> Fragiles => Set<Fragile>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Tag);
            });
            modelBuilder.Entity<Fragile>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Name);
            });
            modelBuilder.Entity<Uq>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Code).IsUnique();
            });
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                if (key is not null)
                    store.UseEncryptionKey(key);
            });
            if (log is not null)
                options.LogTo(log.Add, Microsoft.Extensions.Logging.LogLevel.Warning);
        }
    }

    // The name holds "c0", a value the warning test looks for: a check must not be satisfied by the folder's path.
    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-old-index-tests", "c0" + Guid.NewGuid().ToString("N"));

    private static JsonColdStoreOptions Options(string directory, JsonColdStoreEncryptionKey? key = null)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory).UseFsyncOnWrite(false);
        if (key is not null)
            builder.UseEncryptionKey(key);
        return builder.Build();
    }

    private static JsonColdStoreEncryptionKey NewKey() =>
        JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

    private static string EntityName(Type type) => type.FullName!;

    /// <summary>Six items tagged "t" and six uniques, written by this version, then made to look like a crash of an old one.</summary>
    private static async Task<string> OldStoreAsync(
        string providerVersion = "0.1.0-alpha.10+b631",
        JsonColdStoreEncryptionKey? key = null,
        bool dropIndexEntry = true,
        bool withFragile = false)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, key))
        {
            if (withFragile)
            {
                for (var i = 0; i < 3; i++)
                    db.Fragiles.Add(new Fragile { Id = "f" + i, Name = "n" });
            }

            for (var i = 0; i < 6; i++)
            {
                db.Items.Add(new Item { Id = "i" + i, Tag = "t" });
                db.Uqs.Add(new Uq { Id = "u" + i, Code = "c" + i });
            }

            await db.SaveChangesAsync();
        }

        var options = Options(directory, key);
        var catalog = new JsonColdStoreCatalog(options);
        var metadata = await catalog.LoadAndValidateAsync();
        await catalog.WriteMetadataAsync(metadata with { ProviderVersion = providerVersion }, CancellationToken.None);
        if (dropIndexEntry)
            await new JsonColdStoreIndexStore(options, key is not null).RemoveAsync(EntityName(typeof(Item)), "Tag", "i2");

        return directory;
    }

    private static async Task<IReadOnlyList<string>> TagIndexAsync(string directory, JsonColdStoreEncryptionKey? key = null) =>
        (await new JsonColdStoreIndexStore(Options(directory, key), key is not null)
            .ReadAllRecordIdsAsync(EntityName(typeof(Item)), "Tag")).ToArray();

    private static async Task<JsonColdStoreStoreMetadata> MetadataAsync(string directory, JsonColdStoreEncryptionKey? key = null) =>
        await new JsonColdStoreCatalog(Options(directory, key)).LoadAndValidateAsync();

    private static async Task SaveOneAsync(string directory, JsonColdStoreEncryptionKey? key = null, List<string>? log = null, string id = "i9")
    {
        await using var db = new Db(directory, key, log);
        db.Items.Add(new Item { Id = id, Tag = "other" });
        await db.SaveChangesAsync();
    }

    private const string Six = "i0,i1,i2,i3,i4,i5";

    [Fact]
    public async Task AWriterRebuildsTheIndexesOnceAndTheFilterThroughTheIndexFindsEveryRecord()
    {
        var directory = await OldStoreAsync();
        Assert.Equal("i0,i1,i3,i4,i5", string.Join(",", await TagIndexAsync(directory)));

        await SaveOneAsync(directory);

        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        var metadata = await MetadataAsync(directory);
        Assert.NotNull(metadata.IndexesRebuiltAt);
        Assert.Equal("0.1.0-alpha.10+b631", metadata.ProviderVersion);
        await using var db = new Db(directory);
        var found = await db.Database.ReadJsonColdStoreIndexAsync<Item>("Tag", "t");
        Assert.Equal(Six, string.Join(",", found.Select(item => item.Id).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task TheRebuildHappensOnceOnlyAndWarnsBeforeAndAfter()
    {
        var directory = await OldStoreAsync();
        var log = new List<string>();
        await SaveOneAsync(directory, log: log);

        Assert.Single(log, line => line.Contains("Rebuilding the indexes", StringComparison.Ordinal) && line.Contains("once", StringComparison.Ordinal));
        Assert.Single(log, line => line.Contains("12 records", StringComparison.Ordinal) || line.Contains("13 records", StringComparison.Ordinal));
        Assert.Contains(log, line => line.Contains("3 indexes", StringComparison.Ordinal));

        // The gap comes back by hand: a store that was rebuilt is not rebuilt again.
        await new JsonColdStoreIndexStore(Options(directory), false).RemoveAsync(EntityName(typeof(Item)), "Tag", "i1");
        var second = new List<string>();
        await SaveOneAsync(directory, log: second, id: "i10");
        Assert.Empty(second);
        Assert.DoesNotContain("i1", await TagIndexAsync(directory));
    }

    [Theory]
    [InlineData("0.1.0-alpha.8")]
    [InlineData("0.1.3")]
    [InlineData("not a version")]
    public async Task OldAndUnreadableVersionsAreRebuilt(string version)
    {
        var directory = await OldStoreAsync(version);

        await SaveOneAsync(directory);

        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
    }

    [Theory]
    [InlineData("0.2.0")]
    [InlineData("0.2.1+abcdef")]
    [InlineData("1.0.0")]
    public async Task AStoreOfTheJournalVersionsIsNeverRebuiltAndGetsNoMark(string version)
    {
        var directory = await OldStoreAsync(version);
        var before = await File.ReadAllBytesAsync(Path.Combine(directory, "_store.json"));

        await SaveOneAsync(directory);

        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(directory, "_store.json")));
        Assert.DoesNotContain("i2", await TagIndexAsync(directory));
    }

    [Fact]
    public async Task ANewStoreHasNoMarkAndNoWarning()
    {
        var directory = NewDirectory();
        var log = new List<string>();
        await SaveOneAsync(directory, log: log);

        Assert.Null((await MetadataAsync(directory)).IndexesRebuiltAt);
        Assert.DoesNotContain("indexesRebuiltAt", await File.ReadAllTextAsync(Path.Combine(directory, "_store.json")), StringComparison.Ordinal);
        Assert.Empty(log);
    }

    [Fact]
    public async Task AQueryWithoutWriteAccessNeedsAnAllowedScanUntilTheIndexesAreBuilt()
    {
        var directory = await OldStoreAsync();
        await using var writerLock = await JsonColdStoreDatabaseLockHolder.HoldAsync(Options(directory));

        await using var db = new Db(directory);
        var exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => db.Items.Where(item => item.Tag == "t").AsNoTracking().ToListAsync());

        Assert.Contains("isn't built yet", exception.Message);
        Assert.Null((await MetadataAsync(directory)).IndexesRebuiltAt);
        Assert.Equal("i0,i1,i3,i4,i5", string.Join(",", await TagIndexAsync(directory)));
    }

    [Fact]
    public async Task AQueryWithWriteAccessRebuildsFirstAndThenReads()
    {
        var directory = await OldStoreAsync();

        await using (var db = new Db(directory))
        {
            var found = await db.Items.Where(item => item.Tag == "t").AsNoTracking().ToListAsync();
            Assert.Equal(Six, string.Join(",", found.Select(item => item.Id).Order(StringComparer.Ordinal)));
        }

        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
        Assert.Equal(Six, string.Join(",", await TagIndexAsync(directory)));
    }

    [Fact]
    public async Task ReadingAnIndexByNameWithoutWriteAccessStopsAndNamesTheWayOut()
    {
        var directory = await OldStoreAsync();
        await using var writerLock = await JsonColdStoreDatabaseLockHolder.HoldAsync(Options(directory));

        await using var db = new Db(directory);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Database.ReadJsonColdStoreIndexAsync<Item>("Tag", "t"));

        Assert.Contains("RebuildJsonColdStoreIndexesAsync", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADuplicateInAUniqueIndexKeepsTheStoreOpenAndIsNamedInTheWarning()
    {
        var directory = await OldStoreAsync(dropIndexEntry: false);
        var record = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Uq))),
            "records",
            "u1.json");
        await File.WriteAllTextAsync(record, (await File.ReadAllTextAsync(record)).Replace("\"c1\"", "\"c0\"", StringComparison.Ordinal));
        var log = new List<string>();

        await SaveOneAsync(directory, log: log);

        Assert.Contains(log, line => line.Contains("u0, u1", StringComparison.Ordinal) && line.Contains("Uq.Code", StringComparison.Ordinal));
        // The lines name the store's folder, whose random name may hold the value.
        var lines = log.Select(line => line.Replace(directory, "", StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(lines, line => line.Contains("c0", StringComparison.Ordinal) && !line.Contains("u0", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("'c0'", StringComparison.Ordinal));
        Assert.Equal(6, (await ScanUqsAsync(directory)).Count);
        await using var db = new Db(directory);
        db.Uqs.Add(new Uq { Id = "u7", Code = "c0" });
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
    }

    private static async Task<IReadOnlyList<Uq>> ScanUqsAsync(string directory)
    {
        await using var db = new Db(directory);
        return await db.Database.ScanJsonColdStoreAsync<Uq>();
    }

    [Fact]
    public async Task ADamagedRecordThatTheOldIndexDoesNotNameIsLeftOutAndNamedAndTheStoreStillOpens()
    {
        var directory = await OldStoreAsync(dropIndexEntry: false);
        await new JsonColdStoreIndexStore(Options(directory), false).RemoveAsync(EntityName(typeof(Item)), "Tag", "i4");
        var record = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Item))),
            "records",
            "i4.json");
        await File.WriteAllTextAsync(record, "{ this is not json");
        var log = new List<string>();

        await SaveOneAsync(directory, log: log);

        Assert.Equal("i0,i1,i2,i3,i5,i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.Contains(log, line => line.Contains("i4.json", StringComparison.Ordinal));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
    }

    [Theory]
    [InlineData("{\"Tag\":\"t\"}")]
    [InlineData("{\"Id\":\"i4\",\"Tag\":{\"a\":1}}")]
    [InlineData("{\"Id\":\"other\",\"Tag\":\"t\"}")]
    [InlineData("[1,2,3]")]
    public async Task ARecordThatCannotBecomeAnEntityKeepsItsOldEntryAndIsNamedWhateverIsWrongWithIt(string content)
    {
        var directory = await OldStoreAsync(dropIndexEntry: false);
        var record = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Item))),
            "records",
            "i4.json");
        await File.WriteAllTextAsync(record, content);
        var log = new List<string>();

        await SaveOneAsync(directory, log: log);

        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.Contains(log, line => line.Contains("i4.json", StringComparison.Ordinal));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
    }

    [Fact]
    public async Task WhenNoRecordOfAnyTypeCanBeReadTheIndexFilesAreGoneAndTheSaveSaysWhichRecordIsBroken()
    {
        // Every type of the model has records: a type without any gets an empty index, which stays.
        var directory = await OldStoreAsync(dropIndexEntry: false, withFragile: true);
        foreach (var record in Directory.GetFiles(Path.Combine(directory, "entities"), "*.json", SearchOption.AllDirectories)
                     .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "records"))
        {
            await File.WriteAllTextAsync(record, "{ broken");
        }

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => SaveOneAsync(directory));

        Assert.Contains(".json", exception.Message, StringComparison.Ordinal);
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(directory, "entities"), "*.json", SearchOption.AllDirectories),
            file => Path.GetFileName(Path.GetDirectoryName(file)) == "indexes");
    }

    [Fact]
    public async Task OneTypeWithNoReadableRecordLosesItsIndexFilesAndTheOtherTypesAreRebuilt()
    {
        var directory = await OldStoreAsync(withFragile: true);
        var fragileIndex = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Fragile))),
            "indexes",
            JsonColdStoreNameEncoder.EncodePathSegment("Name") + ".json");
        Assert.True(File.Exists(fragileIndex));
        var log = new List<string>();
        Fragile.Break = true;
        try
        {
            await SaveOneAsync(directory, log: log);

            Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
            Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
            Assert.False(File.Exists(fragileIndex));
            Assert.Contains(log, line => line.Contains("Fragile", StringComparison.Ordinal) && line.Contains("index files were deleted", StringComparison.Ordinal));
            await using var db = new Db(directory);
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ReadJsonColdStoreIndexAsync<Fragile>("Name", "n"));
            Assert.Contains("missing", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Fragile.Break = false;
        }

        // The class is fixed: the next save of that type builds the index whole.
        await using (var db = new Db(directory))
        {
            db.Fragiles.Add(new Fragile { Id = "f9", Name = "n" });
            await db.SaveChangesAsync();
        }

        await using var read = new Db(directory);
        var found = await read.Database.ReadJsonColdStoreIndexAsync<Fragile>("Name", "n");
        Assert.Equal("f0,f1,f2,f9", string.Join(",", found.Select(item => item.Id).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterOnADamagedRecordsValueStillSaysSoAndOtherValuesGiveTheirRows(bool encrypted)
    {
        using var key = encrypted ? NewKey() : null;
        var directory = await OldStoreAsync("0.1.3", key, dropIndexEntry: false);
        var folder = JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Item)));
        var name = encrypted
            ? JsonColdStoreEncryptExistingStoreTests.NamesOf(Options(directory, key), folder).Name("i4")
            : "i4";
        // As an earlier version left it, where no list of the saved files leaves a file written past a save out.
        if (encrypted)
            await JsonColdStoreBoundFilesTests.RewriteInTheFirstFormatAsync(directory, Options(directory, key), storeFileEncrypted: true);
        // The old index has i4 under another value than the other items.
        await new JsonColdStoreIndexStore(Options(directory, key), encrypted)
            .UpsertAsync(EntityName(typeof(Item)), "Tag", "x", "i4");
        // An encrypted store names its record files .jcs.
        var record = Assert.Single(Directory.GetFiles(Path.Combine(directory, "entities", folder, "records"), name + ".*"));
        var bytes = await File.ReadAllBytesAsync(record);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(record, bytes);

        await SaveOneAsync(directory, key);

        Assert.NotNull((await MetadataAsync(directory, key)).IndexesRebuiltAt);
        await using var db = new Db(directory, key);
        await Assert.ThrowsAnyAsync<Exception>(() => db.Items.Where(item => item.Tag == "x").AsNoTracking().ToListAsync());
        var found = await db.Items.Where(item => item.Tag == "t").AsNoTracking().ToListAsync();
        Assert.Equal("i0,i1,i2,i3,i5", string.Join(",", found.Select(item => item.Id).Order(StringComparer.Ordinal)));
        Assert.Equal("i9", Assert.Single(await db.Items.Where(item => item.Tag == "other").AsNoTracking().ToListAsync()).Id);
    }

    [Fact]
    public async Task ADamagedFileOfTheOldLayoutDoesNotKeepTheStoreFromOpening()
    {
        var directory = await OldStoreAsync();
        var legacy = Path.Combine(directory, nameof(Item));
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(Path.Combine(legacy, "i8.json"), "{ broken");
        var log = new List<string>();

        await SaveOneAsync(directory, log: log);

        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.Contains(log, line => line.Contains("i8.json", StringComparison.Ordinal));
    }

    private sealed class ItemOnlyDb(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Tag);
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    [Fact]
    public async Task IndexFilesOfTypesThisModelDoesNotKnowAreDeletedWithTheRebuild()
    {
        var directory = await OldStoreAsync();
        var uqIndex = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(EntityName(typeof(Uq))),
            "indexes",
            JsonColdStoreNameEncoder.EncodePathSegment("Code") + ".json");
        Assert.True(File.Exists(uqIndex));

        await using (var other = new ItemOnlyDb(directory))
        {
            other.Items.Add(new Item { Id = "i9", Tag = "other" });
            await other.SaveChangesAsync();
        }

        Assert.False(File.Exists(uqIndex));
        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);

        // The context that knows the type builds its index from the records at its next save.
        await using var db = new Db(directory);
        db.Uqs.Add(new Uq { Id = "u9", Code = "c9" });
        await db.SaveChangesAsync();
        Assert.Equal("u0,u1,u2,u3,u4,u5,u9", string.Join(",", await UqIndexAsync(directory)));
    }

    [Fact]
    public async Task NothingIsDeletedThroughALinkedFolderUnderEntities()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating a link needs a privilege there.

        var directory = await OldStoreAsync();
        var outside = NewDirectory();
        Directory.CreateDirectory(Path.Combine(outside, "indexes"));
        var file = Path.Combine(outside, "indexes", "keep.json");
        await File.WriteAllTextAsync(file, "{}");
        Directory.CreateSymbolicLink(Path.Combine(directory, "entities", "n_bGluaw"), outside);

        await SaveOneAsync(directory);

        Assert.True(File.Exists(file));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
    }

    private static async Task<IReadOnlyList<string>> UqIndexAsync(string directory) =>
        (await new JsonColdStoreIndexStore(Options(directory), false)
            .ReadAllRecordIdsAsync(EntityName(typeof(Uq)), "Code")).ToArray();

    [Fact]
    public async Task AnEncryptedStoreIsRebuiltToo()
    {
        using var key = NewKey();
        var directory = await OldStoreAsync(key: key);

        await SaveOneAsync(directory, key);

        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory, key)));
        Assert.NotNull((await MetadataAsync(directory, key)).IndexesRebuiltAt);
    }

    [Fact]
    public async Task FilesWithoutAStoreFileCountAsOld()
    {
        var directory = await OldStoreAsync();
        File.Delete(Path.Combine(directory, "_store.json"));

        await SaveOneAsync(directory);

        Assert.Equal(Six + ",i9", string.Join(",", await TagIndexAsync(directory)));
        Assert.NotNull((await MetadataAsync(directory)).IndexesRebuiltAt);
    }
}

internal static class JsonColdStoreDatabaseLockHolder
{
    internal static async Task<IAsyncDisposable> HoldAsync(JsonColdStoreOptions options) =>
        new Holder(await JsonColdStoreDatabaseLock.AcquireAsync(options));

    private sealed class Holder(JsonColdStoreDatabaseLock inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
