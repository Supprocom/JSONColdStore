using System.Security.Cryptography;
using JSONColdStore.Infrastructure;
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
    public async Task TheRecordsAnswerBesideAnOldKeyScopedIndexFileThatIsNull()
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
    public async Task TheRecordsAnswerBesideAnOldIndexFileWithNullForAValue()
    {
        var directory = NewDirectory();
        Write(directory, ["Item", "a.json"], """{"Id":"a","Tag":"t"}""");
        Write(directory, ["Item", "_index_Tag.json"], """{"t":null}""");

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t");

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task TheRecordsAnswerForAValueThatIsNoGuidBesideAKeyScopedIndexFolder()
    {
        var directory = NewDirectory();
        Write(directory, ["Item", "a.json"], """{"Id":"a","Tag":"t"}""");
        Directory.CreateDirectory(Path.Combine(directory, "Item", "_index_Tag"));

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t");

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task ALinkedOldEntityFolderIsAnErrorAndDiagnosticsStillReport()
    {
        var directory = NewDirectory();
        LinkToOutside(directory, ["Item"], "a.json", """{"Id":"a","Tag":"t"}""");
        await using var context = new GapsContext(directory);

        var exception = await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => context.Database.ScanJsonColdStoreAsync<Item>());

        AssertNamesTheFolder(exception, "Item", directory);
        var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();
        Assert.Equal(0, diagnostics.LegacyRecordFileCount);
    }

    [Fact]
    public async Task ALinkedOldSharedRowsFolderIsAnError()
    {
        var directory = NewDirectory();
        LinkToOutside(directory, ["Links"], "_rows.json", """[{"Id":"a"}]""");
        await using var context = new GapsContext(directory);
        var descriptor = JsonColdStoreModelDescriptor.Create(context).Entities.Single(entity => entity.IsSharedType);
        var legacy = new JsonColdStoreLegacyRecordStore(new JsonColdStoreOptionsBuilder(directory).Build());

        AssertNamesTheFolder(
            Assert.Throws<JsonColdStoreUnsafePathException>(() => legacy.HasAnyRecordFile(descriptor)),
            "Links",
            directory);
        Assert.Throws<JsonColdStoreUnsafePathException>(() => legacy.SharedRowsDocumentExists(descriptor));
    }

    [Fact]
    public async Task ALinkedOldKeyScopedIndexFolderIsNeverOpened()
    {
        var directory = NewDirectory();
        Write(directory, ["Item", "a.json"], """{"Id":"a","Tag":"t"}""");
        LinkToOutside(directory, ["Item", "_index_Tag"], "other.json", "[]");
        await using var context = new GapsContext(directory);

        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "t");

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task AddingAKeyStopsAtALinkedFolderOfATypeOfTheModel()
    {
        var directory = NewDirectory();
        Write(directory, ["_Invoice", "a.json"], """{"Id":"a","Tag":"t"}""");
        LinkToOutside(directory, ["Item"], "a.json", """{"Id":"a","Tag":"t"}""");
        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var options = new JsonColdStoreOptionsBuilder(directory).UseFsyncOnWrite(false).UseEncryptionKey(key).Build();

        var exception = await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                options,
                legacyFolders: ["Item", "_Invoice"]);
        });

        AssertNamesTheFolder(exception, "Item", directory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordThatAnOldIndexLacksIsFoundByItsValue(bool keyScoped)
    {
        var directory = NewDirectory();
        var value = Guid.NewGuid().ToString("D");
        Write(directory, ["Item", "a.json"], $$"""{"Id":"a","Tag":"{{value}}"}""");
        Write(directory, ["Item", "b.json"], $$"""{"Id":"b","Tag":"{{value}}"}""");
        if (keyScoped)
            Write(directory, ["Item", "_index_Tag", value + ".json"], """["a"]""");
        else
            Write(directory, ["Item", "_index_Tag.json"], $$"""{"{{value}}":["a"]}""");

        await using var context = new GapsContext(directory);
        var found = await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), value);

        Assert.Equal("a,b", string.Join(",", found.Select(item => item.Id).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task AUniqueValueThatAnOldIndexLacksIsRefused()
    {
        var directory = NewDirectory();
        await using (var context = new GapsContext(directory))
        {
            // The first save makes the current index, which has no entry for the record below.
            context.Vouchers.Add(new Voucher { Id = "z", Code = "other" });
            await context.SaveChangesAsync();
        }

        Write(directory, ["Voucher", "a.json"], """{"Id":"a","Code":"taken"}""");
        Write(directory, ["Voucher", "_index_Code.json"], """{"taken":[]}""");

        await using var writer = new GapsContext(directory);
        writer.Vouchers.Add(new Voucher { Id = "b", Code = "taken" });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.SaveChangesAsync());

        Assert.Contains("unique index", exception.Message, StringComparison.Ordinal);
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

    private static void LinkToOutside(string directory, string[] folder, string fileName, string content)
    {
        var outside = NewDirectory();
        Write(outside, [fileName], content);
        var link = Path.Combine([directory, .. folder]);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            link,
            outside,
            nameof(JsonColdStoreOldLayoutGapsTests));
    }

    private static void AssertNamesTheFolder(Exception exception, string folder, string directory)
    {
        Assert.Contains("'" + folder + "'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("links aren't followed", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(directory, exception.Message, StringComparison.Ordinal);
    }

    public sealed class Voucher
    {
        public string Id { get; set; } = "";

        public string Code { get; set; } = "";
    }

    public sealed class Link
    {
        public string Id { get; set; } = "";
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

        public DbSet<Voucher> Vouchers => Set<Voucher>();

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
            modelBuilder.Entity<Voucher>(entity =>
            {
                entity.HasKey(voucher => voucher.Id);
                entity.HasIndex(voucher => voucher.Code).IsUnique();
            });
            modelBuilder.SharedTypeEntity<Link>("Links").HasKey(link => link.Id);
        }
    }
}
