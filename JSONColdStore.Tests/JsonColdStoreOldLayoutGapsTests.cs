using System.Security.Cryptography;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Old-layout folders and files that a conversion or a read must not pass over.</summary>
public sealed class JsonColdStoreOldLayoutGapsTests
{
    [Fact]
    public async Task AddingAKeyEncryptsTheFolderOfATypeWhoseNameStartsWithAnUnderscore()
    {
        var directory = NewDirectory();
        var record = Write(directory, ["_Invoice", "a.json"], """{"Id":"a","Tag":"plainTag"}""");
        var toolFile = Write(directory, ["_obj", "b.json"], """{"tool":"file"}""");
        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

        await using (var context = new GapsContext(directory, key))
        {
            context.Items.Add(new Item { Id = "new", Tag = "t" });
            await context.SaveChangesAsync();
        }

        var files = Directory.GetFiles(Path.GetDirectoryName(record)!, "*.json")
            .Where(file => !Path.GetFileName(file).StartsWith('_'))
            .ToArray();
        var converted = Assert.Single(files);
        Assert.DoesNotContain("plainTag", await File.ReadAllTextAsync(converted), StringComparison.Ordinal);
        Assert.Equal("""{"tool":"file"}""", await File.ReadAllTextAsync(toolFile));

        await using var reader = new GapsContext(directory, key);
        Assert.Equal("plainTag", (await reader.Database.ReadJsonColdStoreAsync<_Invoice>("a"))?.Tag);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"buckets":null}""")]
    [InlineData("""{"buckets":{"t":null}}""")]
    public async Task AnIndexFileWithNullIsDamagedAndCanBeReplaced(string content)
    {
        var directory = NewDirectory();
        var index = Write(
            directory,
            [
                "entities",
                JsonColdStoreNameEncoder.EncodePathSegment("Entity"),
                "indexes",
                JsonColdStoreNameEncoder.EncodePathSegment("Value") + ".json",
            ],
            content);
        var options = new JsonColdStoreOptionsBuilder(directory).UseFsyncOnWrite(false).Build();
        var store = new JsonColdStoreIndexStore(options, protectDocuments: false);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadRecordIdsAsync("Entity", "Value", "t"));
        Assert.Contains(Path.GetFileName(index), exception.Message, StringComparison.Ordinal);

        // What a rebuild does: the file is replaced without being read.
        await store.ReplaceAsync(
            "Entity",
            "Value",
            new Dictionary<string, IReadOnlyList<string>> { ["t"] = ["a"] });
        Assert.Equal("a", Assert.Single(await store.ReadRecordIdsAsync("Entity", "Value", "t")));
    }

    [Fact]
    public async Task AnOldKeyScopedIndexFileThatIsNullLeavesTheRecordsToAnswer()
    {
        var directory = NewDirectory();
        var key = Guid.NewGuid().ToString("D");
        Write(directory, ["Item", "a.json"], $$"""{"Id":"a","Tag":"{{key}}"}""");
        Write(directory, ["Item", "_index_Tag", key + ".json"], "null");

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), key);

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task AnOldIndexFileWithNullForAValueLeavesTheRecordsToAnswer()
    {
        var directory = NewDirectory();
        Write(directory, ["Item", "a.json"], """{"Id":"a","Tag":"t"}""");
        Write(directory, ["Item", "_index_Tag.json"], """{"t":null}""");

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t");

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task AValueThatIsNoGuidIsLookedUpInTheRecordsBesideAKeyScopedIndexFolder()
    {
        var directory = NewDirectory();
        Write(directory, ["Item", "a.json"], """{"Id":"a","Tag":"t"}""");
        Directory.CreateDirectory(Path.Combine(directory, "Item", "_index_Tag"));

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t");

        Assert.Equal("a", Assert.Single(found).Id);
    }

    // ----- fixtures ----------------------------------------------------------------------------

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-old-layout-gaps-tests", Guid.NewGuid().ToString("N"));

    private static string Write(string directory, string[] segments, string content)
    {
        var path = Path.Combine([directory, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public sealed class Item
    {
        public string Id { get; set; } = "";

        public string Tag { get; set; } = "";
    }

    public sealed class _Invoice
    {
        public string Id { get; set; } = "";

        public string Tag { get; set; } = "";
    }

    private sealed class GapsContext(string directory, JsonColdStoreEncryptionKey? key = null) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<_Invoice> Invoices => Set<_Invoice>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                if (key is not null)
                    store.UseEncryptionKey(key);
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.HasIndex(item => item.Tag);
            });
            modelBuilder.Entity<_Invoice>().HasKey(invoice => invoice.Id);
        }
    }
}
