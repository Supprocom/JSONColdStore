using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// Keys and values are in a message only with EnableSensitiveDataLogging. The type, the property and the record
/// file are always named.
/// </summary>
public sealed class JsonColdStoreSensitiveDataTests : IDisposable
{
    private const int Key = 40417;
    private const string Secret = "red-lamp";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "sensitive-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveOfADeletedRecordNamesTheTypeAndTheKeyOnlyWhenAsked(bool shown)
    {
        await SeedAsync(shown);
        await using var stale = new ItemContext(_directory, shown);
        var item = await stale.Items.SingleAsync(item => item.Id == Key);
        await using (var other = new ItemContext(_directory, shown))
        {
            other.Remove(await other.Items.SingleAsync(item => item.Id == Key));
            await other.SaveChangesAsync();
        }

        item.Text = "changed";
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());

        AssertNames(error.Message, nameof(Item), Key.ToString(), shown);
        Assert.Equal(!shown, error.Message.Contains("{'Id'}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMissingRequiredValueNamesThePropertyAndTheKeyOnlyWhenAsked(bool shown)
    {
        await using var context = new ItemContext(_directory, shown);
        await context.Database.EnsureCreatedAsync();
        context.Add(new Item { Id = Key, Text = null! });

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        AssertNames(error.Message, "'Text'", Key.ToString(), shown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AValueThatDoesNotFitIsQuotedOnlyWhenAsked(bool shown)
    {
        var file = await SeedAsync(shown);
        await File.WriteAllTextAsync(file, $$"""{ "Id": {{Key}}, "Text": "t", "Count": "{{Secret}}" }""");

        var error = await ReadErrorAsync(shown);

        AssertNames(error, "'Count'", Secret, shown);
        Assert.Contains(Path.GetFileName(file), error, StringComparison.Ordinal);
        Assert.Contains("Int32", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeyThatBelongsToAnotherFileIsNamedOnlyWhenAsked(bool shown)
    {
        var file = await SeedAsync(shown);
        await File.WriteAllTextAsync(file, """{ "Id": 77088, "Text": "t", "Count": 1 }""");

        AssertNames(await ReadErrorAsync(shown), Path.GetFileName(file), "77088", shown);
    }

    [Fact]
    public async Task ADeletedRecordThatAnIndexOfAnEncryptedStoreHoldsIsNamedByItsFile()
    {
        await using (var seed = new EncryptedContext(_directory))
        {
            seed.AddRange(new Note { Id = "blue-door", Text = "first" }, new Note { Id = "other", Text = "second" });
            await seed.SaveChangesAsync();
        }

        string recordId, file;
        var options = new JsonColdStoreOptionsBuilder(_directory).UseFsyncOnWrite(false).UseEncryptionKey(EncryptionKey).Build();
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
        {
            var records = Directory.GetDirectories(_directory, "records", SearchOption.AllDirectories)
                .Single(folder => Directory.GetFiles(folder, "*.jcs").Length == 2);
            var entity = JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(Path.GetDirectoryName(records))!);
            var names = JsonColdStoreRecordNames.ForEntity(session.Options, entity);
            file = Directory.GetFiles(records, "*.jcs")
                .Select(path => Path.GetFileNameWithoutExtension(path))
                .Single(name => names.Id(name).Contains("blue-door", StringComparison.Ordinal));
            recordId = names.Id(file);
            // The record only: its index is left as it was.
            await session.Records.DeleteRecordAsync(entity, recordId);
        }

        await using var context = new EncryptedContext(_directory);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());

        Assert.Contains($"missing record '{file}'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(recordId, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(JsonColdStoreNameEncoder.EncodePathSegment(recordId), error.Message, StringComparison.Ordinal);
    }

    private static void AssertNames(string message, string always, string value, bool shown)
    {
        Assert.Contains(always, message, StringComparison.Ordinal);
        Assert.Equal(shown, message.Contains(value, StringComparison.Ordinal));
    }

    private async Task<string> SeedAsync(bool shown)
    {
        await using var context = new ItemContext(_directory, shown);
        await context.Database.EnsureCreatedAsync();
        context.Add(new Item { Id = Key, Text = "t", Count = 1 });
        await context.SaveChangesAsync();
        return Directory.GetFiles(_directory, Key + ".json", SearchOption.AllDirectories).Single();
    }

    private async Task<string> ReadErrorAsync(bool shown)
    {
        await using var context = new ItemContext(_directory, shown);
        return (await Assert.ThrowsAsync<InvalidDataException>(
            () => context.Items.AsNoTracking().ToListAsync())).Message;
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public required string Text { get; set; }

        public int Count { get; set; }
    }

    private sealed class ItemContext(string directory, bool shown) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options
                .UseJsonColdStoreDatabase(directory, store => store
                    .UseFsyncOnWrite(false)
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
                .EnableSensitiveDataLogging(shown);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
    }

    private static JsonColdStoreEncryptionKey EncryptionKey => JsonColdStoreEncryptionKey.FromBytes(new byte[32]);

    private sealed class Note
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }

    private sealed class EncryptedContext(string directory) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false).UseEncryptionKey(EncryptionKey));

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Note>().HasIndex(note => note.Text);
    }
}
