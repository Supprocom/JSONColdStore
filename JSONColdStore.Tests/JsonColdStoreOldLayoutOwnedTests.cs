using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A record of the old layout holds its owned objects inside itself. They are kept when its file goes.
public sealed class JsonColdStoreOldLayoutOwnedTests
{
    private const string OldOrder = """
        {"Id":1,"Other":7,"Ship":{"City":"Zagreb"},"Bill":{"City":"Split"},"Lines":[{"Text":"one"},{"Text":"two"}]}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportingKeepsTheOwnedObjects(bool encrypted)
    {
        var directory = NewDirectory();
        var file = await WriteOldFile(directory);

        await using (var context = new OwnedContext(directory, encrypted))
            await context.Database.EnsureCreatedAsync();

        Assert.False(File.Exists(file));
        Assert.Equal(5, Records(directory).Length);
        if (!encrypted)
            AssertOwnedValues(directory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingOverAnOldRecordKeepsTheOwnedObjects(bool encrypted)
    {
        var directory = NewDirectory();
        var file = await WriteOldFile(directory);

        await using (var context = new OwnedContext(directory, encrypted))
        {
            context.Update(new Order { Id = 1, Other = 8 });
            await context.SaveChangesAsync();
        }

        Assert.False(File.Exists(file));
        Assert.Equal(5, Records(directory).Length);
        if (!encrypted)
            AssertOwnedValues(directory);
    }

    // As a killed import leaves it: the owner has its record, the old file is still there.
    [Fact]
    public async Task ImportingAgainAfterAStopKeepsTheOwnedObjects()
    {
        var directory = NewDirectory();
        await using (var context = new OwnedContext(directory, encrypted: false))
        {
            context.Add(new Order { Id = 1, Other = 7 });
            await context.SaveChangesAsync();
        }

        var file = await WriteOldFile(directory);
        await using (var context = new OwnedContext(directory, encrypted: false))
            await context.Database.EnsureCreatedAsync();

        Assert.False(File.Exists(file));
        Assert.Equal(5, Records(directory).Length);
        AssertOwnedValues(directory);
    }

    private static void AssertOwnedValues(string directory)
    {
        var options = new JsonColdStoreOptionsBuilder(directory).Build();
        var all = string.Concat(Records(directory).Select(path =>
            Encoding.UTF8.GetString(JsonColdStorePayloadCodec.DecodeDocument(File.ReadAllBytes(path), options, default))));
        foreach (var value in new[] { "Zagreb", "Split", "one", "two" })
            Assert.Contains(value, all, StringComparison.Ordinal);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-old-owned-tests", Guid.NewGuid().ToString("N"));

    private static async Task<string> WriteOldFile(string directory)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, nameof(Order))).FullName;
        var file = Path.Combine(folder, "1.json");
        await File.WriteAllTextAsync(file, OldOrder);
        return file;
    }

    private static string[] Records(string directory) =>
        Directory.GetFiles(directory, "*.jcs", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "records")
            .ToArray();

    public sealed class Address
    {
        public string City { get; set; } = "";
    }

    public sealed class Line
    {
        public string Text { get; set; } = "";
    }

    public sealed class Order
    {
        public int Id { get; set; }

        public int Other { get; set; }

        public Address? Ship { get; set; }

        public Address? Bill { get; set; }

        public List<Line> Lines { get; set; } = [];
    }

    private sealed class OwnedContext(string directory, bool encrypted) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Order>(order =>
            {
                order.Property(o => o.Id).ValueGeneratedNever();
                order.OwnsOne(o => o.Ship);
                order.OwnsOne(o => o.Bill);
                order.OwnsMany(o => o.Lines);
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                if (encrypted)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
            });
    }
}
