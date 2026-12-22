using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Converters on generated keys, on concurrency tokens and on keys whose stored text is long.</summary>
public sealed class JsonColdStoreConverterKeyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "converter-keys-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    // The record names hold the stored numbers (the key plus 1000): the next key follows the keys, not the names.
    [Fact]
    public async Task AGeneratedKeyWithAConverterIsNumberedByTheKeyAlsoWithoutACounterFile()
    {
        await using (var context = new Db(_root))
        {
            context.AddRange(new Numbered(), new Numbered());
            await context.SaveChangesAsync();
        }

        File.Delete(Path.Combine(_root, "_transactions", "counters.json"));

        await using (var context = new Db(_root))
        {
            var third = new Numbered();
            context.Add(third);
            await context.SaveChangesAsync();

            Assert.Equal(3, third.Id);
            Assert.Equal([1, 2, 3], (await context.Set<Numbered>().ToListAsync()).Select(row => row.Id).Order());
        }
    }

    // The stored token is the value in upper case: the context still holds what it saved, and saves again.
    [Fact]
    public async Task AConcurrencyTokenWithAConverterThatChangesTheValueIsNoConflictByItself()
    {
        await using var context = new Db(_root);
        var row = new Versioned { Id = 1, Token = "a" };
        context.Add(row);
        await context.SaveChangesAsync();

        row.Token = "b";
        await context.SaveChangesAsync();
        row.Token = "c";
        await context.SaveChangesAsync();

        await using var other = new Db(_root);
        Assert.Equal("C", (await other.Set<Versioned>().SingleAsync()).Token);
    }

    [Fact]
    public async Task AKeyWhoseStoredTextIsTooLongForAFileNameIsSavedAndFound()
    {
        var key = new string('k', 300);
        await using (var context = new Db(_root))
        {
            context.Add(new Padded { Id = "short", Note = "s" });
            context.Add(new Padded { Id = key, Note = "l" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(_root))
        {
            Assert.Equal("l", (await context.Set<Padded>().FindAsync(key))!.Note);
            Assert.Equal("s", (await context.Set<Padded>().FindAsync("short"))!.Note);
        }
    }

    private sealed class Numbered
    {
        public int Id { get; set; }
    }

    private sealed class Versioned
    {
        public int Id { get; set; }
        public string Token { get; set; } = "";
    }

    private sealed class Padded
    {
        public string Id { get; set; } = "";
        public string Note { get; set; } = "";
    }

    private sealed class Db(string root) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(root, store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Numbered>().Property(row => row.Id).HasConversion(id => id + 1000, stored => stored - 1000);
            modelBuilder.Entity<Versioned>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<Versioned>().Property(row => row.Token)
                .IsConcurrencyToken()
                .HasConversion(token => token.ToUpperInvariant(), stored => stored);
            modelBuilder.Entity<Padded>().Property(row => row.Id).HasConversion(id => "p-" + id, stored => stored.Substring(2));
        }
    }
}
