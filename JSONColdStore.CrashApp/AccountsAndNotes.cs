using JSONColdStore;
using Microsoft.EntityFrameworkCore;

// One save over two types, for the test that kills the process before every file operation of it.
// The save changes one account, deletes one, adds one and changes two notes.
internal static class AccountsAndNotes
{
    private const string Old = "accounts 1=a/0;2=b/0 notes 1=one/0;2=two/0";
    private const string New = "accounts 1=a2/1;3=c/1 notes 1=one2/1;2=two2/1";

    public static async Task<int> SeedAsync(string folder)
    {
        await using var db = new AccountsDb(folder);
        await db.Database.EnsureCreatedAsync();
        db.Accounts.AddRange(new Account { Id = 1, Name = "a" }, new Account { Id = 2, Name = "b" });
        db.Notes.AddRange(new Note { Id = 1, Text = "one" }, new Note { Id = 2, Text = "two" });
        await db.SaveChangesAsync();
        return 0;
    }

    // Creates armFile just before the change is made, so that only the save's own file operations are counted.
    public static async Task<int> ChangeAsync(string folder, string armFile, bool transaction)
    {
        await using var db = new AccountsDb(folder);
        var first = await db.Accounts.FindAsync(1) ?? throw new InvalidOperationException("account 1 is missing");
        var second = await db.Accounts.FindAsync(2) ?? throw new InvalidOperationException("account 2 is missing");
        var one = await db.Notes.FindAsync(1) ?? throw new InvalidOperationException("note 1 is missing");
        var two = await db.Notes.FindAsync(2) ?? throw new InvalidOperationException("note 2 is missing");
        File.WriteAllText(armFile, "armed");

        void ChangeAccounts()
        {
            first.Name = "a2";
            first.Version = 1;
            db.Accounts.Remove(second);
            db.Accounts.Add(new Account { Id = 3, Name = "c", Version = 1 });
        }

        void ChangeNotes()
        {
            one.Text = "one2";
            one.Version = 1;
            two.Text = "two2";
            two.Version = 1;
        }

        if (transaction)
        {
            await using var open = await db.Database.BeginTransactionAsync();
            ChangeAccounts();
            await db.SaveChangesAsync();
            ChangeNotes();
            await db.SaveChangesAsync();
            await open.CommitAsync();
        }
        else
        {
            ChangeAccounts();
            ChangeNotes();
            await db.SaveChangesAsync();
        }

        Console.WriteLine("returned");
        return 0;
    }

    // Opens the store for writing, prints "state old", "state new" or "state mixed", and exits 0 only when the data
    // is all old or all new, the index agrees with it, Verify passes and nothing of a save is left behind.
    public static async Task<int> CheckAsync(string folder, TextWriter output)
    {
        await using var db = new AccountsDb(folder);
        await db.Database.EnsureCreatedAsync();

        var accounts = (await db.Database.ScanJsonColdStoreAsync<Account>()).OrderBy(x => x.Id).ToList();
        var notes = (await db.Database.ScanJsonColdStoreAsync<Note>()).OrderBy(x => x.Id).ToList();
        var found = "accounts " + string.Join(";", accounts.Select(x => $"{x.Id}={x.Name}/{x.Version}"))
            + " notes " + string.Join(";", notes.Select(x => $"{x.Id}={x.Text}/{x.Version}"));
        var state = found == Old ? "old" : found == New ? "new" : "mixed";
        output.WriteLine(found);
        output.WriteLine("state " + state);
        var consistent = state != "mixed";

        foreach (var name in new[] { "a", "a2", "b", "c" })
        {
            var byIndex = (await db.Database.ReadJsonColdStoreIndexAsync<Account>(nameof(Account.Name), name))
                .Select(x => x.Id).Order().ToList();
            var byScan = accounts.Where(x => x.Name == name).Select(x => x.Id).Order().ToList();
            if (!byIndex.SequenceEqual(byScan))
            {
                output.WriteLine($"FAILED index Name={name} returns [{string.Join(",", byIndex)}], scan returns [{string.Join(",", byScan)}]");
                consistent = false;
            }
        }

        var verified = await db.Database.VerifyJsonColdStoreAsync();
        output.WriteLine($"verified {verified.VerifiedRecords} records, {verified.VerifiedIndexes} indexes");

        foreach (var name in new[] { "pending", "staged" })
        {
            var path = Path.Combine(folder, "_transactions", name);
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            {
                output.WriteLine($"FAILED _transactions/{name} is not empty");
                consistent = false;
            }
        }

        return consistent ? 0 : 1;
    }

    private sealed class Account
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public int Version { get; set; }
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";

        public int Version { get; set; }
    }

    private sealed class AccountsDb(string folder) : DbContext
    {
        public DbSet<Account> Accounts => Set<Account>();

        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(folder);

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Account>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Id).ValueGeneratedNever();
                entity.HasIndex(x => x.Name);
            });
            model.Entity<Note>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Id).ValueGeneratedNever();
            });
        }
    }
}
