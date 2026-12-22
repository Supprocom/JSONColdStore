using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>On Linux and macOS the new folder of a store with an encryption key is for its owner only.</summary>
public sealed class JsonColdStoreFolderPermissionTests : IDisposable
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode Others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly string _parent = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "permission-" + Guid.NewGuid().ToString("N"));

    private string Store => Path.Combine(_parent, "store");

    public void Dispose()
    {
        if (Directory.Exists(_parent))
            Directory.Delete(_parent, recursive: true);
    }

    [Fact]
    public async Task ANewFolderOfAnEncryptedStoreIsForItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return;

        await SaveAsync(encrypted: true);

        Assert.Equal(Owner, File.GetUnixFileMode(Store) & (Owner | Others));
        await using var context = new NoteContext(Store, encrypted: true);
        Assert.Equal("text", (await context.Notes.SingleAsync(note => note.Id == 1)).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderThatExistsKeepsItsPermissions(bool encrypted)
    {
        if (OperatingSystem.IsWindows())
            return;

        const UnixFileMode shared = Owner | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        Directory.CreateDirectory(Store);
        File.SetUnixFileMode(Store, shared);

        await SaveAsync(encrypted);

        Assert.Equal(shared, File.GetUnixFileMode(Store) & (Owner | Others));
    }

    private async Task SaveAsync(bool encrypted)
    {
        await using var context = new NoteContext(Store, encrypted);
        context.Add(new Note { Id = 1, Text = "text" });
        await context.SaveChangesAsync();
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class NoteContext(string directory, bool encrypted) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                if (encrypted)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32]));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Note>().Property(note => note.Id).ValueGeneratedNever();
    }
}
