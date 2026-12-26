using JSONColdStore;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreSnapshotStoreTests
{
    [Fact]
    public async Task CreateSnapshotAsyncRejectsReparsePointSnapshotRoot()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");

        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                Path.Combine(root, "_snapshots"),
                outside,
                nameof(CreateSnapshotAsyncRejectsReparsePointSnapshotRoot));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => snapshots.CreateSnapshotAsync());

        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task CreateSnapshotAsyncSkipsReparsePointDirectories()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(outside, "outside.txt"), "outside");

        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                Path.Combine(root, "linked-outside"),
                outside,
                nameof(CreateSnapshotAsyncSkipsReparsePointDirectories));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options);

        var result = await snapshots.CreateSnapshotAsync();

        Assert.False(Directory.Exists(Path.Combine(result.SnapshotDirectory, "linked-outside")));
        Assert.False(File.Exists(Path.Combine(
            result.SnapshotDirectory,
            "linked-outside",
            "outside.txt")));
    }

    [Theory]
    [InlineData("entities")]
    [InlineData("entities/Note")]
    [InlineData("entities/Note/records")]
    [InlineData("OldNote")]
    public async Task CreateSnapshotAsyncRefusesALinkAmongTheRecordFolders(string linked)
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(outside, "one.jcs"), "outside");
        var link = Path.Combine([root, .. linked.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            link,
            outside,
            nameof(CreateSnapshotAsyncRefusesALinkAmongTheRecordFolders));
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options, ["OldNote"]);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => snapshots.CreateSnapshotAsync());

        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "_snapshots")));
        Assert.True(File.Exists(Path.Combine(outside, "one.jcs")));
    }

    [Fact]
    public async Task CreateSnapshotAsyncDeletesIncompleteSnapshotWhenCanceled()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => snapshots.CreateSnapshotAsync(cancellation.Token));

        var snapshotRoot = Path.Combine(root, "_snapshots");
        Assert.True(Directory.Exists(snapshotRoot));
        Assert.Empty(Directory.EnumerateDirectories(snapshotRoot));
    }

    [Fact]
    public async Task CreateSnapshotAsyncPrunesOnlyNonReparseSnapshotDirectories()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        var snapshotRoot = Path.Combine(root, "_snapshots");
        Directory.CreateDirectory(snapshotRoot);
        var oldSnapshot = Path.Combine(snapshotRoot, "000000000000000000000-old");
        Directory.CreateDirectory(oldSnapshot);
        await File.WriteAllTextAsync(Path.Combine(oldSnapshot, "old.txt"), "old");
        var linkedSnapshot = Path.Combine(snapshotRoot, "000000000000000000001-linked");
        var outsideFile = Path.Combine(outside, "outside.txt");
        await File.WriteAllTextAsync(outsideFile, "outside");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                linkedSnapshot,
                outside,
                nameof(CreateSnapshotAsyncPrunesOnlyNonReparseSnapshotDirectories));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseSnapshots(enabled: true, TimeSpan.FromHours(1), retentionCount: 1)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options);

        var result = await snapshots.CreateSnapshotAsync();

        Assert.Equal(1, result.DeletedSnapshots);
        Assert.False(Directory.Exists(oldSnapshot));
        Assert.True(Directory.Exists(linkedSnapshot));
        Assert.True(File.Exists(outsideFile));
        Assert.Single(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task CreateSnapshotAsyncDoesNotPruneSnapshotContainingReparsePointChild()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        var snapshotRoot = Path.Combine(root, "_snapshots");
        Directory.CreateDirectory(snapshotRoot);
        var oldSnapshot = Path.Combine(snapshotRoot, "000000000000000000000-old");
        Directory.CreateDirectory(oldSnapshot);
        await File.WriteAllTextAsync(Path.Combine(oldSnapshot, "old.txt"), "old");
        var outsideFile = Path.Combine(outside, "outside.txt");
        await File.WriteAllTextAsync(outsideFile, "outside");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(oldSnapshot, "linked-child"),
            outside,
            nameof(CreateSnapshotAsyncDoesNotPruneSnapshotContainingReparsePointChild));

        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseSnapshots(enabled: true, TimeSpan.FromHours(1), retentionCount: 1)
            .Build();
        var snapshots = new JsonColdStoreSnapshotStore(options);

        var result = await snapshots.CreateSnapshotAsync();

        Assert.Equal(0, result.DeletedSnapshots);
        Assert.True(Directory.Exists(oldSnapshot));
        Assert.True(Directory.Exists(Path.Combine(oldSnapshot, "linked-child")));
        Assert.True(File.Exists(outsideFile));
        Assert.Single(Directory.EnumerateFileSystemEntries(outside));
    }

    // ----- 0.2.1: a backup is complete, or it isn't there -------------------------------------

    private const string Old1 = "20000101000000000000001-aaaaaaaa";
    private const string Old2 = "20000101000000000000002-aaaaaaaa";
    private const string Old3 = "20000101000000000000003-aaaaaaaa";
    private const string Old4 = "20000101000000000000004-aaaaaaaa";
    private const string Old5 = "20000101000000000000005-aaaaaaaa";
    private const string Old6 = "20000101000000000000006-aaaaaaaa";

    private static JsonColdStoreSnapshotStore NewStore(string root, int retention)
    {
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .UseSnapshots(enabled: true, TimeSpan.FromHours(1), retentionCount: retention)
            .Build();
        return new JsonColdStoreSnapshotStore(options);
    }

    private static string Complete(string root, string name)
    {
        var directory = Path.Combine(root, "_snapshots", name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "_store.json"), "{}");
        File.WriteAllText(Path.Combine(directory, "_snapshot.json"), "{\"files\":1}");
        return directory;
    }

    private static string From020(string root, string name)
    {
        var directory = Path.Combine(root, "_snapshots", name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "_store.json"), "{}");
        return directory;
    }

    [Fact]
    public async Task ASnapshotIsPublishedWithItsMetadataAndNoIncompleteFolderIsLeft()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "_model.json"), "{}");

        var result = await NewStore(root, 3).CreateSnapshotAsync();

        var folders = Directory.GetDirectories(Path.Combine(root, "_snapshots"));
        Assert.Equal([result.SnapshotDirectory], folders);
        Assert.DoesNotContain(".incomplete", Path.GetFileName(result.SnapshotDirectory), StringComparison.Ordinal);
        Assert.Equal(2, result.CopiedFiles);
        var metadata = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(result.SnapshotDirectory, "_snapshot.json"))).RootElement;
        Assert.Equal(2, metadata.GetProperty("files").GetInt32());
        Assert.True(metadata.TryGetProperty("created", out _));
    }

    [Fact]
    public async Task ALeftoverIncompleteFolderIsDeletedByTheNextSnapshotAndNeverCounted()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        Complete(root, Old1);
        Complete(root, Old2);
        Complete(root, Old3);
        var leftovers = new[] { Old4, Old5, Old6 }.Select(name => Path.Combine(root, "_snapshots", ".incomplete-" + name)).ToArray();
        foreach (var leftover in leftovers)
        {
            Directory.CreateDirectory(leftover);
            await File.WriteAllTextAsync(Path.Combine(leftover, "_store.json"), "{}");
        }

        var result = await NewStore(root, 3).CreateSnapshotAsync();

        Assert.All(leftovers, leftover => Assert.False(Directory.Exists(leftover)));
        Assert.False(Directory.Exists(Path.Combine(root, "_snapshots", Old1)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old2)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old3)));
        Assert.Equal(1, result.DeletedSnapshots);
    }

    [Fact]
    public async Task FoldersWithoutSnapshotMetadataNeverPushOutCompleteOnes()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        Complete(root, Old1);
        Complete(root, Old2);
        Complete(root, Old3);
        // Three newer folders from 0.2.0 may be complete or not: they are not counted.
        From020(root, Old4);
        From020(root, Old5);
        From020(root, Old6);

        var result = await NewStore(root, 3).CreateSnapshotAsync();

        // Complete ones newest first: new, Old3, Old2. Only Old1 has N complete ones newer.
        Assert.False(Directory.Exists(Path.Combine(root, "_snapshots", Old1)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old2)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old3)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old4)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old5)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old6)));
        Assert.Equal(1, result.DeletedSnapshots);
    }

    [Fact]
    public async Task AFolderFrom020GoesWhenNCompleteOnesAreNewer()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        From020(root, Old1);
        Complete(root, Old2);

        var result = await NewStore(root, 2).CreateSnapshotAsync();

        Assert.False(Directory.Exists(Path.Combine(root, "_snapshots", Old1)));
        Assert.True(Directory.Exists(Path.Combine(root, "_snapshots", Old2)));
        Assert.Equal(1, result.DeletedSnapshots);
    }

    [Fact]
    public async Task AFolderThatCannotBeSearchedStopsTheSnapshotAndKeepsTheOlderCompleteOne()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return;

        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        var records = Path.Combine(root, "entities", "Item", "records");
        Directory.CreateDirectory(records);
        await File.WriteAllTextAsync(Path.Combine(records, "a.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(records, "b.json"), "{}");
        var older = Complete(root, Old1);
        // readable but not searchable: the names can be listed, the files cannot be looked at
        File.SetUnixFileMode(records, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => NewStore(root, 1).CreateSnapshotAsync());

            Assert.Contains(records, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(records, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal([older], Directory.GetDirectories(Path.Combine(root, "_snapshots")));
    }

    [Fact]
    public async Task TheSnapshotMetadataOfARestoredStoreIsNotCopiedIntoTheNextSnapshot()
    {
        var root = NewTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(root, "_store.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "_snapshot.json"), "{\"files\":99,\"created\":\"restored\"}");

        var result = await NewStore(root, 3).CreateSnapshotAsync();

        Assert.Equal(1, result.CopiedFiles);
        var metadata = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(result.SnapshotDirectory, "_snapshot.json"))).RootElement;
        Assert.Equal(1, metadata.GetProperty("files").GetInt32());
    }

    public sealed class DiagnosticsRow
    {
        public string Id { get; set; } = "";
    }

    private sealed class DiagnosticsDb(string directory) : DbContext
    {
        public DbSet<DiagnosticsRow> Rows => Set<DiagnosticsRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<DiagnosticsRow>().HasKey(row => row.Id);

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }

    [Fact]
    public async Task DiagnosticsDoNotCountAnIncompleteFolderAsASnapshot()
    {
        var root = NewTempDirectory();
        await using var db = new DiagnosticsDb(root);
        db.Rows.Add(new DiagnosticsRow { Id = "a" });
        await db.SaveChangesAsync();
        Complete(root, Old1);
        Directory.CreateDirectory(Path.Combine(root, "_snapshots", ".incomplete-" + Old2));

        var diagnostics = await db.Database.GetJsonColdStoreDiagnosticsAsync();

        Assert.Equal(1, diagnostics.SnapshotCount);
    }

    private static string NewTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-snapshot-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
