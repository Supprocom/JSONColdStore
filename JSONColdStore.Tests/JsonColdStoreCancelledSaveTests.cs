using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreCancelledSaveTests
{
    private const int Records = 200;

    [Fact]
    public async Task ASaveCancelledOnceItsManifestExistsReturnsAndKeepsTheData()
    {
        var root = NewDirectory();
        using (var seed = NewContext(root))
            seed.Database.EnsureCreated();

        using var cancelAtCommit = CancelWhenAManifestAppears(root, out var cancellation);
        using (var context = NewContext(root))
        {
            context.Accounts.AddRange(Enumerable.Range(1, Records).Select(id => new CancelAccount { Id = id, Name = "n" + id }));

            Assert.Equal(Records, await context.SaveChangesAsync(cancellation.Token));
        }

        Assert.True(cancellation.IsCancellationRequested, "the token was never cancelled, so the test proves nothing");
        Assert.Empty(PendingManifests(root));
        using var verify = NewContext(root);
        Assert.Equal(Records, await verify.Accounts.CountAsync());
    }

    [Fact]
    public async Task ATransactionCancelledOnceItsManifestExistsCommitsAndKeepsTheData()
    {
        var root = NewDirectory();
        using (var seed = NewContext(root))
            seed.Database.EnsureCreated();

        using var cancelAtCommit = CancelWhenAManifestAppears(root, out var cancellation);
        using (var context = NewContext(root))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Accounts.AddRange(Enumerable.Range(1, Records).Select(id => new CancelAccount { Id = id, Name = "n" + id }));
            await context.SaveChangesAsync();

            await transaction.CommitAsync(cancellation.Token);
        }

        Assert.True(cancellation.IsCancellationRequested, "the token was never cancelled, so the test proves nothing");
        Assert.Empty(PendingManifests(root));
        using var verify = NewContext(root);
        Assert.Equal(Records, await verify.Accounts.CountAsync());
    }

    [Fact]
    public async Task ASaveCancelledBeforeItsCommitStillThrowsAndLeavesTheOldState()
    {
        var root = NewDirectory();
        using (var seed = NewContext(root))
        {
            seed.Database.EnsureCreated();
            seed.Accounts.Add(new CancelAccount { Id = 1, Name = "old" });
            seed.SaveChanges();
        }

        using var cancellation = new CancellationTokenSource();
        using (var context = NewContext(root))
        {
            context.Accounts.Add(new CancelAccount { Id = 2, Name = "new" });
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        }

        Assert.Empty(PendingManifests(root));
        using var verify = NewContext(root);
        Assert.Equal(["old"], verify.Accounts.Select(a => a.Name).ToArray());
    }

    // The manifest is the commit point: the file appearing means the save is decided.
    private static FileSystemWatcher CancelWhenAManifestAppears(string root, out CancellationTokenSource cancellation)
    {
        var pending = Path.Combine(root, "_transactions", "pending");
        Directory.CreateDirectory(pending);
        var source = new CancellationTokenSource();
        var watcher = new FileSystemWatcher(pending, "*.json") { EnableRaisingEvents = false };
        watcher.Created += (_, _) => source.Cancel();
        watcher.Renamed += (_, _) => source.Cancel();
        watcher.EnableRaisingEvents = true;
        cancellation = source;
        return watcher;
    }

    private static string[] PendingManifests(string root)
    {
        var pending = Path.Combine(root, "_transactions", "pending");
        return Directory.Exists(pending) ? Directory.GetFiles(pending, "*.json") : [];
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-cancel-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static CancelContext NewContext(string root)
    {
        var builder = new DbContextOptionsBuilder<CancelContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new CancelContext(builder.Options);
    }

    private sealed class CancelContext(DbContextOptions<CancelContext> options) : DbContext(options)
    {
        public DbSet<CancelAccount> Accounts => Set<CancelAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CancelAccount>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
            });
        }
    }

    private sealed class CancelAccount
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }
}
