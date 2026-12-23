using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// No record is stored under an empty text key, so a filter that asks for one finds no rows.
public sealed class JsonColdStoreEmptyKeyFilterTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AFilterForAnEmptyTextKeyFindsNoRows(string empty)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-empty-key-tests", Guid.NewGuid().ToString("N"));
        await using var context = new EmptyKeyContext(directory);
        context.Notes.Add(new Note { Id = "a" });
        await context.SaveChangesAsync();

        Assert.Empty(await context.Notes.AsNoTracking().Where(note => note.Id == empty).ToListAsync());
        Assert.Empty(await context.Notes.AsNoTracking().Where(note => new[] { empty }.Contains(note.Id)).ToListAsync());
        Assert.Equal(0, await context.Notes.CountAsync(note => note.Id == empty));
        Assert.Equal("a", Assert.Single(await context.Notes.AsNoTracking().Where(note => note.Id != empty).ToListAsync()).Id);
    }

    public sealed class Note
    {
        public string Id { get; set; } = "";
    }

    private sealed class EmptyKeyContext(string directory) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }
}
