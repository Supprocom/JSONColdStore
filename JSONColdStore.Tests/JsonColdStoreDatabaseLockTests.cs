using System.Text.Json;
using JSONColdStore;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreDatabaseLockTests
{
    [Fact]
    public async Task AcquireAsyncWritesLockOwnerFile()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        using var databaseLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);

        var lockPath = LockPath(root);
        Assert.True(File.Exists(lockPath));

        // Unix holds the lock file exclusively, so the owner is read from the side file.
        var ownerPath = OperatingSystem.IsWindows()
            ? lockPath
            : Path.Combine(Path.GetDirectoryName(lockPath)!, JsonColdStoreDatabaseLock.OwnerFileName);
        var lockInfo = await ReadLockInfoAsync(ownerPath);

        Assert.NotNull(lockInfo);
        Assert.Equal(Environment.ProcessId, lockInfo.ProcessId);
        Assert.Equal(Environment.MachineName, lockInfo.MachineName);
        Assert.False(string.IsNullOrWhiteSpace(lockInfo.ProviderVersion));
    }

    [Fact]
    public async Task AcquireAsyncRejectsSecondWriter()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        using var firstLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options with { WriterLockTimeout = TimeSpan.Zero }));

        Assert.Contains("writer lock", exception.Message);
        Assert.Contains(Environment.ProcessId.ToString(), exception.Message);
    }

    [Fact]
    public async Task AcquireAsyncWaitsForReleasedWriterLock()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build() with
        {
            WriterLockTimeout = TimeSpan.FromSeconds(10),
        };

        var firstLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        var second = JsonColdStoreDatabaseLock.AcquireAsync(options);
        await Task.Delay(200);
        Assert.False(second.IsCompleted);
        firstLock.Dispose();

        using var secondLock = await second;
    }

    [Fact]
    public async Task AcquireAsyncFailsAfterWriterLockTimeout()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build() with
        {
            WriterLockTimeout = TimeSpan.FromMilliseconds(300),
        };

        using var firstLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options));

        Assert.Contains("writer lock", exception.Message);
    }

    [Fact]
    public async Task AcquireAsyncStopsWaitingWhenCancelled()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build() with
        {
            WriterLockTimeout = TimeSpan.FromSeconds(30),
        };

        using var firstLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options, cts.Token));
    }

    [Fact]
    public async Task AcquireAsyncRejectsReparsePointLockDirectory()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                Path.Combine(root, JsonColdStoreDatabaseLock.LockDirectoryName),
                outside,
                nameof(AcquireAsyncRejectsReparsePointLockDirectory));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options));

        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task AcquireAsyncRejectsReparsePointDatabaseRoot()
    {
        var parent = NewTempDirectory();
        var outside = NewTempDirectory();
        var link = Path.Combine(parent, "linked-store");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            link,
            outside,
            nameof(AcquireAsyncRejectsReparsePointDatabaseRoot));
        var options = new JsonColdStoreOptionsBuilder(link)
            .UseFsyncOnWrite(false)
            .Build();

        var exception = await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options));

        Assert.Contains("database directory", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(link, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task AcquireAsyncRejectsReparsePointLockFile()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, JsonColdStoreDatabaseLock.LockDirectoryName));
        var outsideFile = Path.Combine(outside, JsonColdStoreDatabaseLock.WriterLockFileName);
        await File.WriteAllTextAsync(outsideFile, "outside-lock");
        JsonColdStoreReparsePointTestHelper.CreateRequiredFileLink(
            LockPath(root),
            outsideFile,
            nameof(AcquireAsyncRejectsReparsePointLockFile));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(options));

        Assert.Equal("outside-lock", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public async Task DisposeReleasesLockFile()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        var databaseLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        databaseLock.Dispose();

        Assert.False(File.Exists(LockPath(root)));

        using var reacquired = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        Assert.True(File.Exists(LockPath(root)));
    }

    // Several writers ask for the lock again and again while its holder releases it: one gets it, and it stays the only
    // one, with its own lock file, once the release is over.
    [Fact]
    public async Task TheNextHolderOfAReleasedLockIsTheOnlyOne()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build() with
        {
            WriterLockTimeout = TimeSpan.Zero,
        };

        for (var round = 0; round < 50; round++)
        {
            var released = await JsonColdStoreDatabaseLock.AcquireAsync(options);
            var taken = false;
            // Released once every writer was refused, so each of them is asking while the release runs. The writers
            // have threads of their own: asking again and again would leave none for the rest of the test.
            using var refused = new CountdownEvent(4);
            var writers = Enumerable.Range(0, 4)
                .Select(_ => Task.Factory.StartNew(
                    () =>
                    {
                        var counted = false;
                        while (!Volatile.Read(ref taken))
                        {
                            try
                            {
                                var next = JsonColdStoreDatabaseLock.AcquireAsync(options).GetAwaiter().GetResult();
                                Volatile.Write(ref taken, true);
                                return next;
                            }
                            catch (InvalidOperationException)
                            {
                                // Held: ask again.
                                if (!counted)
                                {
                                    counted = true;
                                    refused.Signal();
                                }
                            }
                        }

                        return null;
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default))
                .ToArray();
            var everyWriterAsked = refused.Wait(TimeSpan.FromMinutes(1));
            released.Dispose();
            var holders = (await Task.WhenAll(writers)).OfType<JsonColdStoreDatabaseLock>().ToArray();
            Assert.True(everyWriterAsked, "not every writer asked for the held lock");
            try
            {
                Assert.Single(holders);
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => JsonColdStoreDatabaseLock.AcquireAsync(options));
                Assert.Contains(Environment.ProcessId.ToString(), exception.Message);
            }
            finally
            {
                foreach (var holder in holders)
                    holder.Dispose();
            }
        }
    }

    [Fact]
    public async Task HeldLockAllowsRecursiveStoreDeletion()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        using var databaseLock = await JsonColdStoreDatabaseLock.AcquireAsync(options);
        await File.WriteAllTextAsync(Path.Combine(root, "payload.txt"), "payload");

        Directory.Delete(root, recursive: true);

        Assert.False(Directory.Exists(root));
    }

    private static string LockPath(string root) =>
        Path.Combine(
            root,
            JsonColdStoreDatabaseLock.LockDirectoryName,
            JsonColdStoreDatabaseLock.WriterLockFileName);

    private static async Task<JsonColdStoreLockInfo?> ReadLockInfoAsync(string lockPath)
    {
        await using var stream = new FileStream(
            lockPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous);

        return await JsonSerializer.DeserializeAsync<JsonColdStoreLockInfo>(
            stream,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    private static string NewTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-lock-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
