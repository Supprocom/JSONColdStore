using System.Data;
using JSONColdStore;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreInsertAndFindTests
{
    [Fact]
    public async Task AddOfAnExistingKeyFailsAndKeepsTheStoredRecord()
    {
        var options = CreateOptions("insert-existing-key-");
        await SeedAsync(options, "first", "hello");

        await using (var context = new NoteDbContext(options))
        {
            context.Notes.Add(new NoteEntity { Id = "first", Text = "second" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        Assert.Equal("hello", await ReadTextAsync(options, "first"));
    }

    [Fact]
    public async Task AddOfAnExistingKeyInsideATransactionFailsAtTheSaveAndKeepsTheStoredRecord()
    {
        var options = CreateOptions("insert-existing-key-transaction-");
        await SeedAsync(options, "first", "hello");

        await using (var context = new NoteDbContext(options))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            context.Notes.Add(new NoteEntity { Id = "first", Text = "second" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        Assert.Equal("hello", await ReadTextAsync(options, "first"));
    }

    [Fact]
    public async Task AnInsertEditedLaterInTheSameTransactionStillRefusesAnExistingKey()
    {
        var options = CreateOptions("insert-then-edit-transaction-");
        await SeedAsync(options, "first", "hello");

        await using (var context = new NoteDbContext(options))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var note = new NoteEntity { Id = "first", Text = "second" };
            context.Notes.Add(note);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            note.Text = "third";
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            await transaction.CommitAsync();
        }

        Assert.Equal("hello", await ReadTextAsync(options, "first"));
    }

    [Fact]
    public async Task ADeleteThenAddOfTheSameKeyInOneTransactionReplacesTheRecord()
    {
        var options = CreateOptions("delete-then-add-transaction-");
        await SeedAsync(options, "first", "hello");

        await using (var context = new NoteDbContext(options))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var existing = await context.Notes.SingleAsync(note => note.Id == "first");
            context.Notes.Remove(existing);
            await context.SaveChangesAsync();
            context.Notes.Add(new NoteEntity { Id = "first", Text = "second" });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal("second", await ReadTextAsync(options, "first"));
    }

    [Fact]
    public async Task FindAsyncReturnsTheRecordForAStringKey()
    {
        var options = CreateOptions("find-string-key-");
        await SeedAsync(options, "first", "hello");

        await using var context = new NoteDbContext(options);
        var note = await context.Notes.FindAsync("first");

        Assert.NotNull(note);
        Assert.Equal("hello", note.Text);
        Assert.Null(await context.Notes.FindAsync("missing"));
    }

    [Fact]
    public async Task FindAsyncReturnsTheRecordForAGuidKey()
    {
        var builder = new DbContextOptionsBuilder<GuidNoteDbContext>();
        builder.UseJsonColdStoreDatabase(
            TestDirectory("find-guid-key-" + Guid.NewGuid().ToString("N")),
            store => store.UseFsyncOnWrite(false));
        var id = Guid.Parse("71000000-0000-0000-0000-000000000001");

        await using (var context = new GuidNoteDbContext(builder.Options))
        {
            context.Notes.Add(new GuidNoteEntity { Id = id, Text = "hello" });
            await context.SaveChangesAsync();
        }

        await using (var context = new GuidNoteDbContext(builder.Options))
        {
            var note = await context.Notes.FindAsync(id);

            Assert.NotNull(note);
            Assert.Equal("hello", note.Text);
        }
    }

    private static DbContextOptions<NoteDbContext> CreateOptions(string prefix)
    {
        var builder = new DbContextOptionsBuilder<NoteDbContext>();
        builder.UseJsonColdStoreDatabase(
            TestDirectory(prefix + Guid.NewGuid().ToString("N")),
            store => store.UseFsyncOnWrite(false));
        return builder.Options;
    }

    private static async Task SeedAsync(DbContextOptions<NoteDbContext> options, string id, string text)
    {
        await using var context = new NoteDbContext(options);
        context.Notes.Add(new NoteEntity { Id = id, Text = text });
        await context.SaveChangesAsync();
    }

    private static async Task<string?> ReadTextAsync(DbContextOptions<NoteDbContext> options, string id)
    {
        await using var context = new NoteDbContext(options);
        var note = await context.Notes.SingleOrDefaultAsync(value => value.Id == id);
        return note?.Text;
    }

    private static string TestDirectory(string name) =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", name);

    private sealed class NoteEntity
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }

    private sealed class NoteDbContext(DbContextOptions<NoteDbContext> options) : DbContext(options)
    {
        public DbSet<NoteEntity> Notes => Set<NoteEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<NoteEntity>(entity => entity.HasKey(value => value.Id));
    }

    private sealed class GuidNoteEntity
    {
        public Guid Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class GuidNoteDbContext(DbContextOptions<GuidNoteDbContext> options) : DbContext(options)
    {
        public DbSet<GuidNoteEntity> Notes => Set<GuidNoteEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<GuidNoteEntity>(entity => entity.HasKey(value => value.Id));
    }
}
