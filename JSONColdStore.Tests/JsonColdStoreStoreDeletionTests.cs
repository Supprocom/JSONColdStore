using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// EnsureDeleted beside other writers, and stopped halfway: the lock is held until the last file is gone, and what is
// left can be deleted again.
public sealed class JsonColdStoreStoreDeletionTests
{
    [Fact]
    public async Task TheWriterLockIsHeldUntilTheStoreFilesAreGone()
    {
        var root = NewDirectory();
        await using var context = await SeededAsync(root);
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseWriterLockTimeout(TimeSpan.Zero)
            .Build();
        var looked = false;
        JsonColdStoreDatabaseCreator.BeforeTheLockIsReleasedForTests.Value = () =>
        {
            looked = true;
            Assert.Equal("_locks", Assert.Single(Directory.GetFileSystemEntries(root).Select(Path.GetFileName)));
            Assert.Throws<InvalidOperationException>(
                () => JsonColdStoreDatabaseLock.AcquireAsync(options).GetAwaiter().GetResult());
        };
        try
        {
            Assert.True(await context.Database.EnsureDeletedAsync());
        }
        finally
        {
            JsonColdStoreDatabaseCreator.BeforeTheLockIsReleasedForTests.Value = null;
        }

        Assert.True(looked);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ASaveThatWaitedForTheDeletionStartsANewStore()
    {
        var root = NewDirectory();
        await using var context = await SeededAsync(root);
        Task? save = null;
        JsonColdStoreDatabaseCreator.BeforeTheLockIsReleasedForTests.Value = () =>
        {
            save = Task.Run(async () =>
            {
                await using var other = new NoteContext(root);
                other.Notes.Add(new Note { Id = "after", Text = "kept" });
                await other.SaveChangesAsync();
            });
            Thread.Sleep(300);
            Assert.False(save.IsCompleted);
        };
        try
        {
            Assert.True(await context.Database.EnsureDeletedAsync());
        }
        finally
        {
            JsonColdStoreDatabaseCreator.BeforeTheLockIsReleasedForTests.Value = null;
        }

        await save!;
        await using var reader = new NoteContext(root);
        Assert.Equal("after", Assert.Single(await reader.Notes.AsNoTracking().ToListAsync()).Id);
        Assert.Equal(1, (await reader.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    [Fact]
    public async Task AWriterThatWaitsWhileTheFolderIsDeletedGetsTheLock()
    {
        // Windows keeps the folder until the lock file in it is closed.
        if (OperatingSystem.IsWindows())
            return;

        var root = NewDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseWriterLockTimeout(TimeSpan.FromSeconds(5))
            .Build();
        var first = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        var waiting = JsonColdStoreDatabaseLock.AcquireAsync(options);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        Directory.Delete(root, recursive: true);

        using var second = await waiting;
        Assert.True(File.Exists(LockPath(root)));
        first.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionThatFailedCanBeDoneAgain(bool withKey)
    {
        // The superuser may delete everywhere.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var root = NewDirectory();
        await using var context = await SeededAsync(root, withKey);
        var records = Path.GetDirectoryName(RecordFiles(root)[0])!;
        File.SetUnixFileMode(records, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => context.Database.EnsureDeletedAsync());
            Assert.True(File.Exists(Path.Combine(root, "_store.json")));
        }
        finally
        {
            File.SetUnixFileMode(records, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await AssertCanBeDeletedAsync(context, root);
    }

    // What a kill in the middle leaves: the store file, and only part of what it stands for.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionThatWasKilledCanBeDoneAgain(bool withKey)
    {
        var root = NewDirectory();
        await using var context = await SeededAsync(root, withKey);
        File.Delete(RecordFiles(root)[0]);
        File.Delete(Path.Combine(root, "_heads.json"));
        File.Delete(Path.Combine(root, "_model.json"));

        await AssertCanBeDeletedAsync(context, root);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACreationThatWasStoppedDoesNotBlockTheNextOne(bool marker, bool temporaryFile)
    {
        var root = NewDirectory();
        Directory.CreateDirectory(Path.Combine(root, "_locks"));
        await File.WriteAllTextAsync(LockPath(root), "{}");
        if (marker)
            await File.WriteAllTextAsync(Path.Combine(root, "_seed-pending.json"), "{}");
        if (temporaryFile)
            await File.WriteAllTextAsync(Path.Combine(root, "_store.json.tmp-0123456789abcdef0123456789abcdef"), "{");

        await using var context = new NoteContext(root);
        Assert.False(await context.Database.EnsureDeletedAsync());
        Assert.Empty(Directory.GetFileSystemEntries(root));
        Assert.True(await context.Database.EnsureCreatedAsync());
    }

    [Fact]
    public async Task AFileOfSomebodyElseBesideTheLockFolderIsKept()
    {
        var root = NewDirectory();
        Directory.CreateDirectory(Path.Combine(root, "_locks"));
        var other = Path.Combine(root, "report.tmp-2024");
        await File.WriteAllTextAsync(other, "mine");

        await using var context = new NoteContext(root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.EnsureDeletedAsync());

        Assert.Equal("mine", await File.ReadAllTextAsync(other));
    }

    private static async Task AssertCanBeDeletedAsync(NoteContext context, string root)
    {
        Assert.True(await context.Database.EnsureDeletedAsync());
        Assert.False(Directory.Exists(root));
        Assert.True(await context.Database.EnsureCreatedAsync());
        Assert.Empty(await context.Notes.AsNoTracking().ToListAsync());
    }

    private static string[] RecordFiles(string root) =>
        [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "records")
            .Order(StringComparer.Ordinal)];

    private static string LockPath(string root) => Path.Combine(
        root,
        JsonColdStoreDatabaseLock.LockDirectoryName,
        JsonColdStoreDatabaseLock.WriterLockFileName);

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));

    // With a key: a plain store that the key converted.
    private static async Task<NoteContext> SeededAsync(string root, bool withKey = false)
    {
        await using (var plain = new NoteContext(root))
        {
            await plain.Database.EnsureCreatedAsync();
            plain.Notes.Add(new Note { Id = "one", Text = "old" });
            await plain.SaveChangesAsync();
        }

        var context = new NoteContext(root, withKey);
        context.Notes.Add(new Note { Id = "two", Text = "old" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return context;
    }

    private sealed class NoteContext(string directory, bool withKey = false) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false)
                    .UseWriterLockTimeout(TimeSpan.FromSeconds(10))
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (withKey)
                    builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(Convert.ToBase64String(new byte[32])));
            });
    }

    private sealed class Note
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }
}
