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

    private sealed class Db(string path) : DbContext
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
            options.UseJsonColdStoreDatabase(path, builder => builder.UseFsyncOnWrite(false));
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

        Assert.Equal(Files(expected), Files(actual));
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

        Assert.Equal(Files(expected), Files(actual));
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
