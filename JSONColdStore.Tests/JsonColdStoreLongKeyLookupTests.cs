using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// No record can be stored under a key too long for a file name, so a lookup of one finds nothing.
public sealed class JsonColdStoreLongKeyLookupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindAndAFilterForATooLongKeyFindNothing(bool encrypted)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-long-key-tests", Guid.NewGuid().ToString("N"));
        await using (var writing = new LongKeyContext(directory, encrypted))
        {
            writing.Notes.Add(new Note { Id = "a" });
            await writing.SaveChangesAsync();
        }

        var key = new string('k', 5000);
        await using var context = new LongKeyContext(directory, encrypted);

        Assert.Null(await context.Notes.FindAsync(key));
        Assert.Empty(await context.Notes.AsNoTracking().Where(note => note.Id == key).ToListAsync());
    }

    public sealed class Note
    {
        public string Id { get; set; } = "";
    }

    private sealed class LongKeyContext(string directory, bool encrypted) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                if (encrypted)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
            });
    }
}
