using System.Diagnostics;
using JSONColdStore.CrashApp;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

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
        var first1 = row.Unsigned;
        Assert.True(first1 > 0);
        Assert.Equal(BigEndian(first1), row.Bytes);
        Assert.Equal((long)first1, row.Signed);
        var guid = row.Mark;
        Assert.NotEqual(Guid.Empty, guid);
        var theirs = second.Set<Versioned>().Find(10)!;

        row.Text = "changed";
        first.SaveChanges();
        var second2 = row.Unsigned;
        Assert.True(second2 > first1);
        Assert.Equal(BigEndian(second2), row.Bytes);
        Assert.Equal((long)second2, row.Signed);
        Assert.NotEqual(guid, row.Mark);
        row.Text = "again";
        first.SaveChanges();

        theirs.Text = "stale";
        var error = Assert.Throws<DbUpdateConcurrencyException>(() => second.SaveChanges());
        Assert.Contains("10", error.Message, StringComparison.Ordinal);
        var entry = Assert.Single(error.Entries);
        entry.Reload();
        Assert.Equal("again", theirs.Text);
        var reloaded = theirs.Unsigned;
        Assert.True(reloaded > second2);
        theirs.Text = "after the reload";
        second.SaveChanges();
        Assert.True(theirs.Unsigned > reloaded);
    }

    [Theory]
    [InlineData(typeof(BytesVersioned), false)]
    [InlineData(typeof(UnsignedVersioned), false)]
    [InlineData(typeof(SignedVersioned), false)]
    [InlineData(typeof(GuidVersioned), false)]
    [InlineData(typeof(BytesVersioned), true)]
    [InlineData(typeof(UnsignedVersioned), true)]
    [InlineData(typeof(SignedVersioned), true)]
    [InlineData(typeof(GuidVersioned), true)]
    public void ARecordDeletedAndAddedAgainNeverHasAVersionItHadBefore(Type type, bool restart)
    {
        var directory = NewDirectory();
        // With restart, every context has services of its own: nothing is remembered but what is on disk.
        TokenTestContext Store() => new(directory, inMemory: false, restart);
        Row Create() => (Row)Activator.CreateInstance(type)!;

        using (var seed = Store())
        {
            var row = Create();
            row.Id = 1;
            seed.Add(row);
            seed.SaveChanges();
        }

        using var reader = Store();
        var read = (Row)reader.Find(type, 1)!;
        using (var other = Store())
        {
            other.Remove(other.Find(type, 1)!);
            other.SaveChanges();
        }

        using (var other = Store())
        {
            var again = Create();
            again.Id = 1;
            again.Text = "added again";
            other.Add(again);
            other.SaveChanges();
        }

        read.Text = "stale";
        Assert.Throws<DbUpdateConcurrencyException>(() => reader.SaveChanges());
        using var check = Store();
        Assert.Equal("added again", ((Row)check.Find(type, 1)!).Text);
    }

    [Fact]
    public async Task ARecordDeletedAndAddedAgainByAnotherProcessHasANewVersion()
    {
        var directory = NewDirectory();
        await using (var seed = new TokenContext(directory))
        {
            seed.Add(new TokenNote { Id = 1, Text = "one" });
            await seed.SaveChangesAsync();
        }

        await using var reader = new TokenContext(directory);
        var read = (await reader.Notes.FindAsync(1))!;
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("exec");
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "JSONColdStore.CrashApp.dll"));
        info.ArgumentList.Add("readd");
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add("1");
        using (var child = Process.Start(info)!)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            Assert.Equal("done", await child.StandardOutput.ReadLineAsync(limit.Token));
            await child.WaitForExitAsync(limit.Token);
        }

        read.Text = "stale";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => reader.SaveChangesAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UpdateAndRemoveOfARecordThatIsNotStoredAreRefused(bool inMemory, bool inTransaction)
    {
        var store = Seeded(inMemory);
        using var context = store();
        using var transaction = inTransaction ? context.Database.BeginTransaction() : null;

        // A type without a token.
        context.Update(new Plain { Id = 7, Text = "never stored" });
        Assert.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());
        context.ChangeTracker.Clear();
        context.Remove(new Plain { Id = 7 });
        Assert.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());
        context.ChangeTracker.Clear();

        // Saved and removed: the transaction's own saves count.
        context.Add(new Plain { Id = 8, Text = "added" });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        context.Update(new Plain { Id = 8, Text = "changed" });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        context.Remove(new Plain { Id = 8 });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        context.Update(new Plain { Id = 8, Text = "after the removal" });
        Assert.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());
        context.ChangeTracker.Clear();

        transaction?.Commit();
        Assert.Null(context.Set<Plain>().Find(7));
        Assert.Null(context.Set<Plain>().Find(8));
    }

    [Theory, MemberData(nameof(Providers))]
    public void UpdateAsAnotherTypeOfTheHierarchyIsRefused(bool inMemory)
    {
        var store = Seeded(inMemory);
        using var context = store();
        context.Add(new Plain { Id = 9, Text = "base" });
        context.SaveChanges();
        context.ChangeTracker.Clear();

        context.Update(new DerivedPlain { Id = 9, Text = "derived" });

        Assert.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());
    }

    private static byte[] BigEndian(ulong number)
    {
        var bytes = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes, number);
        return bytes;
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
    public async Task ARestoredSnapshotDoesNotGiveARowVersionASecondTime()
    {
        var directory = NewDirectory();
        TokenTestContext Store(string folder) => new(folder, inMemory: false);
        using var writer = Store(directory);
        var row = new Versioned { Id = 10, Text = "before the snapshot" };
        writer.Add(row);
        writer.SaveChanges();
        var snapshot = await writer.Database.CreateJsonColdStoreSnapshotAsync();
        row.Text = "after the snapshot";
        writer.SaveChanges();

        // Restored: the snapshot's folder is the store.
        var restored = NewDirectory();
        foreach (var file in Directory.EnumerateFiles(snapshot.SnapshotDirectory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(restored, Path.GetRelativePath(snapshot.SnapshotDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        using var after = Store(restored);
        var again = after.Set<Versioned>().Find(10)!;
        again.Text = "after the restore";
        after.SaveChanges();

        Assert.True(again.Unsigned > row.Unsigned);
    }

    [Fact]
    public async Task ARowVersionKeepsTheOtherCountersOfTheFile()
    {
        var store = Seeded(inMemory: false);
        using var context = store();
        var options = new JsonColdStoreOptions { DatabaseDirectory = context.Folder };
        await JsonColdStoreCounters.WriteAsync(options, new Dictionary<string, ulong> { ["key:Other"] = 7 }, default);

        context.Add(new Versioned { Id = 10, Text = "new" });
        context.SaveChanges();

        var counters = await JsonColdStoreCounters.ReadAsync(options, default);
        Assert.Equal(7UL, counters["key:Other"]);
        Assert.True(counters["rowversion"] > 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"rowversion\":12")]
    [InlineData("not json")]
    [InlineData("null")]
    public async Task AnUnreadableCounterFileIsAnErrorUntilRepairReplacesIt(string content)
    {
        var directory = NewDirectory();
        TokenTestContext Store() => new(directory, inMemory: false);
        ulong stored;
        using (var context = Store())
        {
            var row = new Versioned { Id = 10, Text = "new" };
            context.Add(row);
            context.SaveChanges();
            stored = row.Unsigned;
        }

        var file = Path.Combine(directory, "_transactions", "counters.json");
        File.WriteAllText(file, content);
        using (var context = Store())
        {
            context.Set<Versioned>().Find(10)!.Text = "changed";
            var error = Assert.Throws<InvalidDataException>(() => context.SaveChanges());
            Assert.Contains(file, error.Message, StringComparison.Ordinal);
            Assert.Contains("delete the file", error.Message, StringComparison.Ordinal);
            var verified = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());
            Assert.Contains(file, verified.Message, StringComparison.Ordinal);
        }

        using var after = Store();
        await after.Database.RepairJsonColdStoreAsync();
        var options = new JsonColdStoreOptions { DatabaseDirectory = directory };
        Assert.Equal(stored, (await JsonColdStoreCounters.ReadAsync(options, default))["rowversion"]);
        await after.Database.VerifyJsonColdStoreAsync();
        var again = after.Set<Versioned>().Find(10)!;
        again.Text = "after the repair";
        after.SaveChanges();
        Assert.True(again.Unsigned > stored);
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

    public abstract class Row
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    public sealed class BytesVersioned : Row
    {
        public byte[] Version { get; set; } = [];
    }

    public sealed class UnsignedVersioned : Row
    {
        public ulong Version { get; set; }
    }

    public sealed class SignedVersioned : Row
    {
        public long Version { get; set; }
    }

    public sealed class GuidVersioned : Row
    {
        public Guid Version { get; set; }
    }

    private class Plain
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class DerivedPlain : Plain;

    private sealed class Shadowed
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class TokenTestContext(string directory, bool inMemory, bool ownServices = false) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        public string Folder => directory;

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (ownServices)
                options.EnableServiceProviderCaching(false).ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            if (inMemory)
                options.UseInMemoryDatabase(directory);
            else
                options.EnableSensitiveDataLogging().UseJsonColdStoreDatabase(directory);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().Property(note => note.Id).ValueGeneratedNever();
            modelBuilder.Entity<Note>().Property(note => note.Stamp).IsConcurrencyToken();
            modelBuilder.Entity<LongNote>();
            modelBuilder.Entity<Plain>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<DerivedPlain>();
            modelBuilder.Entity<Shadowed>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<Shadowed>().Property<byte[]>("Version").IsRowVersion();
            if (inMemory)
                return;

            // Each on its own, not as one hierarchy.
            modelBuilder.Ignore<Row>();
            modelBuilder.Entity<BytesVersioned>().Property(row => row.Version).IsRowVersion();
            modelBuilder.Entity<UnsignedVersioned>().Property(row => row.Version).IsRowVersion();
            modelBuilder.Entity<SignedVersioned>().Property(row => row.Version).IsRowVersion();
            modelBuilder.Entity<GuidVersioned>().Property(row => row.Version).IsRowVersion();
            modelBuilder.Entity<BytesVersioned>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<UnsignedVersioned>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<SignedVersioned>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<GuidVersioned>().Property(row => row.Id).ValueGeneratedNever();

            var versioned = modelBuilder.Entity<Versioned>();
            versioned.Property(row => row.Id).ValueGeneratedNever();
            versioned.Property(row => row.Bytes).IsRowVersion();
            versioned.Property(row => row.Unsigned).IsRowVersion();
            versioned.Property(row => row.Signed).IsRowVersion();
            versioned.Property(row => row.Mark).IsRowVersion();
        }
    }
}
