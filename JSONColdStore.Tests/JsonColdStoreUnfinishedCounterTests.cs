using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A number for a generated key is a commit of its own inside an open transaction. When that one counted but isn't
// in place yet, the transaction's own commit must wait for it.
public sealed class JsonColdStoreUnfinishedCounterTests
{
    [Fact]
    public async Task ATransactionIsNotCommittedOverACounterThatIsStillUnfinished()
    {
        // The superuser may write everywhere.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        await using (var first = new Db(root))
        {
            first.Add(new Named { Id = "before" });
            first.Add(new Numbered { Text = "one" });
            await first.SaveChangesAsync();
        }

        await using (var context = new Db(root))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Add(new Named { Id = "in the transaction" });
            await context.SaveChangesAsync();

            // Files directly in the store folder, as _heads.json, can't be replaced; those below it can.
            var mode = File.GetUnixFileMode(root);
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                context.Add(new Numbered { Text = "two" });
                await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            }
            finally
            {
                File.SetUnixFileMode(root, mode);
            }

            Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
            var exception = await Assert.ThrowsAnyAsync<IOException>(() => transaction.CommitAsync());
            Assert.Contains("This save was not made", exception.Message);
        }

        await using (var context = new Db(root))
        {
            Assert.Equal("before", Assert.Single(await context.Set<Named>().ToListAsync()).Id);
            context.Add(new Named { Id = "after" });
            context.Add(new Numbered { Text = "three" });
            await context.SaveChangesAsync();
        }

        await using var reader = new Db(root);
        Assert.Equal(2, await reader.Set<Named>().CountAsync());
        Assert.Equal(["one", "three"], (await reader.Set<Numbered>().OrderBy(row => row.Id).ToListAsync()).Select(row => row.Text));
        await reader.Database.VerifyJsonColdStoreAsync();
    }

    private sealed class Db(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Named>();
            modelBuilder.Entity<Numbered>();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder => builder
                .UseFsyncOnWrite(false)
                .UseTransactionReplay(1)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)
                .UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32])));
    }

    private sealed class Named
    {
        public string Id { get; set; } = "";
    }

    private sealed class Numbered
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }
}
