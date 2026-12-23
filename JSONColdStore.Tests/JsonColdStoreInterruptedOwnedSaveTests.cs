using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// A save that stopped after its records were in place, with an owned class that is owned twice and with a record
/// that the class no longer fits: the next writer opens the store.
/// </summary>
public sealed class JsonColdStoreInterruptedOwnedSaveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheNextWriterFinishesASaveWithAClassOwnedTwice(bool encrypted)
    {
        var directory = NewDirectory();
        await Save(directory, encrypted: false, 1);
        await Stop(directory, 2);
        WrapFor(directory, encrypted);

        await Save(directory, encrypted, 3);

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Empty(FilesUnder(directory, "_transactions", "failed"));
        await using var context = new OwnedContext(directory, encrypted);
        var result = await context.Database.VerifyJsonColdStoreAsync();
        Assert.Equal(9, result.VerifiedRecords);
        Assert.Equal(2, result.VerifiedIndexes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveWithARecordThatNoLongerFitsItsClassIsSetAsideAndTheStoreOpens(bool encrypted)
    {
        var directory = NewDirectory();
        await Save(directory, encrypted: false, 1);
        var records = await Stop(directory, 2);
        var order = Assert.Single(records, path => path.Contains(Encoded("Order"), StringComparison.Ordinal));
        var changed = JsonColdStorePayloadCodec.Encode(
            """{"Id":2,"Other":7}"""u8.ToArray(),
            new JsonColdStoreOptionsBuilder(directory).Build());
        await File.WriteAllBytesAsync(order, changed);
        WrapFor(directory, encrypted);

        await Save(directory, encrypted, 3);

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Single(FilesUnder(directory, "_transactions", "failed"));
        // With a key the store is converted at this opening, which rewrites the record under another name.
        if (!encrypted)
            Assert.Equal(changed, await File.ReadAllBytesAsync(order));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveWhoseClassThrowsWhileIndexedIsSetAsideWithTheRecordNamed(bool encrypted)
    {
        var directory = NewDirectory();
        await Save(directory, encrypted: false, 1);
        await Stop(directory, 2);
        WrapFor(directory, encrypted);

        // The next writer opens with a class whose indexed getter refuses the value that is stored.
        Order.Refused = "o2";
        try
        {
            await Save(directory, encrypted, 3);
        }
        finally
        {
            Order.Refused = null;
        }

        Assert.Empty(FilesUnder(directory, "_transactions", "pending"));
        Assert.Single(FilesUnder(directory, "_transactions", "failed"));
        // With a key the event lines are bound to their file; the set aside pending file above is what is checked then.
        if (!encrypted)
        {
            var events = string.Concat(FilesUnder(directory, "_events").Select(File.ReadAllText));
            Assert.Contains("run the index rebuild", events);
        }

        await using var context = new OwnedContext(directory, encrypted);
        await context.Database.RebuildJsonColdStoreIndexesAsync<Order>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildingPutsBackTheIndexOfAClassOwnedTwice(bool encrypted)
    {
        var directory = NewDirectory();
        await Save(directory, encrypted, 1);
        await Save(directory, encrypted, 2);

        // Without a key the index on the owned class is taken away, so that only the rebuild can bring it back.
        if (!encrypted)
            DeleteOwnedIndex(directory);
        await using (var context = new OwnedContext(directory, encrypted))
        {
            Assert.Equal(4, await context.Database.RebuildJsonColdStoreIndexesAsync<Address>());
            Assert.Equal(2, (await context.Database.VerifyJsonColdStoreAsync()).VerifiedIndexes);
        }

        if (!encrypted)
            DeleteOwnedIndex(directory);
        await using (var context = new OwnedContext(directory, encrypted))
        {
            Assert.Equal(6, await context.Database.RebuildJsonColdStoreIndexesAsync());
            Assert.Equal(2, (await context.Database.VerifyJsonColdStoreAsync()).VerifiedIndexes);
        }
    }

    private static void DeleteOwnedIndex(string directory) =>
        File.Delete(Assert.Single(
            FilesUnder(directory, "entities"),
            path => Path.GetFileName(Path.GetDirectoryName(path)) == "indexes"
                && !path.Contains(Encoded("Order") + Path.DirectorySeparatorChar, StringComparison.Ordinal)));

    private static void WrapFor(string directory, bool encrypted) =>
        JsonColdStoreInterruptedSaveTests.AsWrittenBy0131(
            directory,
            encrypted ? JsonColdStoreInterruptedSaveTests.Mode.Encrypted : JsonColdStoreInterruptedSaveTests.Mode.Plain);

    private static string Encoded(string entity) =>
        JsonColdStoreRecordStore.GetRecordPathSegments("JSONColdStore.Tests.JsonColdStoreInterruptedOwnedSaveTests+" + entity, "1")[1];

    private static async Task Save(string directory, bool encrypted, int id)
    {
        await using var context = new OwnedContext(directory, encrypted);
        context.Orders.Add(new Order
        {
            Id = id,
            Other = "o" + id,
            Ship = new Address { City = "ship" + id },
            Bill = new Address { City = "bill" + id },
        });
        await context.SaveChangesAsync();
    }

    // A whole save, then the index files of before it and a pending file for each of its records.
    private static async Task<string[]> Stop(string directory, int id)
    {
        var records = FilesUnder(directory, "entities").Where(IsRecord).ToHashSet(StringComparer.Ordinal);
        var indexes = FilesUnder(directory, "entities").Where(path => !IsRecord(path))
            .ToDictionary(path => path, File.ReadAllBytes);
        await Save(directory, encrypted: false, id);
        var written = FilesUnder(directory, "entities").Where(path => IsRecord(path) && !records.Contains(path)).ToArray();
        Assert.Equal(3, written.Length);

        foreach (var (path, bytes) in indexes)
            await File.WriteAllBytesAsync(path, bytes);

        foreach (var record in written)
        {
            var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(
                Path.GetRelativePath(directory, record).Split(Path.DirectorySeparatorChar),
                (int)new FileInfo(record).Length);
            var json = JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var pending = Path.Combine([directory, .. JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId)]);
            Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
            await File.WriteAllBytesAsync(pending, json);
        }

        return written;
    }

    private static bool IsRecord(string path) => path.EndsWith(".jcs", StringComparison.Ordinal);

    private static string[] FilesUnder(string directory, params string[] segments)
    {
        var folder = Path.Combine([directory, .. segments]);
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-interrupted-owned-tests", Guid.NewGuid().ToString("N"));

    private static void Configure(JsonColdStoreOptionsBuilder store, bool encrypted)
    {
        store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
        if (encrypted)
            store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
    }

    public sealed class Address
    {
        public string City { get; set; } = "";
    }

    public sealed class Order
    {
        public int Id { get; set; }

        public static string? Refused { get; set; }

        private string other = "";

        public string Other
        {
            get => other == Refused ? throw new ApplicationException("refused") : other;
            set => other = value;
        }

        public Address Ship { get; set; } = new();

        public Address Bill { get; set; } = new();
    }

    private sealed class OwnedContext(string directory, bool encrypted) : DbContext
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => Configure(store, encrypted));

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Order>(order =>
            {
                order.Property(o => o.Id).ValueGeneratedNever();
                order.HasIndex(o => o.Other);
                order.OwnsOne(o => o.Ship, ship => ship.HasIndex(a => a.City));
                order.OwnsOne(o => o.Bill);
            });
    }
}
