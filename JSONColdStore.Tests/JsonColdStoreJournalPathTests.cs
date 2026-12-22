using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>No step of a pending save, old form or journal, goes through a linked folder below the store.</summary>
public sealed class JsonColdStoreJournalPathTests
{
    private static readonly string[] Record = ["entities", "n_a", "records", "r1.json"];
    private static readonly string[] Staged = ["_transactions", "staged", "j1", "0.json"];

    [Theory]
    [InlineData("linked/keep.json")]
    [InlineData("linked/inner/keep.json")]
    public async Task ADeleteStepWithALinkedParentFolderIsRefused(string target)
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, target.Split('/')[1..]);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("delete", target.Split('/')))));

        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task NoStepIsAppliedWhenALaterOneHasALinkedParentFolder()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, Record, "{}"u8.ToArray(), fsync: false);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("delete", Record),
            new JsonColdStoreJournalOperation("delete", ["linked", "keep.json"]))));

        Assert.True(File.Exists(Path.Combine([root, .. Record])));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task APublishStepWhoseStagedPathHasALinkedParentFolderMovesNothing()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("publish", Record, ["linked", "keep.json"]))));

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine([root, .. Record])));
    }

    [Fact]
    public async Task APublishStepWhoseTargetHasALinkedParentFolderWritesNothing()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, Staged, "{}"u8.ToArray(), fsync: false);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => Journal(root).ReplayAsync(Manifest(
            new JsonColdStoreJournalOperation("publish", ["linked", "r1.json"], Staged))));

        Assert.Empty(Directory.GetFiles(outside));
        Assert.True(File.Exists(Path.Combine([root, .. Staged])));
    }

    [Fact]
    public async Task APendingOldFormDeleteWithALinkedParentFolderIsRefused()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");
        await WritePendingAsync(root, JsonColdStoreWriteManifest.CreateDelete(["linked", "keep.json"]));

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            async () => await JsonColdStoreDatabaseSession.OpenAsync(Options(root)));

        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task APendingOldFormWriteWhoseStagedPathHasALinkedParentFolderDeletesNothing()
    {
        var (root, outside) = await NewStoreWithLinkAsync();
        var file = await WriteOutsideAsync(outside, "keep.json");
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, Record, "{}"u8.ToArray(), fsync: false);
        // With the target in place and no staged file of its own, recovery removes what the manifest names as staged.
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(Record, 1, envelope: false) with
        {
            StagedPathSegments = ["linked", "keep.json"],
        };
        await WritePendingAsync(root, manifest);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            async () => await JsonColdStoreDatabaseSession.OpenAsync(Options(root)));

        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ASaveThatRemovesARecordFromALinkedRecordsFolderIsNotCommitted()
    {
        var root = NewDirectory();
        await using (var context = new PathContext(root))
        {
            context.Items.Add(new Item { Id = 1, Name = "one" });
            await context.SaveChangesAsync();
        }

        var records = Directory.GetDirectories(Path.Combine(root, "entities"))
            .Select(entity => Path.Combine(entity, "records"))
            .Single();
        var outside = Path.Combine(NewDirectory(), "records");
        Directory.Move(records, outside);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            records,
            outside,
            nameof(ASaveThatRemovesARecordFromALinkedRecordsFolderIsNotCommitted));

        await using (var context = new PathContext(root))
        {
            var item = new Item { Id = 1, Name = "one" };
            context.Items.Attach(item);
            context.Items.Remove(item);
            await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => context.SaveChangesAsync());
        }

        Assert.Single(Directory.GetFiles(outside));
        var pending = Path.Combine(root, "_transactions", "pending");
        Assert.True(!Directory.Exists(pending) || Directory.GetFiles(pending).Length == 0);
    }

    [Fact]
    public async Task ARecordDeleteDoesNotGoThroughALinkedRecordsFolder()
    {
        var root = NewDirectory();
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(root));
        await session.Records.WriteRecordAsync("Entity", "kept", "{}"u8.ToArray());
        var records = Directory.GetDirectories(Path.Combine(root, "entities"))
            .Select(entity => Path.Combine(entity, "records"))
            .Single();
        var outside = Path.Combine(NewDirectory(), "records");
        Directory.Move(records, outside);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            records,
            outside,
            nameof(ARecordDeleteDoesNotGoThroughALinkedRecordsFolder));

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => session.Records.DeleteRecordAsync("Entity", "kept"));

        Assert.Single(Directory.GetFiles(outside));
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static JsonColdStoreOptions Options(string root) =>
        new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();

    private static JsonColdStoreJournal Journal(string root) => new(Options(root), protectManifests: false);

    private static JsonColdStoreJournalManifest Manifest(params JsonColdStoreJournalOperation[] operations) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, operations);

    private static async Task<(string Root, string Outside)> NewStoreWithLinkAsync()
    {
        var root = NewDirectory();
        var outside = NewDirectory();
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(root)))
        {
        }

        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(root, "linked"),
            outside,
            nameof(JsonColdStoreJournalPathTests));
        return (root, outside);
    }

    private static async Task<string> WriteOutsideAsync(string outside, params string[] segments)
    {
        var file = Path.Combine([outside, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "{}");
        return file;
    }

    private static Task WritePendingAsync(string root, JsonColdStoreWriteManifest manifest) =>
        JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            fsync: false);

    private sealed class PathContext(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder => builder.UseFsyncOnWrite(false));

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}
