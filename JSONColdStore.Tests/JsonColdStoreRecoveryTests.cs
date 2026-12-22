using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>A save counts from the moment its manifest is in pending/. These tests keep it counted.</summary>
[Collection("standard error")]
public sealed class JsonColdStoreRecoveryTests
{
    private const int FailedSavesKeptEventId = 63011;

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public async Task AManifestThatCantBeReadStopsTheOpeningAndChangesNothing(int filesInPlace)
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var entry = await StageSaveAsync(options, context.Model);
        foreach (var operation in entry.Manifest.Operations.Take(filesInPlace))
            PutInPlace(root, operation);

        var orphan = Path.Combine(root, "_transactions", "staged", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(orphan);
        await File.WriteAllTextAsync(Path.Combine(orphan, "0.json"), "never counted");
        var before = Snapshot(root);

        var exception = await Assert.ThrowsAsync<IOException>(() => OpenAndDisposeAsync(options, hold: ManifestPath(root, entry.JournalId)));

        Assert.Contains("already counted", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(root));
        Assert.True(Directory.Exists(orphan));

        // Once the file can be read, the save is finished.
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        Assert.Equal(["1", "3"], RecordIds(root, "JournalAccount"));
        using var verify = NewContext(root);
        Assert.Equal("renamed", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("new", verify.Accounts.Single(a => a.Id == 3).Name);
        Assert.Equal("changed", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Theory]
    [InlineData("cut")]
    [InlineData("unknown-step")]
    public async Task ADamagedManifestIsSetAsideWithAllItsFilesThenTheStoreOpensAndWarns(string damage)
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        var oldBytes = await File.ReadAllBytesAsync(RecordPath(root, "JournalAccount", "1"));
        using var seedContext = NewContext(root);
        var entry = await StageSaveAsync(options, seedContext.Model);
        var staged = entry.Manifest.Operations.Where(o => o.Staged is not null).Select(o => o.Staged![^1]).Order().ToArray();
        Assert.True(staged.Length >= 4);
        await DamageManifestAsync(root, entry, damage);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Contains("1 save", exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        var id = entry.JournalId.ToString("N");
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        Assert.Equal(
            staged,
            Directory.GetFiles(Path.Combine(root, "_transactions", "failed", id)).Select(Path.GetFileName).Order().ToArray());
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "staged", id)));
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(RecordPath(root, "JournalAccount", "1")));

        // The next start works, warns that a folder of kept files is waiting, and counts it.
        var logged = new List<EventData>();
        using (var context = NewContext(root, logged.Add))
        {
            context.Accounts.Add(new JournalAccount { Id = 9, Name = "nine", Version = 1 });
            context.SaveChanges();
            Assert.Equal(1, (await context.Database.GetJsonColdStoreDiagnosticsAsync()).FailedManifestCount);
        }

        var warning = Assert.Single(logged, data => data.EventId.Id == FailedSavesKeptEventId);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Contains("failed", warning.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EveryManifestIsProcessedBeforeTheDamagedOneIsReported()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var good = await StageChangesAsync(options, context.Model, async store =>
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "good", Version = 5 }, typeof(JournalAccount)));
        var bad = await StageChangesAsync(options, context.Model, async store =>
            await store.WriteEntityAsync(new JournalNote { Id = 1, Text = "bad", Version = 5 }, typeof(JournalNote)));
        await DamageManifestAsync(root, bad, "cut");

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(Directory.Exists(Path.Combine(root, "_transactions", "failed", bad.JournalId.ToString("N"))));
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "failed", good.JournalId.ToString("N"))));
        using var verify = NewContext(root);
        Assert.Equal("good", verify.Accounts.Single(a => a.Id == 1).Name);
        Assert.Equal("one", verify.Notes.Single(n => n.Id == 1).Text);
    }

    [Fact]
    public async Task ASetAsideThatWasKilledAfterTheFirstMoveLosesNothingAndFinishes()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var context = NewContext(root);
        var entry = await StageSaveAsync(options, context.Model);
        await DamageManifestAsync(root, entry, "cut");
        var id = entry.JournalId.ToString("N");
        var failedDirectory = Path.Combine(root, "_transactions", "failed");
        Directory.CreateDirectory(failedDirectory);
        Directory.Move(Path.Combine(root, "_transactions", "staged", id), Path.Combine(failedDirectory, id));
        var kept = Directory.GetFiles(Path.Combine(failedDirectory, id)).Length;

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(File.Exists(Path.Combine(failedDirectory, id + ".json")));
        Assert.Equal(kept, Directory.GetFiles(Path.Combine(failedDirectory, id)).Length);
        Assert.True(kept >= 4);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    [Fact]
    public async Task ADamagedOldFormatManifestKeepsItsStagedFile()
    {
        var root = NewDirectory();
        var options = FastOptionsFor(root);
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Old", "1", envelope: false);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(targetSegments, payloadLength: 9, envelope: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, manifest.StagedPathSegments!, "{\"v\":2}\n"u8.ToArray(), fsync: false);
        var manifestPath = ManifestPath(root, manifest.ManifestId);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, "{ \"manifestId\": ");
        var id = manifest.ManifestId.ToString("N");

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Equal(
            "{\"v\":2}\n",
            await File.ReadAllTextAsync(Path.Combine(root, "_transactions", "failed", id, Path.GetFileName(manifest.StagedPathSegments![^1]))));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        Assert.False(File.Exists(manifestPath));
    }

    [Fact]
    public void ReplayAfterTheCommitPointWaitsAboutTwoSecondsByDefault()
    {
        var options = new JsonColdStoreOptionsBuilder(NewDirectory()).Build();

        Assert.Equal(40, options.TransactionReplay.MaxRetries);
        Assert.Equal(TimeSpan.FromMilliseconds(50), options.TransactionReplay.BaseDelay);
    }

    [Fact]
    public async Task AFileThatCantBeReplacedAfterTheCommitDoesNotFailTheSaveAndIsFinishedByTheNextAccess()
    {
        var root = NewDirectory();
        SeedStore(root);
        var logged = new List<EventData>();
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        try
        {
            using (var context = NewContext(root, logged.Add))
            {
                context.Accounts.Single(a => a.Id == 1).Name = "after";
                blocker.Block();
                Assert.Equal(1, context.SaveChanges());
            }
        }
        finally
        {
            blocker.Dispose();
        }

        var warning = Assert.Single(logged, data => data.EventId.Id == 63012);
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Equal("a", ReadAccountName(root, 1));

        // The next access finishes it; a query then sees the new value.
        using (var next = NewContext(root))
        {
            next.Accounts.Add(new JournalAccount { Id = 7, Name = "seven", Version = 1 });
            next.SaveChanges();
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        using var verify = NewContext(root);
        Assert.Equal("after", verify.Accounts.AsNoTracking().Single(a => a.Id == 1).Name);
    }

    [Theory]
    [InlineData("SaveChanges")]
    [InlineData("ExecuteUpdate")]
    [InlineData("Transaction")]
    public async Task ATokenCancelledAfterTheCommitPointDoesNotTurnTheSaveIntoAnException(string path)
    {
        var root = NewDirectory();
        SeedStore(root);
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        var pending = Path.Combine(root, "_transactions", "pending");
        using var cancellation = new CancellationTokenSource();
        var canceller = new Thread(() =>
        {
            while (!Directory.Exists(pending) || Directory.GetFiles(pending, "*.json").Length == 0)
                Thread.Yield();

            cancellation.Cancel();
            blocker.Dispose();
        }) { IsBackground = true };

        try
        {
            using var context = NewContext(root, defaultReplay: true);
            Task<int> save;
            if (path == "SaveChanges")
            {
                foreach (var account in context.Accounts.ToList())
                    account.Name = "after";

                blocker.Block();
                canceller.Start();
                save = context.SaveChangesAsync(cancellation.Token);
            }
            else if (path == "ExecuteUpdate")
            {
                blocker.Block();
                canceller.Start();
                save = context.Accounts.Where(a => a.Id > 0).ExecuteUpdateAsync(
                    setters => setters.SetProperty(a => a.Name, "after"),
                    cancellation.Token);
            }
            else
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                foreach (var account in context.Accounts.ToList())
                    account.Name = "after";

                await context.SaveChangesAsync();
                blocker.Block();
                canceller.Start();
                await transaction.CommitAsync(cancellation.Token);
                save = Task.FromResult(0);
            }

            await save;
        }
        finally
        {
            canceller.Join(TimeSpan.FromSeconds(30));
            blocker.Dispose();
        }

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Empty(Directory.GetFiles(pending));
        using var verify = NewContext(root);
        Assert.All(verify.Accounts.AsNoTracking().ToList(), a => Assert.Equal("after", a.Name));
    }

    [Fact]
    public async Task ASecondSaveInTheSameSessionWhileTheFirstIsUnfinishedThrowsAndDoesNotCount()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        var before = JsonColdStoreCommitSequence.ReadCount(options);
        using var context = NewContext(root);
        try
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
            var first = new JsonColdStoreJournalBatch();
            var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context), first);
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "first", Version = 1 }, typeof(JournalAccount));
            blocker.Block();
            await session.Records.Journal.CommitAsync(first);

            var second = new JsonColdStoreJournalBatch();
            var secondStore = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context), second);
            await secondStore.WriteEntityAsync(new JournalAccount { Id = 2, Name = "second", Version = 1 }, typeof(JournalAccount));
            var exception = await Assert.ThrowsAsync<IOException>(() => session.Records.Journal.CommitAsync(second));

            Assert.Contains("isn't finished", exception.Message, StringComparison.Ordinal);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        }
        finally
        {
            blocker.Dispose();
        }

        await using var next = await JsonColdStoreDatabaseSession.OpenAsync(options);
        Assert.Equal(1, next.RecoveryResult.CompletedManifests);
        Assert.Equal(before + 1, JsonColdStoreCommitSequence.ReadCount(options));
        using var verify = NewContext(root);
        Assert.Equal("first", verify.Accounts.AsNoTracking().Single(a => a.Id == 1).Name);
        Assert.Equal("b", verify.Accounts.AsNoTracking().Single(a => a.Id == 2).Name);
    }

    [Fact]
    public async Task ANormalSaveLeavesEverythingInPlaceWhenItReturns()
    {
        var root = NewDirectory();
        SeedStore(root);

        using (var context = NewContext(root))
        {
            context.Accounts.Single(a => a.Id == 1).Name = "after";
            context.Accounts.Add(new JournalAccount { Id = 5, Name = "five", Version = 1 });
            context.SaveChanges();
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(root, "_transactions", "staged")));
        Assert.Equal("after", ReadAccountName(root, 1));
        Assert.Equal("five", ReadAccountName(root, 5));
        await Task.CompletedTask;
    }

    [Fact]
    public void AnUnfinishedSaveWithoutAnyLoggingWritesOneLineToStandardErrorOnce()
    {
        var root = NewDirectory();
        SeedStore(root);
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        var original = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            using var context = NewContext(root);
            context.Accounts.Single(a => a.Id == 1).Name = "after";
            blocker.Block();
            context.SaveChanges();
        }
        finally
        {
            Console.SetError(original);
            blocker.Dispose();
        }

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains("SaveNotFinished", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);
    }

    // ----- G7 and rule 4: a read finishes the save first, or throws and says why. Never old values in silence. -----

    [Fact]
    public async Task AQueryAfterAKilledWriterFinishesItsSaveAndReturnsQuickly()
    {
        var root = NewDirectory();
        SeedStore(root);
        using var seed = NewContext(root);
        await StageSaveAsync(FastOptionsFor(root), seed.Model);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var context = NewContext(root);
        var names = context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Name).ToList();
        watch.Stop();

        Assert.Equal(["renamed", "new"], names);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
    }

    [Fact]
    public async Task AQueryDoesNotTouchTheSaveOfAWriterThatIsStillAlive()
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var seed = NewContext(root);
        var entry = await StageSaveAsync(options, seed.Model);
        var staged = Path.Combine(root, "_transactions", "staged", entry.JournalId.ToString("N"));
        var before = Snapshot(root);

        using var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        var read = Task.Run(() =>
        {
            using var context = NewContext(root);
            return context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Name).ToList();
        });
        await Task.Delay(700);

        Assert.False(read.IsCompleted);
        Assert.Equal(before, Snapshot(root));
        Assert.True(Directory.Exists(staged));

        // The writer finishes (here: dies and lets go); the reader then finishes the save and reads it.
        writerLock.Dispose();
        Assert.Equal(["renamed", "new"], await read);
    }

    [Fact]
    public async Task AReadOfAReadOnlyCopyWithAPendingSaveWaitsTheLimitThenThrowsAndSaysWhy()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = NewDirectory();
        SeedStore(root);
        using var seed = NewContext(root);
        await StageSaveAsync(FastOptionsFor(root), seed.Model);
        MakeReadOnly(root, true);
        try
        {
            using var context = NewContext(root);
            var exception = Assert.Throws<IOException>(() => context.Accounts.AsNoTracking().ToList());

            Assert.Contains("already counted", exception.Message, StringComparison.Ordinal);
            Assert.Contains("may not write to the folder", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            MakeReadOnly(root, false);
        }
    }

    [Fact]
    public async Task AReaderWithoutWriteAccessWaitsForAWriterThatIsStillAliveAndReadsTheNewValues()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        using var seed = NewContext(root);
        await StageSaveAsync(options, seed.Model);
        using var writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        var locks = Path.Combine(root, "_locks");
        var lockFile = Path.Combine(locks, "write.lock");
        // This process may not write to the lock folder: it can't take the lock, like a reader of a read-only mount.
        File.SetUnixFileMode(lockFile, UnixFileMode.UserRead);
        File.SetUnixFileMode(locks, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var read = Task.Run(() =>
            {
                using var context = NewContext(root);
                return context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Name).ToList();
            });
            await Task.Delay(1000);

            Assert.False(read.IsCompleted);

            // The live writer finishes its save and lets go.
            await using (var session = await JsonColdStoreDatabaseSession.OpenWithExistingWriterLockAsync(options, writerLock))
                Assert.Equal(1, session.RecoveryResult.CompletedManifests);

            Assert.Equal(["renamed", "new"], await read);
        }
        finally
        {
            File.SetUnixFileMode(locks, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(lockFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task AReadWhenThePendingFolderCantBeReadThrowsAndNeverShowsOldValues()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = NewDirectory();
        SeedStore(root);
        using var seed = NewContext(root);
        await StageSaveAsync(FastOptionsFor(root), seed.Model);
        var pending = Path.Combine(root, "_transactions", "pending");
        File.SetUnixFileMode(pending, UnixFileMode.None);
        try
        {
            using var context = NewContext(root);
            var result = Record.Exception(() => context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Name).ToList());

            Assert.NotNull(result);
        }
        finally
        {
            File.SetUnixFileMode(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public static TheoryData<string> Reads => new()
    {
        "key", "find", "no-tracking-query", "scan", "index-query", "any", "count",
        "facade-read", "facade-scan", "facade-index", "facade-verify",
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task AFileBlockedForLongerThanTheLimitMakesEveryReadThrowAndOnceItIsFreeEveryReadSeesTheNewValues(string read)
    {
        var root = NewDirectory();
        SeedStore(root);
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        using var saving = NewContext(root);
        saving.Accounts.Single(a => a.Id == 1).Name = "after";
        blocker.Block();
        Assert.Equal(1, saving.SaveChanges());
        saving.ChangeTracker.Clear();
        Assert.Single(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));

        // Same context and a new one, blocked: the read says why. Never the old value.
        foreach (var context in new[] { saving, NewContext(root) })
        {
            var exception = await Assert.ThrowsAsync<IOException>(() => ReadAsync(root, context, read));
            Assert.Contains("already counted", exception.Message, StringComparison.Ordinal);
            context.ChangeTracker.Clear();
        }

        // Unblocked: the read finishes the save first.
        blocker.Dispose();
        using var fresh = NewContext(root);
        Assert.Equal("after", await ReadAsync(root, fresh, read));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
    }

    private static async Task<string> ReadAsync(string root, RecoveryContext context, string read)
    {
        switch (read)
        {
            case "key":
                return context.Accounts.AsNoTracking().Single(a => a.Id == 1).Name;
            case "find":
                return (await context.Accounts.FindAsync(1))!.Name;
            case "no-tracking-query":
                return context.Accounts.AsNoTracking().OrderBy(a => a.Id).ToList()[0].Name;
            case "scan":
                return context.Accounts.AsNoTracking().Where(a => a.Version >= 0).OrderBy(a => a.Id).ToList()[0].Name;
            case "index-query":
                return context.Accounts.AsNoTracking().Single(a => a.Name == "after").Name;
            case "any":
                return context.Accounts.AsNoTracking().Any(a => a.Name == "after") ? "after" : "a";
            case "count":
                return context.Accounts.AsNoTracking().Count(a => a.Name == "after") == 1 ? "after" : "a";
            case "facade-read":
                return (await context.Database.ReadJsonColdStoreAsync<JournalAccount>(1))!.Name;
            case "facade-scan":
                return (await context.Database.ScanJsonColdStoreAsync<JournalAccount>()).Single(a => a.Id == 1).Name;
            case "facade-index":
                return (await context.Database.ReadJsonColdStoreIndexAsync<JournalAccount>("Name", "after")).Single().Name;
            case "facade-verify":
                // Verify reads every record and index: it must not run on a half-applied store either.
                _ = await context.Database.VerifyJsonColdStoreAsync();
                return ReadAccountName(root, 1);
            default:
                throw new ArgumentOutOfRangeException(nameof(read));
        }
    }

    [Fact]
    public async Task ASecondSaveWhileTheFirstIsUnfinishedThrowsAndDoesNotCountThenBothAreComplete()
    {
        var root = NewDirectory();
        SeedStore(root);
        using var blocker = new ReplaceBlocker(RecordsDirectory(root, "JournalAccount"));
        using (var first = NewContext(root))
        {
            first.Accounts.Single(a => a.Id == 1).Name = "first";
            blocker.Block();
            first.SaveChanges();
        }

        using (var second = NewContext(root))
        {
            second.Accounts.Add(new JournalAccount { Id = 8, Name = "eight", Version = 1 });
            var exception = Assert.Throws<IOException>(() => second.SaveChanges());
            Assert.Contains("already counted", exception.Message, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(RecordPath(root, "JournalAccount", "8")));
        blocker.Dispose();
        using (var third = NewContext(root))
        {
            third.Accounts.Add(new JournalAccount { Id = 8, Name = "eight", Version = 1 });
            third.SaveChanges();
        }

        using var verify = NewContext(root);
        Assert.Equal("first", verify.Accounts.AsNoTracking().Single(a => a.Id == 1).Name);
        Assert.Equal("eight", verify.Accounts.AsNoTracking().Single(a => a.Id == 8).Name);
        await Task.CompletedTask;
    }

    private static void MakeReadOnly(string root, bool readOnly)
    {
        if (OperatingSystem.IsWindows())
            return;

        var directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Append(root);
        foreach (var directory in readOnly ? directories.OrderByDescending(d => d.Length) : directories.OrderBy(d => d.Length))
        {
            File.SetUnixFileMode(
                directory,
                readOnly
                    ? UnixFileMode.UserRead | UnixFileMode.UserExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private const string Id = "{ID}";
    private const string OldTarget = "\"targetPathSegments\":[\"entities\",\"x\",\"records\",\"1.json\"]";

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("{\"operations\":null}")]
    [InlineData("{\"operations\":[]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":null}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[null]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":null,\"staged\":[\"a\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":[],\"staged\":[\"a\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":[\"a\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":[\"a\"],\"staged\":[]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":[null],\"staged\":[\"a\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"delete\"}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"target\":[\"a\"]}]}")]
    [InlineData("{\"journalId\":\"00000000-0000-0000-0000-000000000001\",\"operations\":[]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\"}")]
    [InlineData("{\"manifestId\":\"" + Id + "\",\"targetPathSegments\":[]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\",\"targetPathSegments\":[null]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\"," + OldTarget + ",\"stagedPathSegments\":[]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\"," + OldTarget + ",\"stagedPathSegments\":[\"\"]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\"," + OldTarget + ",\"operation\":99}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"delete\",\"target\":[\"..\",\"x.json\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"delete\",\"target\":[\"entities/x\"]}]}")]
    [InlineData("{\"journalId\":\"" + Id + "\",\"operations\":[{\"action\":\"publish\",\"target\":[\"a\"],\"staged\":[\"/a\"]}]}")]
    [InlineData("{\"manifestId\":\"" + Id + "\",\"targetPathSegments\":[\"..\",\"x.json\"],\"operation\":1}")]
    [InlineData("{\"manifestId\":\"" + Id + "\",\"targetPathSegments\":[\" \"]}")]
    public async Task AManifestThatParsesButLacksWhatAReplayNeedsIsSetAsideOnceAndNeverBreaksTheOpening(string json)
    {
        var root = NewDirectory();
        SeedStore(root);
        var options = FastOptionsFor(root);
        var id = Guid.NewGuid().ToString("N");
        var pending = Path.Combine(root, "_transactions", "pending");
        Directory.CreateDirectory(pending);
        await File.WriteAllTextAsync(Path.Combine(pending, id + ".json"), json.Replace(Id, id, StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidDataException>(() => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Empty(Directory.GetFiles(pending));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", id + ".json")));
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(0, session.RecoveryResult.CompletedManifests);

        using var context = NewContext(root);
        Assert.Equal(2, context.Accounts.AsNoTracking().Count());
        Assert.Equal(1, (await context.Database.GetJsonColdStoreDiagnosticsAsync()).FailedManifestCount);
    }

    private static async Task OpenAndDisposeAsync(JsonColdStoreOptions options, string hold)
    {
        // A second handle that shares nothing: the manifest can't be read while it is open.
        using var handle = new FileStream(hold, FileMode.Open, FileAccess.Read, FileShare.None);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    private static async Task DamageManifestAsync(string root, JsonColdStoreJournalEntry entry, string damage)
    {
        var path = ManifestPath(root, entry.JournalId);
        if (damage == "cut")
        {
            var bytes = await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)]);
            return;
        }

        var json = JsonNode.Parse(await File.ReadAllBytesAsync(path))!;
        json["operations"]![0]!["action"] = "frobnicate";
        await File.WriteAllTextAsync(path, json.ToJsonString());
    }

    private static void PutInPlace(string root, JsonColdStoreJournalOperation operation)
    {
        if (operation.Action == JsonColdStoreJournal.PublishAction)
        {
            File.Move(
                Path.Combine([root, .. operation.Staged!]),
                Path.Combine([root, .. operation.Target]),
                overwrite: true);
        }
        else
        {
            File.Delete(Path.Combine([root, .. operation.Target]));
        }
    }

    private static Task<JsonColdStoreJournalEntry> StageSaveAsync(JsonColdStoreOptions options, IModel model) =>
        StageChangesAsync(options, model, async store =>
        {
            await store.WriteEntityAsync(new JournalAccount { Id = 1, Name = "renamed", Version = 9 }, typeof(JournalAccount));
            await store.DeleteEntityAsync(new JournalAccount { Id = 2 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalAccount { Id = 3, Name = "new", Version = 5 }, typeof(JournalAccount));
            await store.WriteEntityAsync(new JournalNote { Id = 1, Text = "changed", Version = 5 }, typeof(JournalNote));
        });

    private static async Task<JsonColdStoreJournalEntry> StageChangesAsync(
        JsonColdStoreOptions options,
        IModel model,
        Func<JsonColdStoreEntityRecordStore, Task> changes)
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var batch = new JsonColdStoreJournalBatch();
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreTestModels.Descriptor(model), batch);
        await changes(store);
        return await session.Records.Journal.StageAsync(batch);
    }

    private static void SeedStore(string root)
    {
        using var context = NewContext(root);
        context.Database.EnsureCreated();
        context.Accounts.AddRange(
            new JournalAccount { Id = 1, Name = "a", Version = 0 },
            new JournalAccount { Id = 2, Name = "b", Version = 0 });
        context.Notes.AddRange(
            new JournalNote { Id = 1, Text = "one", Version = 0 },
            new JournalNote { Id = 2, Text = "two", Version = 0 });
        context.SaveChanges();
    }

    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Where(file => !file.StartsWith("_locks", StringComparison.Ordinal))
            .ToDictionary(file => file, file => Convert.ToHexString(File.ReadAllBytes(Path.Combine(root, file))));

    /// <summary>Linux: the records folder can't be written. Windows: a handle on a record without delete sharing.</summary>
    private sealed class ReplaceBlocker(string recordsDirectory) : IDisposable
    {
        private FileStream? _handle;

        internal void Block()
        {
            if (OperatingSystem.IsWindows())
            {
                _handle = new FileStream(
                    Path.Combine(recordsDirectory, "1.json"),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);
                return;
            }

            File.SetUnixFileMode(recordsDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            _handle?.Dispose();
            _handle = null;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    recordsDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-recovery-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static JsonColdStoreOptions FastOptionsFor(string root) =>
        new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseReadRetry(0, TimeSpan.Zero)
            .UseTransactionReplay(0)
            .Build();

    private static RecoveryContext NewContext(string root, Action<EventData>? log = null, bool defaultReplay = false)
    {
        var builder = new DbContextOptionsBuilder<RecoveryContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store =>
            {
                store.UseFsyncOnWrite(false).UseWriterLockTimeout(TimeSpan.FromSeconds(3)).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (!defaultReplay)
                    store.UseTransactionReplay(0);
            });
        if (log is not null)
            builder.LogTo((_, level) => level >= LogLevel.Warning, log);

        return new RecoveryContext(builder.Options);
    }

    private static string ManifestPath(string root, Guid id) =>
        Path.Combine(root, "_transactions", "pending", id.ToString("N") + ".json");

    private static string RecordsDirectory(string root, string entity) =>
        Path.Combine(root, "entities", JsonColdStoreNameEncoder.EncodePathSegment(EntityName(entity)), "records");

    private static string RecordPath(string root, string entity, string id) =>
        Path.Combine(RecordsDirectory(root, entity), id + ".json");

    private static string[] RecordIds(string root, string entity) =>
        Directory.GetFiles(RecordsDirectory(root, entity), "*.json")
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string ReadAccountName(string root, int id) =>
        JsonDocument.Parse(File.ReadAllBytes(RecordPath(root, "JournalAccount", id.ToString()))).RootElement
            .GetProperty("Name").GetString()!;

    private static string EntityName(string entity)
    {
        using var context = NewContext(NewDirectory());
        return JsonColdStoreModelDescriptor.Create(context)
            .FindEntity(entity == "JournalAccount" ? typeof(JournalAccount) : typeof(JournalNote)).EntityName;
    }

    private sealed class RecoveryContext(DbContextOptions<RecoveryContext> options) : DbContext(options)
    {
        public DbSet<JournalAccount> Accounts => Set<JournalAccount>();

        public DbSet<JournalNote> Notes => Set<JournalNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<JournalAccount>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Name);
            });
            modelBuilder.Entity<JournalNote>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Version);
            });
        }
    }

    private sealed class JournalAccount
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Version { get; set; }
    }

    private sealed class JournalNote
    {
        public int Id { get; set; }

        public string Text { get; set; } = string.Empty;

        public int Version { get; set; }
    }
}
