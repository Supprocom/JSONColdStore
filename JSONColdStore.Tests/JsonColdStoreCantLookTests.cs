using System.Diagnostics;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// "I can't look at it" is not "it isn't there". File.Exists and Directory.Exists say no when a path can't be looked at
/// (no permission, disk error), and a link check that answers "link" on any error skipped what it couldn't see. A write after
/// that lost data: a save that never reached its record, an index rebuilt from nothing, a count of 0. Each test takes away
/// the permission to look at one thing, as a normal user with chmod, and asks every operation: it answers right or it throws
/// an error that names the store, and a store that threw is byte for byte as it was. Never "no rows", null, false or "saved".
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class JsonColdStoreCantLookTests
{
    public static readonly string[] Scenarios =
    [
        "entities-no-x", "records-no-x-no-r", "indexes-no-x", "entity-folder-no-x", "records-listable-not-lookable",
        "pending-no-x", "commits-no-r", "store-folder-no-x", "store-folder-no-r", "parent-folder-no-x",
        "store-file-no-r", "model-file-no-r", "one-record-no-r", "control",
    ];

    public static readonly string[] Operations =
        ["query", "find", "count", "any", "add", "update", "remove", "verify", "ensure", "canconnect"];

    // xunit runs the tests of one class one after another, so the scenarios are shared out among four classes.
    public static IEnumerable<object[]> Cells(int part) =>
        from scenario in Scenarios.Where((_, index) => index % 4 == part)
        from operation in Operations
        select new object[] { scenario, operation };

    [Theory]
    [MemberData(nameof(Cells), 0)]
    public Task AnOperationAnswersRightOrThrowsAndNeverAnswersNoWhenAPathCantBeLookedAt(string scenario, string operation) =>
        CheckCell(scenario, operation);

    public sealed class Part2
    {
        [Theory]
        [MemberData(nameof(Cells), 1, MemberType = typeof(JsonColdStoreCantLookTests))]
        public Task AnOperationAnswersRightOrThrowsAndNeverAnswersNoWhenAPathCantBeLookedAt(string scenario, string operation) =>
            CheckCell(scenario, operation);
    }

    public sealed class Part3
    {
        [Theory]
        [MemberData(nameof(Cells), 2, MemberType = typeof(JsonColdStoreCantLookTests))]
        public Task AnOperationAnswersRightOrThrowsAndNeverAnswersNoWhenAPathCantBeLookedAt(string scenario, string operation) =>
            CheckCell(scenario, operation);
    }

    public sealed class Part4
    {
        [Theory]
        [MemberData(nameof(Cells), 3, MemberType = typeof(JsonColdStoreCantLookTests))]
        public Task AnOperationAnswersRightOrThrowsAndNeverAnswersNoWhenAPathCantBeLookedAt(string scenario, string operation) =>
            CheckCell(scenario, operation);
    }

    private static async Task CheckCell(string scenario, string operation)
    {
        if (!CanChmod())
            return;

        var parent = NewParent();
        var root = Path.Combine(parent, "store");
        var baseline = Path.Combine(NewParent(), "base");
        Seed(baseline);
        CopyTree(baseline, root);
        var before = Fingerprint(root);
        var restore = Block(scenario, parent, root);
        string? answer = null;
        Exception? error = null;
        try
        {
            answer = await Run(root, operation);
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
            restore();
        }

        var after = Fingerprint(root);
        if (operation == "canconnect")
        {
            // A health check: an answer, never an exception. EnsureCreated is what refuses to build a new store.
            Assert.True(error is null, $"{scenario}: CanConnect threw {error}");
            Assert.True(before == after, $"{scenario}: CanConnect changed the store.");
            return;
        }

        if (error is not null)
        {
            Assert.True(
                error.ToString().Contains(Path.GetFileName(parent), StringComparison.Ordinal),
                $"{scenario}/{operation}: the error doesn't name the store: {error.Message}");
            Assert.True(before == after, $"{scenario}/{operation}: threw, but the store was changed.");
            return;
        }

        if (scenario == "control")
        {
            if (operation is "add" or "update" or "remove")
                Assert.Equal(WrittenExpected(operation), await Truth(root));
            else
                Assert.Equal(Expected(operation), answer);

            return;
        }

        switch (operation)
        {
            case "query" or "find" or "count" or "any" or "verify":
                Assert.Equal(Expected(operation), answer);
                Assert.True(before == after, $"{scenario}/{operation}: a read changed the store.");
                break;
            case "ensure":
                Assert.True(before == after, $"{scenario}/{operation}: EnsureCreated changed a store that is there.");
                break;
            default:
                // A write that returned must have counted: the store is whole and holds the change.
                Assert.Equal(WrittenExpected(operation), await Truth(root));
                break;
        }
    }

    [Fact]
    public async Task WhenTheStoreFolderCantBeLookedAtCanConnectIsFalseAndEnsureCreatedThrowsAndWritesNothing()
    {
        if (!CanChmod())
            return;

        var parent = NewParent();
        var root = Path.Combine(parent, "store");
        var baseline = Path.Combine(NewParent(), "base");
        Seed(baseline);
        CopyTree(baseline, root);
        var before = Fingerprint(root);
        var restore = Block("store-folder-no-x", parent, root);
        try
        {
            Assert.Equal("False", await Run(root, "canconnect"));
            var error = await Assert.ThrowsAnyAsync<Exception>(() => Run(root, "ensure"));
            Assert.Contains(Path.GetFileName(parent), error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            restore();
        }

        Assert.Equal(before, Fingerprint(root));
        Assert.Equal(["store"], Directory.EnumerateFileSystemEntries(parent).Select(entry => Path.GetFileName(entry)!).ToArray());
    }

    [Fact]
    public async Task AKeyThatIsTooLongForAFileNameIsNotFoundAndFiltersFindNothingInsteadOfAnError()
    {
        var root = Path.Combine(NewParent(), "store");
        Seed(root);
        var longKey = new string('k', 5000);
        await using var db = new CantLookContext(root);

        Assert.Null(await db.Items.FindAsync(longKey));
        Assert.Empty(await db.Items.Where(item => item.Id == longKey).ToListAsync());
        Assert.Empty(await db.Items.Where(item => item.Tag == longKey).ToListAsync());
    }

    [Fact]
    public void ALookAtAPathThatIsNotThereIsFalseAndAnythingElseIsAnErrorThatNamesThePath()
    {
        if (!CanChmod())
            return;

        var parent = NewParent();
        var file = Path.Combine(parent, "inner", "file.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}");
        Assert.True(JsonColdStoreFileSystem.FileExists(file));
        Assert.False(JsonColdStoreFileSystem.DirectoryExists(file));
        Assert.True(JsonColdStoreFileSystem.DirectoryExists(Path.GetDirectoryName(file)!));
        Assert.False(JsonColdStoreFileSystem.FileExists(Path.Combine(parent, "nothing", "file.json")));
        Assert.False(JsonColdStoreFileSystem.IsReparsePoint(Path.Combine(parent, "nothing")));

        var inner = Path.GetDirectoryName(file)!;
        File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var exists = Assert.Throws<IOException>(() => JsonColdStoreFileSystem.FileExists(file));
            Assert.Contains(file, exists.Message, StringComparison.Ordinal);
            Assert.Throws<IOException>(() => JsonColdStoreFileSystem.IsReparsePoint(file));
            Assert.Throws<IOException>(() => JsonColdStoreFileSystem.DirectoryExists(file));
            Assert.True(JsonColdStoreFileSystem.IsReparsePointOrUnreadable(file));
        }
        finally
        {
            File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task TheWalkerThrowsOnAFolderItCantLookAtInsteadOfSkippingIt()
    {
        if (!CanChmod())
            return;

        var parent = NewParent();
        Directory.CreateDirectory(Path.Combine(parent, "a", "b"));
        File.WriteAllText(Path.Combine(parent, "a", "b", "x.json"), "{}");
        File.SetUnixFileMode(Path.Combine(parent, "a"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            Assert.ThrowsAny<IOException>(() => JsonColdStoreDirectoryWalker.EnumerateFiles(parent).ToList());
        }
        finally
        {
            File.SetUnixFileMode(Path.Combine(parent, "a"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Single(JsonColdStoreDirectoryWalker.EnumerateFiles(parent));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AStagedFileThatIsReallyMissingIsFineWhenItsTargetIsThere()
    {
        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var target = new[] { "entities", "n_a", "records", "r1.json" };
        var staged = new[] { "_transactions", "staged", "j1", "0.json" };
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, target, "{\"v\":1}"u8.ToArray(), fsync: false);
        var journal = new JsonColdStoreJournal(options, protectManifests: false);
        var manifest = new JsonColdStoreJournalManifest(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            [new JsonColdStoreJournalOperation("publish", target, staged)]);

        await journal.ReplayAsync(manifest);

        Assert.Equal("{\"v\":1}", await File.ReadAllTextAsync(Path.Combine([root, .. target])));
    }

    [Fact]
    public async Task AStagedFileAndItsTargetBothMissingMeansTheContentOfTheSaveIsGoneAndTheReplayThrows()
    {
        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var journal = new JsonColdStoreJournal(options, protectManifests: false);
        var manifest = new JsonColdStoreJournalManifest(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            [new JsonColdStoreJournalOperation(
                "publish",
                ["entities", "n_a", "records", "r1.json"],
                ["_transactions", "staged", "j1", "0.json"])]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => journal.ReplayAsync(manifest));

        Assert.Contains("both missing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecoveredManifestWhoseStagedFileAndTargetAreBothMissingIsSetAsideAndTheOpeningThrowsOnce()
    {
        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var manifest = new JsonColdStoreJournalManifest(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            [new JsonColdStoreJournalOperation(
                "publish",
                ["entities", "n_a", "records", "r1.json"],
                ["_transactions", "staged", "j1", "0.json"])]);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.JournalId),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }),
            fsync: false);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        });

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "failed")));
        await using var again = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    [Fact]
    public async Task AnOldFormatManifestWhoseStagedFolderCantBeLookedAtStaysAndThrowsInsteadOfBeingDroppedAsDone()
    {
        if (!CanChmod())
            return;

        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Old", "1", envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, targetSegments, "{\"v\":1}"u8.ToArray(), fsync: false);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(targetSegments, payloadLength: 9, envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, manifest.StagedPathSegments!, "{\"v\":2}\n"u8.ToArray(), fsync: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }),
            fsync: false);
        var staged = Path.Combine(root, "_transactions", "staged");
        File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
            });
        }
        finally
        {
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Single(Directory.GetFiles(staged));
        await using var finished = await JsonColdStoreDatabaseSession.OpenAsync(options);
        Assert.Equal("{\"v\":2}\n", await File.ReadAllTextAsync(Path.Combine([root, .. targetSegments])));
    }

    [Fact]
    public async Task ACommitCounterThatKeepsFailingToBeReadIsAnErrorNotAWaitForEver()
    {
        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build() with
        {
            WriterLockTimeout = TimeSpan.FromSeconds(2),
        };
        Directory.CreateDirectory(Path.Combine(root, "_transactions"));
        var counter = Path.Combine(root, "_transactions", "commits.json");
        await File.WriteAllTextAsync(counter, "{\"commits\":3}");
        using var held = new FileStream(counter, FileMode.Open, FileAccess.Read, FileShare.None);
        var stopwatch = Stopwatch.StartNew();

        Assert.ThrowsAny<IOException>(() => JsonColdStoreCommitSequence.ReadCount(options));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task ACounterThatCantBeLookedAtFor200MsAndThenCanGivesTheRightAnswer()
    {
        if (!CanChmod())
            return;

        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build() with
        {
            WriterLockTimeout = TimeSpan.FromSeconds(10),
        };
        var directory = Path.Combine(root, "_transactions");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "commits.json"), "{\"commits\":7}");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var restore = Task.Run(async () =>
        {
            await Task.Delay(200);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        });
        var stopwatch = Stopwatch.StartNew();

        var count = JsonColdStoreCommitSequence.ReadCount(options);
        await restore;

        Assert.Equal(7, count);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(150), $"answered after {stopwatch.Elapsed}");
    }

    [Fact]
    public void ACounterThatNeverCanBeLookedAtIsAnErrorWithItsPathAfterTheTimeout()
    {
        if (!CanChmod())
            return;

        var root = NewParent();
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build() with
        {
            WriterLockTimeout = TimeSpan.FromSeconds(1),
        };
        var directory = Path.Combine(root, "_transactions");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "commits.json"), "{\"commits\":7}");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var error = Assert.ThrowsAny<Exception>(() => JsonColdStoreCommitSequence.ReadCount(options));

            Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(900), $"threw after {stopwatch.Elapsed}");
            Assert.Contains("commits.json", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string Expected(string operation) => operation switch
    {
        "query" => "4 rows",
        "find" => "found",
        "count" => "12",
        "any" => "True",
        "verify" => "verified 12",
        "ensure" => "returned",
        "canconnect" => "True",
        _ => "?",
    };

    private static string WrittenExpected(string operation) => operation switch
    {
        "add" => "count=13 idxT1=5 verify=ok i4=x4 newx=present",
        "update" => "count=12 idxT1=4 verify=ok i4=UPD newx=absent",
        "remove" => "count=11 idxT1=3 verify=ok i4=gone newx=absent",
        _ => "?",
    };

    private static async Task<string> Run(string root, string operation)
    {
        await using var db = new CantLookContext(root);
        switch (operation)
        {
            case "query": return (await db.Items.Where(x => x.Tag == "t1").ToListAsync()).Count + " rows";
            case "find": return (await db.Items.FindAsync("i4")) is null ? "null" : "found";
            case "count": return (await db.Items.CountAsync()).ToString();
            case "any": return (await db.Items.AnyAsync(x => x.Tag == "t1")).ToString();
            case "add":
                db.Items.Add(new CantLookItem { Id = "newx", Tag = "t1", Text = "n" });
                await db.SaveChangesAsync();
                return "saved";
            case "update":
            {
                var item = await db.Items.FindAsync("i4") ?? throw new InvalidOperationException("i4 null");
                item.Text = "UPD";
                await db.SaveChangesAsync();
                return "saved";
            }

            case "remove":
            {
                var item = await db.Items.FindAsync("i4") ?? throw new InvalidOperationException("i4 null");
                db.Items.Remove(item);
                await db.SaveChangesAsync();
                return "saved";
            }

            case "verify": return "verified " + (await db.Database.VerifyJsonColdStoreAsync()).VerifiedRecords;
            case "ensure":
                _ = await db.Database.EnsureCreatedAsync();
                return "returned";
            case "canconnect": return (await db.Database.CanConnectAsync()).ToString();
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task<string> Truth(string root)
    {
        await using var db = new CantLookContext(root);
        var count = await db.Items.CountAsync();
        var index = (await db.Database.ReadJsonColdStoreIndexAsync<CantLookItem>("Tag", "t1")).Count;
        string verify;
        try
        {
            await db.Database.VerifyJsonColdStoreAsync();
            verify = "ok";
        }
        catch (Exception exception)
        {
            verify = "EXC " + exception.GetType().Name;
        }

        var i4 = (await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "i4"))?.Text ?? "gone";
        var added = await db.Items.AsNoTracking().AnyAsync(x => x.Id == "newx") ? "present" : "absent";
        return $"count={count} idxT1={index} verify={verify} i4={i4} newx={added}";
    }

    private static Action Block(string scenario, string parent, string root)
    {
        var records = Path.Combine(root, "entities", Entity(root), "records");
        (string path, UnixFileMode mode)? change = scenario switch
        {
            "entities-no-x" => (Path.Combine(root, "entities"), RW),
            "records-no-x-no-r" => (records, 0),
            "indexes-no-x" => (Path.Combine(root, "entities", Entity(root), "indexes"), RW),
            "entity-folder-no-x" => (Path.Combine(root, "entities", Entity(root)), RW),
            "records-listable-not-lookable" => (records, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead),
            "pending-no-x" => (Path.Combine(root, "_transactions", "pending"), RW),
            "commits-no-r" => (Path.Combine(root, "_transactions", "commits.json"), 0),
            "store-folder-no-x" => (root, RW),
            "store-folder-no-r" => (root, UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            "parent-folder-no-x" => (parent, RW),
            "store-file-no-r" => (Path.Combine(root, "_store.json"), 0),
            "model-file-no-r" => (Path.Combine(root, "_model.json"), 0),
            "one-record-no-r" => (Path.Combine(records, "i4.json"), 0),
            _ => null,
        };
        if (change is null)
            return () => { };

        File.SetUnixFileMode(change.Value.path, change.Value.mode);
        return () => RestoreAll(parent);
    }

    private const UnixFileMode RW = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static string Entity(string root) =>
        Path.GetFileName(Directory.EnumerateDirectories(Path.Combine(root, "entities")).Single());

    private static void RestoreAll(string directory)
    {
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (Directory.Exists(entry))
                RestoreAll(entry);
            else
                File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string Fingerprint(string root)
    {
        var parts = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}_locks{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(root, file) + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))[..8]);
        return string.Join(';', parts);
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.EnumerateDirectories(from))
            CopyTree(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private static void Seed(string root)
    {
        using var db = new CantLookContext(root);
        db.Database.EnsureCreated();
        for (var i = 0; i < 12; i++)
            db.Items.Add(new CantLookItem { Id = "i" + i, Tag = "t" + (i % 3), Text = "x" + i });
        db.SaveChanges();
    }

    private static string NewParent()
    {
        var path = Path.Combine(Path.GetTempPath(), "jsoncoldstore-cant-look-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static bool CanChmod() => !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

    private sealed class CantLookItem
    {
        public string Id { get; set; } = "";

        public string Tag { get; set; } = "";

        public string Text { get; set; } = "";
    }

    private sealed class CantLookContext(string root) : DbContext
    {
        public DbSet<CantLookItem> Items => Set<CantLookItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<CantLookItem>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.HasIndex(item => item.Tag);
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                root,
                // Nobody else holds the lock here: what can't be looked at is waited for only shortly.
                store => store
                    .UseFsyncOnWrite(false)
                    .UseWriterLockTimeout(TimeSpan.FromSeconds(1))
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
    }
}
