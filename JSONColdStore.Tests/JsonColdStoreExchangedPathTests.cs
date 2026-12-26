using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// While the store works, a file, its folder or a folder above it is exchanged for a link to a place outside, which
/// holds a store with the same names. Each test does this once at every point where a folder is open and the file in
/// it is not yet. Nothing outside is read, written, created, moved or deleted.
/// </summary>
public sealed class JsonColdStoreExchangedPathTests : IDisposable
{
    private const string Inside = "text-of-the-store";
    private const string Outside = "text-from-elsewhere";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "exchanged-" + Guid.NewGuid().ToString("N"));

    public enum Operation
    {
        Read,
        Save,
        Remove,
        FinishASave,
        Quarantine,
        Snapshot,
        WriterLock,
        EnsureDeleted,
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    // xunit runs the tests of one class one after another, so the operations are shared out among four classes.
    [Theory]
    [InlineData(Operation.Read)]
    [InlineData(Operation.Quarantine)]
    [InlineData(Operation.WriterLock)]
    public Task ALinkPutInTheWayLeadsNowhere(Operation operation) => CheckAsync(operation);

    public sealed class Part2
    {
        [Theory]
        [InlineData(Operation.Save)]
        public Task ALinkPutInTheWayLeadsNowhere(Operation operation) => CheckAloneAsync(operation);
    }

    public sealed class Part3
    {
        [Theory]
        [InlineData(Operation.Remove)]
        [InlineData(Operation.EnsureDeleted)]
        public Task ALinkPutInTheWayLeadsNowhere(Operation operation) => CheckAloneAsync(operation);
    }

    public sealed class Part4
    {
        [Theory]
        [InlineData(Operation.FinishASave)]
        [InlineData(Operation.Snapshot)]
        public Task ALinkPutInTheWayLeadsNowhere(Operation operation) => CheckAloneAsync(operation);
    }

    private static async Task CheckAloneAsync(Operation operation)
    {
        using var tests = new JsonColdStoreExchangedPathTests();
        await tests.CheckAsync(operation);
    }

    private async Task CheckAsync(Operation operation)
    {
        var template = await PrepareAsync(operation);

        // Undisturbed first, to know the points; it has to work, or the rest shows nothing.
        var points = new List<string>();
        var undisturbed = NewPlace(template);
        await RunAsync(operation, undisturbed.Store, path => points.Add(Path.GetRelativePath(undisturbed.Store, path)));
        Assert.NotEmpty(points);

        var exchanges = 0;
        for (var point = 0; point < points.Count; point++)
        {
            // The file or folder itself, then each folder above it up to the store's own.
            var levels = points[point] == "." ? 1 : points[point].Split(Path.DirectorySeparatorChar).Length + 1;
            for (var level = 0; level < levels; level++)
            {
                var place = NewPlace(template);
                var seen = 0;
                string? exchanged = null;
                string[] before = [];
                var failure = await Record.ExceptionAsync(() => RunAsync(operation, place.Store, path =>
                {
                    if (seen++ != point || Above(path, level) is not { } part || !IsIn(place.Store, part))
                        return;

                    Exchange(place, part);
                    before = Look(place.Outside);
                    exchanged = part;
                }));
                if (exchanged is not null)
                {
                    exchanges++;
                    var what = $"{operation}, point {point}, '{Path.GetRelativePath(place.Store, exchanged)}'";
                    Assert.True(
                        failure is null or IOException or UnauthorizedAccessException or InvalidDataException
                            or InvalidOperationException or DbUpdateException,
                        $"{what}: {failure}");
                    Assert.True(before.SequenceEqual(Look(place.Outside)), $"{what}: something outside was changed");
                    AssertHoldsNothingFromOutside(place.Store, what);
                    AssertHoldsNothingFromOutside(place.Away, what);
                }

                Directory.Delete(Path.GetDirectoryName(place.Store)!, recursive: true);
            }
        }

        Assert.True(exchanges >= points.Count, $"{exchanges} exchanges at {points.Count} points");
    }

    [Fact]
    public async Task ANamedPipeInPlaceOfARecordDoesNotBlock()
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = Path.Combine(_directory, "store");
        await SaveAsync(store, 1, Inside);
        var record = RecordFile(store);
        File.Delete(record);
        using (var process = Process.Start("mkfifo", [record]))
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var read = Task.Run(async () =>
        {
            await using var context = new ItemContext(store);
            return await context.Items.AsNoTracking().SingleAsync(item => item.Id == 1);
        });

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => read.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task TheWriterLockAndAFileOpenedWithoutSharingExcludeEachOther()
    {
        var store = Path.Combine(_directory, "store");
        var options = OptionsFor(store);
        var file = Path.Combine(
            store, JsonColdStoreDatabaseLock.LockDirectoryName, JsonColdStoreDatabaseLock.WriterLockFileName);

        using (await JsonColdStoreDatabaseLock.AcquireAsync(options))
            Assert.Throws<IOException>(() => OpenAlone().Dispose());

        using (OpenAlone())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => JsonColdStoreDatabaseLock.AcquireAsync(options));
        }

        using var again = await JsonColdStoreDatabaseLock.AcquireAsync(options);

        FileStream OpenAlone() => new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task SnapshotsBehindALinkAreNotConverted()
    {
        var store = Path.Combine(_directory, "store");
        await SaveAsync(store, 1, Inside);
        await using (var context = new ItemContext(store))
            await context.Database.CreateJsonColdStoreSnapshotAsync();
        var outside = Path.Combine(_directory, "outside");
        var snapshots = Path.Combine(store, "_snapshots");
        Directory.Move(snapshots, outside);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            snapshots, outside, nameof(SnapshotsBehindALinkAreNotConverted));
        var before = Look(outside);

        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        await using (var context = new ItemContext(store, key))
        {
            context.Items.Add(new Item { Id = 2, Name = "second" });
            await context.SaveChangesAsync();
        }

        Assert.Equal(before, Look(outside));
    }

    // ----- the operations -----------------------------------------------------------------------

    private static async Task RunAsync(Operation operation, string store, Action<string> atEachPoint)
    {
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = atEachPoint;
        await using var context = new ItemContext(store);
        switch (operation)
        {
            case Operation.Read:
                AssertFromTheStore(await context.Items.AsNoTracking().ToListAsync());
                AssertFromTheStore(await context.Items.AsNoTracking().Where(item => item.Name == Outside).ToListAsync());
                if (await context.Items.FindAsync(1) is { } found)
                    AssertFromTheStore([found]);
                break;
            case Operation.Save:
                context.Items.Update(new Item { Id = 1, Name = Inside + " changed" });
                context.Items.Add(new Item { Id = 3, Name = Inside + " added" });
                await context.SaveChangesAsync();
                break;
            case Operation.Remove:
                context.Items.Remove(new Item { Id = 1, Name = Inside });
                await context.SaveChangesAsync();
                break;
            case Operation.FinishASave:
                AssertFromTheStore(await context.Items.AsNoTracking().ToListAsync());
                break;
            case Operation.Quarantine:
                await context.Database.RepairJsonColdStoreAsync();
                break;
            case Operation.Snapshot:
                await context.Database.CreateJsonColdStoreSnapshotAsync();
                break;
            case Operation.WriterLock:
                (await JsonColdStoreDatabaseLock.AcquireAsync(OptionsFor(store))).Dispose();
                break;
            case Operation.EnsureDeleted:
                await context.Database.EnsureDeletedAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static void AssertFromTheStore(IEnumerable<Item> items) =>
        Assert.DoesNotContain(items, item => item.Name.Contains(Outside, StringComparison.Ordinal));

    // Two stores with the same id and the same names: the one outside as it was before the texts were changed.
    private async Task<Place> PrepareAsync(Operation operation)
    {
        var store = Path.Combine(_directory, "template", "store");
        var outside = Path.Combine(_directory, "template", "outside");
        await SaveAsync(store, 1, Outside);
        await SaveAsync(store, 2, Outside + " 2");
        Copy(store, outside);
        await using (var context = new ItemContext(store))
        {
            context.Items.Update(new Item { Id = 1, Name = Inside });
            context.Items.Update(new Item { Id = 2, Name = Inside + " 2" });
            await context.SaveChangesAsync();
        }

        AssertHoldsNothingFromOutside(store, "the prepared store");
        if (operation == Operation.FinishASave)
            store = await StopInASaveAsync(store);
        else if (operation == Operation.Quarantine)
            await File.WriteAllTextAsync(RecordFile(store), "{ not a record");

        return new Place(store, outside, string.Empty);
    }

    // The store as it is when a save counts and has put none of its files in place.
    private async Task<string> StopInASaveAsync(string store)
    {
        var stopped = Path.Combine(_directory, "template", "stopped");
        var entities = Path.Combine(store, "entities") + Path.DirectorySeparatorChar;
        var pending = Path.Combine(store, "_transactions", "pending");
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = path =>
        {
            if (!Directory.Exists(stopped)
                && path.StartsWith(entities, StringComparison.Ordinal)
                && Directory.Exists(pending)
                && Directory.EnumerateFiles(pending, "*.json").Any())
            {
                Copy(store, stopped);
            }
        };
        await using var context = new ItemContext(store);
        context.Items.Update(new Item { Id = 1, Name = Inside + " changed" });
        await context.SaveChangesAsync();

        Assert.Single(Directory.GetFiles(Path.Combine(stopped, "_transactions", "pending"), "*.json"));
        return stopped;
    }

    // ----- the exchange -------------------------------------------------------------------------

    private sealed record Place(string Store, string Outside, string Away);

    private Place NewPlace(Place template)
    {
        var parent = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        var place = new Place(
            Path.Combine(parent, "store"),
            Path.Combine(parent, "outside"),
            Path.Combine(parent, "away"));
        Copy(template.Store, place.Store);
        Copy(template.Outside, place.Outside);
        Directory.CreateDirectory(place.Away);
        return place;
    }

    private static string? Above(string path, int level)
    {
        string? part = path;
        for (; level > 0; level--)
            part = Path.GetDirectoryName(part);
        return part;
    }

    private static bool IsIn(string store, string path) =>
        path == store || path.StartsWith(store + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // Moves the part away and puts a link under its name, which leads to the same name outside.
    private static void Exchange(Place place, string part)
    {
        var outside = part == place.Store
            ? place.Outside
            : Path.Combine(place.Outside, Path.GetRelativePath(place.Store, part));
        var away = Path.Combine(place.Away, "moved");
        if (Directory.Exists(part) || (!File.Exists(part) && Directory.Exists(outside)))
        {
            Directory.CreateDirectory(outside);
            if (Directory.Exists(part))
                Directory.Move(part, away);
            JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(part, outside, "an exchanged folder");
            return;
        }

        if (!File.Exists(outside))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
            File.WriteAllText(outside, Outside);
        }

        if (File.Exists(part))
            File.Move(part, away);
        JsonColdStoreReparsePointTestHelper.CreateRequiredFileLink(part, outside, "an exchanged file");
    }

    // Names, contents and times of all that is there.
    private static string[] Look(string directory) =>
    [
        .. Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => path + "|" + (Directory.Exists(path)
                ? "folder"
                : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
                    + "|" + File.GetLastWriteTimeUtc(path).Ticks)),
    ];

    private static void AssertHoldsNothingFromOutside(string directory, string what)
    {
        // Behind a link that is still there it is not the store's.
        if (!Directory.Exists(directory) || JsonColdStoreFileSystem.IsReparsePoint(directory))
            return;

        var text = Encoding.UTF8.GetBytes(Outside);
        var files = Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        });
        foreach (var file in files)
        {
            Assert.True(
                File.ReadAllBytes(file).AsSpan().IndexOf(text) < 0,
                $"{what}: '{file}' holds text from outside");
        }
    }

    // Without the lock folder: nobody holds the lock of a copy.
    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(from))
        {
            if (Path.GetFileName(folder) != JsonColdStoreDatabaseLock.LockDirectoryName)
                Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
        }
    }

    // ----- the store ----------------------------------------------------------------------------

    private static async Task SaveAsync(string store, int id, string name)
    {
        await using var context = new ItemContext(store);
        context.Items.Add(new Item { Id = id, Name = name });
        await context.SaveChangesAsync();
    }

    private static string RecordFile(string store) => Directory
        .EnumerateFiles(Path.Combine(store, "entities"), "*", SearchOption.AllDirectories)
        .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "records")
        .Order(StringComparer.Ordinal)
        .First();

    // What stays refused is not waited for long.
    private static JsonColdStoreOptionsBuilder Configure(JsonColdStoreOptionsBuilder builder) => builder
        .UseFsyncOnWrite(false)
        .UseWriterLockTimeout(TimeSpan.FromMilliseconds(50))
        .UseReadRetry(1, TimeSpan.FromMilliseconds(1))
        .UseFlushRetry(1, TimeSpan.FromMilliseconds(1))
        .UseEventLog(true, TimeSpan.FromDays(1));

    private static JsonColdStoreOptions OptionsFor(string store) =>
        Configure(new JsonColdStoreOptionsBuilder(store)).Build();

    private sealed class ItemContext(string store, JsonColdStoreEncryptionKey? key = null) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(store, builder =>
            {
                _ = Configure(builder);
                _ = builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    _ = builder.UseEncryptionKey(key);
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().HasIndex(item => item.Name);
        }
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}
