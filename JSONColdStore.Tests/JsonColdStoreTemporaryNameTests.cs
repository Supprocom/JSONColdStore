using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// Only a name the library gives its own temporary files is one: a record whose key looks similar stays a record.
/// </summary>
public sealed class JsonColdStoreTemporaryNameTests
{
    private const string Leftover = ".tmp-0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("_store.json" + Leftover, true)]
    [InlineData(Leftover, true)]
    [InlineData("report.tmp-2024" + Leftover, true)]
    [InlineData("report.tmp-2024.json", false)]
    [InlineData("report" + Leftover + ".json", false)]
    [InlineData("report.tmp-2024", false)]
    [InlineData("report.tmp-0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData("report.tmp-0123456789abcdef0123456789abcde", false)]
    [InlineData("report.tmp-0123456789abcdef0123456789abcdef0", false)]
    public void ATemporaryFileEndsInTheSuffixTheWriterMakes(string name, bool temporary) =>
        Assert.Equal(
            temporary,
            JsonColdStoreTemporaryFileCleaner.IsTemporaryFile(Path.Combine("folder.tmp-1", name)));

    [Fact]
    public async Task AnOldRecordWithASimilarKeyIsStillThereAfterTheFirstSave()
    {
        var root = await NewOldLayoutStoreAsync();
        var leftover = await WriteAsync(root, "report.json" + Leftover, "{");
        var shortLeftover = await WriteAsync(root, Leftover, "{");

        await using (var context = new AttachmentContext(root))
        {
            context.Attachments.Add(new Attachment { Id = "new", Name = "added" });
            await context.SaveChangesAsync();
        }

        await AssertBothAreReadAsync(root);
        Assert.False(File.Exists(leftover));
        Assert.False(File.Exists(shortLeftover));
    }

    [Fact]
    public async Task ASnapshotHoldsAnOldRecordWithASimilarKeyAndNoLeftover()
    {
        var root = await NewOldLayoutStoreAsync();
        await using (var context = new AttachmentContext(root))
        {
            context.Attachments.Add(new Attachment { Id = "new", Name = "added" });
            await context.SaveChangesAsync();
        }

        var leftover = await WriteAsync(root, "report.json" + Leftover, "{");
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();

        var snapshot = await new JsonColdStoreSnapshotStore(options).CreateSnapshotAsync();

        Assert.True(File.Exists(leftover));
        Assert.Empty(Directory.GetFiles(snapshot.SnapshotDirectory, "*" + Leftover, SearchOption.AllDirectories));
        await AssertBothAreReadAsync(snapshot.SnapshotDirectory);
    }

    [Fact]
    public async Task DiagnosticsCountOnlyTheLeftover()
    {
        var root = await NewOldLayoutStoreAsync();
        await WriteAsync(root, "report.json" + Leftover, "{");

        await using var context = new AttachmentContext(root);
        var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();

        Assert.Equal(1, diagnostics.TemporaryFileCount);
        Assert.Equal(1, diagnostics.LegacyRecordFileCount);
    }

    private static async Task AssertBothAreReadAsync(string root)
    {
        await using var context = new AttachmentContext(root);
        Assert.Equal("kept", (await context.Attachments.FindAsync("report.tmp-2024"))?.Name);
        Assert.Equal(
            ["new", "report.tmp-2024"],
            (await context.Attachments.AsNoTracking().ToListAsync())
                .Select(attachment => attachment.Id)
                .Order(StringComparer.Ordinal)
                .ToArray());
    }

    private static async Task<string> NewOldLayoutStoreAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        await WriteAsync(root, "report.tmp-2024.json", """{"Id":"report.tmp-2024","Name":"kept"}""");
        return root;
    }

    private static async Task<string> WriteAsync(string root, string name, string text)
    {
        var folder = Path.Combine(root, nameof(Attachment));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, text);
        return path;
    }

    private sealed class AttachmentContext(string directory) : DbContext
    {
        public DbSet<Attachment> Attachments => Set<Attachment>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder => builder
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
    }

    private sealed class Attachment
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }
}
