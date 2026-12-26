using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>
/// An app that makes warnings throw (ConfigureWarnings Default or per event) must not get an exception for a
/// save that counted. The message that is reported after the commit is then written to standard error like one
/// nobody hears; the files are put in place by the next access.
/// </summary>
[Collection("standard error")]
public sealed class JsonColdStoreThrowWarningTests
{
    private const int SaveNotFinishedEventId = 63012;

    [Theory]
    [InlineData("SaveChanges", "default")]
    [InlineData("ExecuteUpdate", "default")]
    [InlineData("Transaction", "default")]
    [InlineData("EnsureCreated", "default")]
    [InlineData("SaveChanges", "event")]
    [InlineData("ExecuteUpdate", "event")]
    [InlineData("Transaction", "event")]
    [InlineData("EnsureCreated", "event")]
    public async Task AWarningAfterTheCommitNeverThrowsWhateverTheAppSetsAndTheNextReadIsRight(string path, string throwBy)
    {
        var root = Seed();
        Directory.CreateDirectory(Path.Combine(root, "Thing"));
        File.WriteAllText(Path.Combine(root, "Thing", "50.json"), "{\"Id\":50,\"Name\":\"legacy\"}");
        // Windows: the file held open has to be one that the step replaces. The import adds a record and leaves the
        // stored ones alone, but it writes the index on Name anew.
        using var blocker = new FolderBlocker(
            RecordsDirectory(root),
            path == "EnsureCreated" ? IndexesDirectory(root) : RecordsDirectory(root));
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            await using var context = new ThrowContext(root, throwBy);
            if (path == "SaveChanges")
            {
                context.Things.Single(t => t.Id == 1).Name = "after";
                blocker.Block();
                Assert.Equal(1, await context.SaveChangesAsync());
            }
            else if (path == "ExecuteUpdate")
            {
                blocker.Block();
                await context.Things.Where(t => t.Id == 1).ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Name, "after"));
            }
            else if (path == "Transaction")
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                context.Things.Single(t => t.Id == 1).Name = "after";
                await context.SaveChangesAsync();
                blocker.Block();
                await transaction.CommitAsync();
            }
            else
            {
                blocker.Block();
                await context.Database.EnsureCreatedAsync();
            }
        }
        finally
        {
            Console.SetError(original);
        }

        blocker.Dispose();
        Assert.Contains("SaveNotFinished", captured.ToString(), StringComparison.Ordinal);
        await using var reader = new ThrowContext(root, "none");
        if (path == "EnsureCreated")
            Assert.Equal("legacy", reader.Things.AsNoTracking().Single(t => t.Id == 50).Name);
        else
            Assert.Equal("after", reader.Things.AsNoTracking().Single(t => t.Id == 1).Name);
    }

    private static string Seed()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-throwwarning-tests", Guid.NewGuid().ToString("N"));
        using var context = new ThrowContext(root, "none");
        context.Database.EnsureCreated();
        context.Things.AddRange(new Thing { Id = 1, Name = "n1" }, new Thing { Id = 2, Name = "n2" });
        context.SaveChanges();
        return root;
    }

    private static string RecordsDirectory(string root) =>
        Directory.EnumerateDirectories(root, "records", SearchOption.AllDirectories).First();

    private static string IndexesDirectory(string root) =>
        Path.Combine(Path.GetDirectoryName(RecordsDirectory(root))!, "indexes");

    private sealed class FolderBlocker(string directory, string heldOnWindows) : IDisposable
    {
        private FileStream? _handle;
        private bool _blocked;

        internal void Block()
        {
            if (OperatingSystem.IsWindows())
            {
                var held = Directory.EnumerateFiles(heldOnWindows, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
                _handle = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            else
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            _blocked = true;
        }

        public void Dispose()
        {
            if (!_blocked)
                return;

            _handle?.Dispose();
            _handle = null;
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            _blocked = false;
        }
    }

    private sealed class ThrowContext(string root, string throwBy) : DbContext
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.UseJsonColdStoreDatabase(root, store =>
                store.UseFsyncOnWrite(false).UseReadRetry(0, TimeSpan.Zero).UseTransactionReplay(0));
            options.ConfigureWarnings(warnings =>
            {
                warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning);
                if (throwBy == "default")
                    warnings.Default(WarningBehavior.Throw);
                else if (throwBy == "event")
                    warnings.Throw(new EventId(SaveNotFinishedEventId));
            });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Thing>(entity =>
            {
                entity.Property(t => t.Id).ValueGeneratedNever();
                entity.HasIndex(t => t.Name);
            });
        }
    }

    private sealed class Thing
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}
