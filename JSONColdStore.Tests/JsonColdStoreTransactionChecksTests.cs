using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// A save inside a transaction makes the same checks as a save outside one, at once, against the store plus what
/// earlier saves of the transaction have queued. Only the public API is used, so the same tests run on 0.2.0.
/// </summary>
public sealed class JsonColdStoreTransactionChecksTests
{
    public sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    public sealed class Account
    {
        public int Id { get; set; }

        public string Code { get; set; } = "";
    }

    private sealed class Db(string path, bool encrypted) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().HasKey(n => n.Id);
            modelBuilder.Entity<Note>().Property(n => n.Id).ValueGeneratedNever();
            modelBuilder.Entity<Account>().HasKey(a => a.Id);
            modelBuilder.Entity<Account>().Property(a => a.Id).ValueGeneratedNever();
            modelBuilder.Entity<Account>().HasIndex(a => a.Code).IsUnique();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(path, builder =>
            {
                builder.UseFsyncOnWrite(false);
                if (encrypted)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()));
            });
    }

    public static TheoryData<bool> Both => new() { false, true };

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "txn-" + Guid.NewGuid().ToString("N"));

    private static async Task<string?> TextAsync(string directory, bool encrypted, int id)
    {
        await using var db = new Db(directory, encrypted);
        return (await db.Notes.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id))?.Text;
    }

    private static async Task<int> CountAsync(string directory, bool encrypted)
    {
        await using var db = new Db(directory, encrypted);
        return (await db.Database.ScanJsonColdStoreAsync<Note>()).Count;
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task TheSameKeyAddedInTwoSavesOfOneTransactionIsRefusedAtTheSecondSave(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Notes.Add(new Note { Id = 35, Text = "first" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 35, Text = "second" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        Assert.Equal("first", await TextAsync(directory, encrypted, 35));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AKeyThatIsStoredIsRefusedAtTheSaveNotAtCommit(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            db.Notes.Add(new Note { Id = 1, Text = "stored" });
            await db.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Notes.Add(new Note { Id = 1, Text = "again" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        Assert.Equal("stored", await TextAsync(directory, encrypted, 1));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ADeletedKeyMayBeAddedAgainInTheSameTransaction(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            db.Notes.Add(new Note { Id = 1, Text = "stored" });
            await db.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var stored = await db.Notes.SingleAsync(n => n.Id == 1);
            db.Notes.Remove(stored);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 1, Text = "new" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal("new", await TextAsync(directory, encrypted, 1));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AKeyAddedDeletedAndAddedAgainInOneTransactionIsStoredOnce(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var first = new Note { Id = 5, Text = "one" };
            db.Notes.Add(first);
            await db.SaveChangesAsync();
            db.Notes.Remove(first);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 5, Text = "two" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 5, Text = "three" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        Assert.Equal("two", await TextAsync(directory, encrypted, 5));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task OneRecordChangedInThreeSavesEndsWithTheLastValue(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            db.Notes.Add(new Note { Id = 1, Text = "stored" });
            await db.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var note = await db.Notes.SingleAsync(n => n.Id == 1);
            foreach (var text in new[] { "a", "b", "c" })
            {
                note.Text = text;
                await db.SaveChangesAsync();
            }

            await transaction.CommitAsync();
        }

        Assert.Equal("c", await TextAsync(directory, encrypted, 1));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AUniqueIndexValueIsRefusedAcrossTwoSavesLikeOutsideATransaction(bool encrypted)
    {
        var outside = NewDirectory();
        Exception? expected = null;
        await using (var db = new Db(outside, encrypted))
        {
            db.Accounts.Add(new Account { Id = 1, Code = "c1" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Accounts.Add(new Account { Id = 2, Code = "c1" });
            expected = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        }

        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Accounts.Add(new Account { Id = 1, Code = "c1" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Accounts.Add(new Account { Id = 2, Code = "c1" });
            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            Assert.Equal(expected.GetType(), thrown.GetType());
            await transaction.CommitAsync();
        }

        await using var read = new Db(directory, encrypted);
        Assert.Equal([1], (await read.Database.ScanJsonColdStoreAsync<Account>()).Select(a => a.Id).Order());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AUniqueValueThatTheTransactionHasFreedMayBeTakenAgain(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            db.Accounts.Add(new Account { Id = 1, Code = "c1" });
            await db.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var stored = await db.Accounts.SingleAsync(a => a.Id == 1);
            stored.Code = "c2";
            await db.SaveChangesAsync();
            db.Accounts.Add(new Account { Id = 2, Code = "c1" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using var read = new Db(directory, encrypted);
        var all = (await read.Database.ScanJsonColdStoreAsync<Account>()).OrderBy(a => a.Id).Select(a => a.Code).ToArray();
        Assert.Equal(["c2", "c1"], all);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ARefusedSaveLeavesTheQueueAsItWasAndCommitWritesOnlyTheGoodSaves(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Notes.Add(new Note { Id = 1, Text = "good1" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 1, Text = "bad" });
            db.Notes.Add(new Note { Id = 2, Text = "bad-together" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 3, Text = "good2" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal("good1", await TextAsync(directory, encrypted, 1));
        Assert.Null(await TextAsync(directory, encrypted, 2));
        Assert.Equal("good2", await TextAsync(directory, encrypted, 3));
        Assert.Equal(2, await CountAsync(directory, encrypted));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ARefusedSaveThenRollbackLeavesTheStoreUntouched(bool encrypted)
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory, encrypted))
        {
            db.Notes.Add(new Note { Id = 9, Text = "stored" });
            await db.SaveChangesAsync();
        }

        await using (var db = new Db(directory, encrypted))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Notes.Add(new Note { Id = 1, Text = "queued" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Notes.Add(new Note { Id = 1, Text = "bad" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await transaction.RollbackAsync();
        }

        Assert.Null(await TextAsync(directory, encrypted, 1));
        Assert.Equal("stored", await TextAsync(directory, encrypted, 9));
        Assert.Equal(1, await CountAsync(directory, encrypted));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task AnotherContextCannotSaveTheSameKeyWhileTheTransactionIsOpen(bool encrypted)
    {
        var directory = NewDirectory();
        await using var first = new Db(directory, encrypted);
        await using var transaction = await first.Database.BeginTransactionAsync();
        first.Notes.Add(new Note { Id = 7, Text = "first" });
        await first.SaveChangesAsync();

        await using var second = new Db(directory, encrypted);
        second.Notes.Add(new Note { Id = 7, Text = "second" });
        var secondSave = second.SaveChangesAsync();
        await Task.Delay(1500);
        Assert.False(secondSave.IsCompleted);

        await transaction.CommitAsync();
        await Assert.ThrowsAsync<DbUpdateException>(() => secondSave);
        Assert.Equal("first", await TextAsync(directory, encrypted, 7));
    }

}
