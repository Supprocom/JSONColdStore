using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A key is in a message only with EnableSensitiveDataLogging. The type and the key's property are always named.</summary>
public sealed class JsonColdStoreSensitiveDataTests : IDisposable
{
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
    public async Task ASaveOfADeletedRecordNamesTheKeyOnlyWhenAsked(bool shown)
    {
        await using (var seed = new ItemContext(_directory, shown))
        {
            seed.Add(new Item { Id = 40417, Text = "t", Stamp = 1 });
            await seed.SaveChangesAsync();
        }

        await using var stale = new ItemContext(_directory, shown);
        var item = await stale.Items.SingleAsync(item => item.Id == 40417);
        await using (var other = new ItemContext(_directory, shown))
        {
            other.Remove(await other.Items.SingleAsync(item => item.Id == 40417));
            await other.SaveChangesAsync();
        }

        item.Text = "changed";
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());

        Assert.Contains(nameof(Item), error.Message, StringComparison.Ordinal);
        Assert.Equal(shown, error.Message.Contains("40417", StringComparison.Ordinal));
        Assert.Equal(!shown, error.Message.Contains("{'Id'}", StringComparison.Ordinal));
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

    private sealed class Item
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";

        public int Stamp { get; set; }
    }

    private sealed class ItemContext(string directory, bool shown) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options
                .UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false))
                .EnableSensitiveDataLogging(shown);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().Property(item => item.Stamp).IsConcurrencyToken();
        }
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
