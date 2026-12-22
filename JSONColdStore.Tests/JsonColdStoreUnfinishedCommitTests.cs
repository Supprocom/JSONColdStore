using System.Security.Cryptography;
using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>
/// A commit whose files can't be put in place: a user's save counts and warns, and the next access finishes
/// it; an operation that is not a user's save (a rebuild, a repair, the encryption conversion) throws, because
/// its result would claim something that isn't so. The files are blocked by taking away write access to a folder.
/// </summary>
[Collection("standard error")]
public sealed class JsonColdStoreUnfinishedCommitTests
{
    private const int SaveNotFinishedEventId = 63012;

    [Fact]
    public async Task ARebuildOfOneEntityThrowsWhenItsIndexFilesCantBePutInPlace()
    {
        var root = Seed();
        using var blocker = new FolderBlocker(IndexesDirectory(root));
        await using var context = new UnfinishedContext(root);
        blocker.Block();

        await Assert.ThrowsAnyAsync<Exception>(() => context.Database.RebuildJsonColdStoreIndexesAsync<Thing>());
    }

    [Fact]
    public async Task ARebuildOfEveryEntityThrowsWhenItsIndexFilesCantBePutInPlace()
    {
        var root = Seed();
        using var blocker = new FolderBlocker(IndexesDirectory(root));
        await using var context = new UnfinishedContext(root);
        blocker.Block();

        await Assert.ThrowsAnyAsync<Exception>(() => context.Database.RebuildJsonColdStoreIndexesAsync());
    }

    [Fact]
    public async Task ARepairThrowsWhenItsRebuiltIndexFilesCantBePutInPlace()
    {
        var root = Seed();
        using var blocker = new FolderBlocker(IndexesDirectory(root));
        await using var context = new UnfinishedContext(root);
        blocker.Block();

        await Assert.ThrowsAnyAsync<Exception>(() => context.Database.RepairJsonColdStoreAsync());
    }

    [Fact]
    public async Task TheEncryptionConversionThrowsAndStaysPendingWhenARecordCantBePutInPlaceThenFinishesOnceItCan()
    {
        var root = Seed();
        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        using var blocker = new FolderBlocker(RecordsDirectory(root));
        blocker.Block();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var context = new UnfinishedContext(root, key);
            context.Things.Add(new Thing { Id = 99, Name = "n99" });
            await context.SaveChangesAsync();
        });

        blocker.Dispose();
        await using (var context = new UnfinishedContext(root, key))
        {
            var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();
            Assert.True(diagnostics.EncryptionPending);
        }

        await using (var context = new UnfinishedContext(root, key))
        {
            context.Things.Add(new Thing { Id = 100, Name = "n100" });
            await context.SaveChangesAsync();
            var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();
            Assert.False(diagnostics.EncryptionPending);
        }
    }

    [Fact]
    public async Task AUsersSaveStillCountsAndWarnsWhenItsFilesCantBePutInPlace()
    {
        var root = Seed();
        var logged = new List<EventData>();
        using var blocker = new FolderBlocker(RecordsDirectory(root));
        await using (var context = new UnfinishedContext(root, log: logged.Add))
        {
            context.Things.Single(t => t.Id == 1).Name = "after";
            blocker.Block();
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        blocker.Dispose();
        var warning = Assert.Single(logged, data => data.EventId.Id == SaveNotFinishedEventId);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
    }

    [Fact]
    public async Task EnsureCreatedWarnsAndDoesNotThrowWhenAnImportedRecordCantBePutInPlace()
    {
        var root = Seed();
        Directory.CreateDirectory(Path.Combine(root, "Thing"));
        File.WriteAllText(Path.Combine(root, "Thing", "50.json"), "{\"Id\":50,\"Name\":\"legacy\"}");
        var logged = new List<EventData>();
        using var blocker = new FolderBlocker(RecordsDirectory(root), holdHashes: true);
        await using (var context = new UnfinishedContext(root, log: logged.Add))
        {
            blocker.Block();
            await context.Database.EnsureCreatedAsync();
        }

        blocker.Dispose();
        var warning = Assert.Single(logged, data => data.EventId.Id == SaveNotFinishedEventId);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
    }

    private static string Seed()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-unfinished-tests", Guid.NewGuid().ToString("N"));
        using var context = new UnfinishedContext(root);
        context.Database.EnsureCreated();
        context.Things.AddRange(new Thing { Id = 1, Name = "n1" }, new Thing { Id = 2, Name = "n2" });
        context.SaveChanges();
        return root;
    }

    private static string RecordsDirectory(string root) =>
        Directory.EnumerateDirectories(root, "records", SearchOption.AllDirectories).First();

    private static string IndexesDirectory(string root) =>
        Directory.EnumerateDirectories(root, "indexes", SearchOption.AllDirectories).First();

    private sealed class FolderBlocker(string directory, bool holdHashes = false) : IDisposable
    {
        private FileStream? _handle;
        private bool _blocked;

        internal void Block()
        {
            if (OperatingSystem.IsWindows())
            {
                // A file that is open can't be replaced: hold the one the commit has to replace.
                var held = Path.Combine(directory, "_model.json");
                // An imported record adds a new file; what the commit replaces is the hash document beside the records.
                if (holdHashes)
                    held = Path.Combine(Path.GetDirectoryName(directory)!, "hashes.json");
                if (!File.Exists(held))
                    held = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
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

    private sealed class UnfinishedContext(
        string root,
        JsonColdStoreEncryptionKey? key = null,
        Action<EventData>? log = null) : DbContext
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.UseJsonColdStoreDatabase(root, store =>
            {
                store.UseFsyncOnWrite(false).UseReadRetry(0, TimeSpan.Zero).UseTransactionReplay(0);
                if (key is not null)
                    store.UseEncryptionKey(key);
            });
            if (log is not null)
                options.LogTo((id, level) => level >= LogLevel.Warning, log);
            options.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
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
