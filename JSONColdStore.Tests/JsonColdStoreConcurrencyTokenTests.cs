using System.Diagnostics;
using JSONColdStore.CrashApp;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Concurrency tokens, beside EF Core's InMemory provider where it does the same thing. InMemory does not
// generate row versions, so those are checked on their own.
public sealed class JsonColdStoreConcurrencyTokenTests
{
    public static TheoryData<bool> Providers => new() { false, true };

    [Theory, MemberData(nameof(Providers))]
    public void TheSecondOfTwoSavesWithTheSameTokenIsRefused(bool inMemory)
    {
        var store = Seeded(inMemory);
        using var first = store();
        using var second = store();
        var mine = first.Notes.Find(1)!;
        var theirs = second.Notes.Find(1)!;

        mine.Text = "first";
        mine.Stamp = 2;
        first.SaveChanges();
        theirs.Text = "second";
        theirs.Stamp = 3;
        var other = second.Notes.Find(2)!;
        other.Text = "not saved either";

        var error = Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
        Assert.Same(theirs, Assert.Single(error.Entries).Entity);
        using var check = store();
        Assert.Equal("first", check.Notes.Find(1)!.Text);
        // InMemory applies a save entry by entry, so only this provider promises that nothing was saved.
        if (!inMemory)
            Assert.Equal("two", check.Notes.Find(2)!.Text);
    }

    [Theory, MemberData(nameof(Providers))]
    public void DeleteAgainstUpdateIsRefusedBothWays(bool inMemory)
    {
        var store = Seeded(inMemory);
        using (var deleter = store())
        using (var updater = store())
        {
            var doomed = deleter.Notes.Find(1)!;
            var changed = updater.Notes.Find(1)!;
            changed.Stamp = 2;
            updater.SaveChanges();
            deleter.Remove(doomed);
            Assert.Throws<DbUpdateConcurrencyException>(() => deleter.SaveChanges());
        }

        using (var deleter = store())
        using (var updater = store())
        {
            var changed = updater.Notes.Find(1)!;
            deleter.Remove(deleter.Notes.Find(1)!);
            deleter.SaveChanges();
            changed.Text = "late";
            Assert.Throws<DbUpdateConcurrencyException>(() => updater.SaveChanges());
        }

        using var check = store();
        Assert.Null(check.Notes.Find(1));
    }

    [Theory, MemberData(nameof(Providers))]
    public void ATokenOfABaseTypeHoldsForADerivedType(bool inMemory)
    {
        var store = Seeded(inMemory);
        using var first = store();
        using var second = store();
        var mine = first.Set<LongNote>().Find(3)!;
        var theirs = second.Set<LongNote>().Find(3)!;
        mine.Stamp = 2;
        first.SaveChanges();
        theirs.Extra = "late";
        Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
    }

    [Fact]
    public void InATransactionTheComparisonSeesTheSavesOfTheTransaction()
    {
        var store = Seeded(inMemory: false);
        using var context = store();
        using (var transaction = context.Database.BeginTransaction())
        {
            var note = context.Notes.Find(1)!;
            note.Text = "in the transaction";
            note.Stamp = 2;
            context.SaveChanges();

            context.ChangeTracker.Clear();
            context.Notes.Update(new Note { Id = 1, Text = "stale", Stamp = 3 }).Property(row => row.Stamp).OriginalValue = 1;
            Assert.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());
            transaction.Commit();
        }

        using var check = store();
        Assert.Equal("in the transaction", check.Notes.Find(1)!.Text);
    }

    [Theory, MemberData(nameof(Providers))]
    public void ARetryWithTheDatabaseValuesGoesThrough(bool inMemory)
    {
        var store = Seeded(inMemory);
        using var first = store();
        using var second = store();
        var theirs = second.Notes.Find(1)!;
        var mine = first.Notes.Find(1)!;
        mine.Stamp = 2;
        first.SaveChanges();
        theirs.Text = "retried";

        var error = Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
        var entry = Assert.Single(error.Entries);
        var stored = entry.GetDatabaseValues()!;
        Assert.Equal(2, stored.GetValue<int>(nameof(Note.Stamp)));
        entry.OriginalValues.SetValues(stored);
        second.SaveChanges();

        using var check = store();
        Assert.Equal("retried", check.Notes.Find(1)!.Text);
    }

    [Theory, MemberData(nameof(Providers))]
    public void ReloadReadsTheStoredValuesAndDetachesADeletedRecord(bool inMemory)
    {
        var store = Seeded(inMemory);
        using var first = store();
        using var second = store();
        var theirs = second.Notes.Find(1)!;
        var gone = second.Notes.Find(2)!;
        var mine = first.Notes.Find(1)!;
        mine.Text = "newer";
        mine.Stamp = 2;
        first.Remove(first.Notes.Find(2)!);
        first.SaveChanges();

        second.Entry(theirs).Reload();
        second.Entry(gone).Reload();

        Assert.Equal("newer", theirs.Text);
        Assert.Equal(2, theirs.Stamp);
        Assert.Equal(EntityState.Detached, second.Entry(gone).State);
    }

    [Fact]
    public void ARowVersionGetsANewValueAtEverySaveAndTheObjectHasIt()
    {
        var store = Seeded(inMemory: false);
        using var first = store();
        using var second = store();
        var row = new Versioned { Id = 10, Text = "new" };
        first.Add(row);
        first.SaveChanges();
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 1], row.Bytes);
        Assert.Equal(1UL, row.Unsigned);
        Assert.Equal(1L, row.Signed);
        var guid = row.Mark;
        Assert.NotEqual(Guid.Empty, guid);
        var theirs = second.Set<Versioned>().Find(10)!;

        row.Text = "changed";
        first.SaveChanges();
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 2], row.Bytes);
        Assert.Equal(2UL, row.Unsigned);
        Assert.Equal(2L, row.Signed);
        Assert.NotEqual(guid, row.Mark);
        row.Text = "again";
        first.SaveChanges();

        theirs.Text = "stale";
        var error = Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
        Assert.Contains("10", error.Message, StringComparison.Ordinal);
        var entry = Assert.Single(error.Entries);
        entry.Reload();
        Assert.Equal("again", theirs.Text);
        Assert.Equal(3UL, theirs.Unsigned);
        theirs.Text = "after the reload";
        second.SaveChanges();
        Assert.Equal(4UL, theirs.Unsigned);
    }

    [Fact]
    public void AShadowRowVersionIsComparedAndReloaded()
    {
        var store = Seeded(inMemory: false);
        using var first = store();
        using var second = store();
        var theirs = second.Set<Shadowed>().Find(20)!;
        var mine = first.Set<Shadowed>().Find(20)!;
        mine.Text = "first";
        first.SaveChanges();
        theirs.Text = "second";

        var error = Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
        var entry = Assert.Single(error.Entries);
        entry.OriginalValues.SetValues(entry.GetDatabaseValues()!);
        second.SaveChanges();

        using var check = store();
        Assert.Equal("second", check.Set<Shadowed>().Find(20)!.Text);
    }

    [Fact]
    public void ExecuteUpdateGivesARowANewVersion()
    {
        var store = Seeded(inMemory: false);
        using (var seed = store())
        {
            seed.Add(new Versioned { Id = 10, Text = "new" });
            seed.SaveChanges();
        }

        using var holder = store();
        var held = holder.Set<Versioned>().Find(10)!;
        using (var other = store())
            other.Set<Versioned>().Where(row => row.Id == 10).ExecuteUpdate(update => update.SetProperty(row => row.Text, "updated"));
        held.Text = "stale";
        Assert.Throws<DbUpdateConcurrencyException>(() => holder.SaveChanges());
    }

    [Fact]
    public async Task ASaveOfAnotherProcessIsNoticed()
    {
        var directory = NewDirectory();
        await using (var seed = new TokenContext(directory))
        {
            seed.Add(new TokenNote { Id = 1, Text = "one" });
            await seed.SaveChangesAsync();
        }

        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("exec");
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "JSONColdStore.CrashApp.dll"));
        info.ArgumentList.Add("token");
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add("1");
        using var child = Process.Start(info)!;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            Assert.Equal("loaded", await child.StandardOutput.ReadLineAsync(limit.Token));
            await using (var parent = new TokenContext(directory))
            {
                (await parent.Notes.FindAsync(1))!.Text = "parent";
                await parent.SaveChangesAsync();
            }

            await child.StandardInput.WriteLineAsync("go");
            Assert.Equal("conflict", await child.StandardOutput.ReadLineAsync(limit.Token));
            await child.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }

        await using var check = new TokenContext(directory);
        Assert.Equal("parent", (await check.Notes.FindAsync(1))!.Text);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "tokens-" + Guid.NewGuid().ToString("N"));

    private static Func<TokenTestContext> Seeded(bool inMemory)
    {
        var directory = NewDirectory();
        Func<TokenTestContext> store = () => new TokenTestContext(directory, inMemory);
        using var seed = store();
        seed.AddRange(
            new Note { Id = 1, Text = "one", Stamp = 1 },
            new Note { Id = 2, Text = "two", Stamp = 1 },
            new LongNote { Id = 3, Text = "three", Stamp = 1, Extra = "extra" });
        if (!inMemory)
            seed.Add(new Shadowed { Id = 20, Text = "shadowed" });
        seed.SaveChanges();
        return store;
    }

    private class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";

        public int Stamp { get; set; }
    }

    private sealed class LongNote : Note
    {
        public string Extra { get; set; } = "";
    }

    private sealed class Versioned
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";

        public byte[] Bytes { get; set; } = [];

        public ulong Unsigned { get; set; }

        public long Signed { get; set; }

        public Guid Mark { get; set; }
    }

    private sealed class Shadowed
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class TokenTestContext(string directory, bool inMemory) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (inMemory)
                options.UseInMemoryDatabase(directory);
            else
                options.UseJsonColdStoreDatabase(directory);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().Property(note => note.Id).ValueGeneratedNever();
            modelBuilder.Entity<Note>().Property(note => note.Stamp).IsConcurrencyToken();
            modelBuilder.Entity<LongNote>();
            modelBuilder.Entity<Shadowed>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<Shadowed>().Property<byte[]>("Version").IsRowVersion();
            if (inMemory)
                return;

            var versioned = modelBuilder.Entity<Versioned>();
            versioned.Property(row => row.Id).ValueGeneratedNever();
            versioned.Property(row => row.Bytes).IsRowVersion();
            versioned.Property(row => row.Unsigned).IsRowVersion();
            versioned.Property(row => row.Signed).IsRowVersion();
            versioned.Property(row => row.Mark).IsRowVersion();
        }
    }
}
