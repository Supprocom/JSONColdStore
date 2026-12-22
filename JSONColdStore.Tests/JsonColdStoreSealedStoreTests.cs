using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>The record files of an encrypted store don't show the key in their names.</summary>
public sealed class JsonColdStoreSealedStoreTests
{
    // Too long to be sealed into a file name, and short enough for a plain store.
    private static readonly string LongKey = new('k', 180);

    [Fact]
    public async Task RecordsAreWrittenReadChangedAndDeletedUnderSealedNames()
    {
        var directory = NewDirectory();
        await AddAsync(directory, encrypted: true, "short", LongKey);

        Assert.All(Names(directory), name => Assert.True(name.StartsWith("s_") || name.StartsWith("t_"), name));
        Assert.Equal([LongKey, "short"], await ReadAsync(directory, encrypted: true));
        await using (var context = new SealedContext(directory, encrypted: true))
        {
            var note = (await context.Notes.FindAsync(LongKey))!;
            note.Text = "changed";
            await context.SaveChangesAsync();
            context.Notes.Remove((await context.Notes.FindAsync("short"))!);
            await context.SaveChangesAsync();
        }

        Assert.StartsWith("t_", Assert.Single(Names(directory)));
        Assert.Equal([LongKey], await ReadAsync(directory, encrypted: true));
    }

    [Fact]
    public async Task AddingTheKeyRenamesTheRecordsOfThePlainStore()
    {
        var directory = NewDirectory();
        await AddAsync(directory, encrypted: false, "short", LongKey);
        Assert.All(Names(directory), name => Assert.StartsWith("n_", name));

        await AddAsync(directory, encrypted: true, "third");

        Assert.Equal(3, Names(directory).Length);
        Assert.All(Names(directory), name => Assert.True(name.StartsWith("s_") || name.StartsWith("t_"), name));
        Assert.Equal([LongKey, "short", "third"], await ReadAsync(directory, encrypted: true));
        await using var context = new SealedContext(directory, encrypted: true);
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task ALostHashDocumentLeavesALongNameToARepairThatTakesTheFiles()
    {
        var directory = NewDirectory();
        await AddAsync(directory, encrypted: true, LongKey);
        File.Delete(Directory.GetFiles(directory, "hashes.json", SearchOption.AllDirectories).Single());
        var file = Names(directory).Single();

        await using (var context = new SealedContext(directory, encrypted: true))
            await Assert.ThrowsAnyAsync<Exception>(() => context.Database.RepairJsonColdStoreAsync());
        Assert.Equal(file, Names(directory).Single());
        await using (var context = new SealedContext(directory, encrypted: true))
            _ = await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        Assert.Equal([LongKey], await ReadAsync(directory, encrypted: true));
    }

    private static string[] Names(string directory) =>
        Directory.GetFiles(Path.Combine(directory, "entities"), "*.jcs", SearchOption.AllDirectories)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task AddAsync(string directory, bool encrypted, params string[] ids)
    {
        await using var context = new SealedContext(directory, encrypted);
        context.Notes.AddRange(ids.Select(id => new SealedNote { Id = id, Text = "first" }));
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadAsync(string directory, bool encrypted)
    {
        await using var context = new SealedContext(directory, encrypted);
        return (await context.Notes.AsNoTracking().ToListAsync())
            .Select(note => note.Id)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class SealedContext(string directory, bool encrypted) : DbContext
    {
        public DbSet<SealedNote> Notes => Set<SealedNote>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (encrypted)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32]));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<SealedNote>();
    }

    private sealed class SealedNote
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }
}
