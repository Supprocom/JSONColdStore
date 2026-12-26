using System.Text;
using System.Text.Json;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// A transaction holds the hash and index documents in memory until its commit. The store it commits is the store
/// that the same saves leave without a transaction, byte for byte.
/// </summary>
public sealed class JsonColdStoreTransactionDocumentTests
{
    public sealed class Entry
    {
        public int Id { get; set; }

        public string Tag { get; set; } = "";

        public string Code { get; set; } = "";

        public double Amount { get; set; }
    }

    private const string Shared = "SharedEntityWithAVeryLongName";

    private static readonly string TooLong = Shared + new string('x', 200);

    private sealed class Db(string path, string mode = "plain") : DbContext
    {
        public DbSet<Entry> Entries => Set<Entry>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Entry>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Id).ValueGeneratedNever();
                entity.HasIndex(x => x.Tag);
                entity.HasIndex(x => x.Code).IsUnique();
            });
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder =>
            {
                builder.UseFsyncOnWrite(false);
                if (mode == "encrypted")
                    builder.UseEncryptionKey(EncryptionKey());
                if (mode == "integrity")
                    builder.UseIntegrityKey(IntegrityKey());
            });
    }

    private static JsonColdStoreEncryptionKey EncryptionKey() =>
        JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray());

    private static JsonColdStoreIntegrityKey IntegrityKey() =>
        JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)9, 32).ToArray());

    // The files under entities/ as text, with every envelope opened. A hash is checked against the record file
    // of its own store and then left out, because an encrypted record has other bytes each time it is written.
    private static SortedDictionary<string, string> Decoded(string directory, string mode)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory);
        if (mode == "encrypted")
            builder.UseEncryptionKey(EncryptionKey());
        if (mode == "integrity")
            builder.UseIntegrityKey(IntegrityKey());
        var options = builder.Build();

        var root = Path.Combine(directory, "entities");
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string NamedByKey(string path) =>
            JsonColdStoreEncryptExistingStoreTests.KeyNamePath(options, Path.GetRelativePath(directory, path));
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            if (JsonColdStorePayloadCodec.IsEnvelope(bytes))
                bytes = JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.In(directory, file));
            var text = Encoding.UTF8.GetString(bytes);
            if (Path.GetFileName(file) == "stamps.json")
            {
                // The times are those of the two runs: the record ids and sizes are compared.
                var stamps = JsonSerializer.Deserialize<SortedDictionary<string, long[]>>(text)!;
                text = string.Join(';', stamps.Select(stamp => $"{stamp.Key}:{stamp.Value[0]}"));
            }

            if (Path.GetFileName(file) == "hashes.json")
            {
                var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(text)!;
                foreach (var (recordId, hash) in hashes)
                {
                    var record = Assert.Single(
                        Directory.GetFiles(Path.Combine(Path.GetDirectoryName(file)!, "records")),
                        path => Path.GetFileNameWithoutExtension(NamedByKey(path)) == recordId);
                    Assert.Equal(JsonColdStoreHashStore.ComputeHash(File.ReadAllBytes(record)), hash);
                }

                text = string.Join(",", hashes.Keys);
            }

            // Sealed names differ from store to store: the two stores are compared by the keys.
            files[NamedByKey(file)] = text;
        }

        return files;
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("encrypted")]
    [InlineData("integrity")]
    public async Task HoldingTheDocumentsCommitsWhatWritingThemAtEverySaveCommits(string mode)
    {
        var stores = new List<SortedDictionary<string, string>>();
        foreach (var hold in new[] { false, true })
        {
            var directory = NewDirectory();
            await using (var db = new Db(directory, mode))
            {
                db.Entries.AddRange(New(1, "a"), New(2, "a"), New(3, "b"));
                await db.SaveChangesAsync();
                await using var transaction = await db.Database.BeginTransactionAsync();
                if (!hold)
                    ((JsonColdStoreTransaction)transaction).WriteDocumentsAtEverySave();
                await SavesAsync(db);
                await transaction.CommitAsync();
            }

            stores.Add(Decoded(directory, mode));
        }

        Assert.Equal(stores[0], stores[1]);
    }

    private sealed class LongNameDb(string path) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>(TooLong, entity =>
            {
                entity.IndexerProperty<int>("Id").ValueGeneratedNever();
                entity.HasKey("Id");
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder => builder.UseFsyncOnWrite(false));
    }

    [Fact]
    public async Task AnEntityWhoseFolderNameIsTooLongIsNamedWithTheLengthAndNothingIsSaved()
    {
        var directory = NewDirectory();
        await using var db = new LongNameDb(directory);
        db.Set<Dictionary<string, object>>(TooLong).Add(new Dictionary<string, object> { ["Id"] = 1 });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Contains(TooLong, exception.Message, StringComparison.Ordinal);
        Assert.Contains("folder name would have", exception.Message, StringComparison.Ordinal);
        Assert.Contains("at most 255", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(directory, "entities")));
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "txd-" + Guid.NewGuid().ToString("N"));

    private static Entry New(int id, string tag) => new() { Id = id, Tag = tag, Code = "c" + id };

    private static async Task SeedAsync(string directory)
    {
        await using var db = new Db(directory);
        db.Entries.AddRange(New(1, "a"), New(2, "a"), New(3, "b"));
        await db.SaveChangesAsync();
    }

    // Adds, a change that moves a record to another value, one that takes over a freed unique value, and a delete.
    private static async Task SavesAsync(Db db, Func<Db, Task>? inTheMiddle = null)
    {
        db.Entries.Add(New(4, "b"));
        await db.SaveChangesAsync();
        var first = await db.Entries.FindAsync(1);
        first!.Tag = "c";
        first.Code = "free-before";
        await db.SaveChangesAsync();
        if (inTheMiddle is not null)
            await inTheMiddle(db);
        db.Entries.Add(new Entry { Id = 5, Tag = "a", Code = "c1" });
        await db.SaveChangesAsync();
        db.Entries.Remove((await db.Entries.FindAsync(3))!);
        await db.SaveChangesAsync();
    }

    private static SortedDictionary<string, string> Files(string directory)
    {
        var root = Path.Combine(directory, "entities");
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            files[Path.GetRelativePath(root, file)] = Convert.ToBase64String(File.ReadAllBytes(file));

        return files;
    }

    // As Files, for two stores written apart in time: a stamp holds the write time of its record file. Each stamp is
    // checked against that file of its own store, and then stands for the record's id and size.
    private static SortedDictionary<string, string> Committed(string directory)
    {
        var root = Path.Combine(directory, "entities");
        var files = Files(directory);
        foreach (var file in Directory.GetFiles(root, "stamps.json", SearchOption.AllDirectories))
        {
            var stamps = JsonSerializer.Deserialize<SortedDictionary<string, long[]>>(File.ReadAllBytes(file))!;
            foreach (var (recordId, stamp) in stamps)
            {
                var record = new FileInfo(Assert.Single(Directory.GetFiles(
                    Path.Combine(Path.GetDirectoryName(file)!, "records"), recordId + ".*")));
                Assert.Equal([record.Length, record.LastWriteTimeUtc.Ticks], stamp);
            }

            files[Path.GetRelativePath(root, file)] =
                string.Join(';', stamps.Select(stamp => $"{stamp.Key}:{stamp.Value[0]}"));
        }

        return files;
    }

    private static async Task<string> WithoutTransactionAsync()
    {
        var directory = NewDirectory();
        await SeedAsync(directory);
        await using var db = new Db(directory);
        await SavesAsync(db);
        return directory;
    }

    private static async Task<string> WithTransactionAsync(Func<Db, Task>? inTheMiddle = null)
    {
        var directory = NewDirectory();
        await SeedAsync(directory);
        await using var db = new Db(directory);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await SavesAsync(db, inTheMiddle);
        await transaction.CommitAsync();
        return directory;
    }

    [Fact]
    public async Task TheCommittedStoreIsByteForByteTheStoreOfTheSameSavesWithoutATransaction()
    {
        var expected = await WithoutTransactionAsync();

        var actual = await WithTransactionAsync();

        Assert.Equal(Committed(expected), Committed(actual));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedSaveInTheMiddleLeavesTheCommitUnchanged(bool failsWhileWriting)
    {
        var expected = await WithoutTransactionAsync();

        var actual = await WithTransactionAsync(async db =>
        {
            db.Entries.Add(New(10, "z"));
            // A value that is taken is refused before anything is staged; a number without a JSON form only when
            // its record is written, after the save's first record.
            db.Entries.Add(failsWhileWriting
                ? new Entry { Id = 11, Tag = "z", Code = "c11", Amount = double.NaN }
                : new Entry { Id = 11, Tag = "z", Code = "c2" });
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
        });

        Assert.Equal(Committed(expected), Committed(actual));
    }

    [Fact]
    public async Task ReadsOfTheTransactionSeeItsDocumentsAndARollbackLeavesTheStoreAsItWas()
    {
        var directory = NewDirectory();
        await SeedAsync(directory);
        var before = Files(directory);
        await using (var db = new Db(directory))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await SavesAsync(db);
            db.ChangeTracker.Clear();

            var tagged = await db.Database.ReadJsonColdStoreIndexAsync<Entry>(nameof(Entry.Tag), "a");
            Assert.Equal(new[] { 2, 5 }, tagged.Select(x => x.Id).Order());
            db.Entries.Add(new Entry { Id = 6, Tag = "a", Code = "c1" });
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            await transaction.RollbackAsync();
        }

        Assert.Equal(before, Files(directory));
    }
}
