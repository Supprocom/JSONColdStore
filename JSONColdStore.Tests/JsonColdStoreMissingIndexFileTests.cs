using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// An index file that is gone (the store came out of Git without its indexes) is built whole by the
/// next write, in the same journal entry, or the write is refused. It never starts again with one row.
/// </summary>
public sealed class JsonColdStoreMissingIndexFileTests
{
    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public sealed class Uq
    {
        public string Id { get; set; } = "";
        public string Code { get; set; } = "";
    }

    public sealed class Fresh
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class Db(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();
        public DbSet<Uq> Uqs => Set<Uq>();
        public DbSet<Fresh> Fresh => Set<Fresh>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Tag);
                entity.HasIndex(value => value.Text);
            });
            modelBuilder.Entity<Uq>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Code).IsUnique();
            });
            modelBuilder.Entity<Fresh>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.HasIndex(value => value.Name);
            });
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false)).EnableSensitiveDataLogging();
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-missing-index-tests", Guid.NewGuid().ToString("N"));

    private static string IndexFile(string directory, Type entity, string property) =>
        Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entity.FullName!),
            "indexes",
            JsonColdStoreNameEncoder.EncodePathSegment(property) + ".json");

    /// <summary>Six items (tag "t") and six uniques (c0..c5), all indexes intact.</summary>
    private static async Task<string> SeedAsync()
    {
        var directory = NewDirectory();
        await using var db = new Db(directory);
        for (var i = 0; i < 6; i++)
        {
            db.Items.Add(new Item { Id = "i" + i, Tag = "t", Text = "x" + i });
            db.Uqs.Add(new Uq { Id = "u" + i, Code = "c" + i });
        }

        await db.SaveChangesAsync();
        return directory;
    }

    /// <summary>The bucket key to record ids of an index file, read as it is on disk.</summary>
    private static SortedDictionary<string, string> Buckets(string file)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var bucket in document.RootElement.GetProperty("buckets").EnumerateObject())
        {
            result[bucket.Name] = string.Join(",", bucket.Value.EnumerateArray().Select(id => id.GetString()).Order(StringComparer.Ordinal));
        }

        return result;
    }

    private static string AllIds(string file) =>
        string.Join(",", Buckets(file).Values.SelectMany(ids => ids.Split(',')).Order(StringComparer.Ordinal));

    private const string SixTagged = "i0,i1,i2,i3,i4,i5";

    [Fact]
    public async Task AddingARecordBuildsTheMissingIndexWhole()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            db.Items.Add(new Item { Id = "i6", Tag = "t", Text = "new" });
            await db.SaveChangesAsync();
        }

        Assert.Equal(SixTagged + ",i6", AllIds(file));
        Assert.Equal(SixTagged + ",i6", Buckets(file)["t"]);
    }

    [Fact]
    public async Task ChangingAnIndexedValueBuildsTheMissingIndexWhole()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            var item = (await db.Items.FindAsync("i2"))!;
            item.Tag = "moved";
            await db.SaveChangesAsync();
        }

        Assert.Equal("i0,i1,i3,i4,i5", Buckets(file)["t"]);
        Assert.Equal("i2", Buckets(file)["moved"]);
    }

    [Fact]
    public async Task DeletingARecordBuildsTheMissingIndexWhole()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            var item = (await db.Items.FindAsync("i2"))!;
            db.Items.Remove(item);
            await db.SaveChangesAsync();
        }

        Assert.True(File.Exists(file));
        Assert.Equal("i0,i1,i3,i4,i5", AllIds(file));
    }

    [Fact]
    public async Task DeletingTheOnlyRecordLeavesAnEmptyButPresentIndex()
    {
        var directory = NewDirectory();
        await using (var db = new Db(directory))
        {
            db.Items.Add(new Item { Id = "only", Tag = "t", Text = "x" });
            await db.SaveChangesAsync();
        }

        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);
        await using (var db = new Db(directory))
        {
            db.Items.Remove((await db.Items.FindAsync("only"))!);
            await db.SaveChangesAsync();
        }

        Assert.Empty(Buckets(file));
    }

    [Fact]
    public async Task ExecuteUpdateBuildsTheMissingIndexWhole()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            var selected = new[] { "i1", "i3" };
            var rows = await db.Items
                .Where(value => selected.Contains(value.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Tag, "u"));
            Assert.Equal(2, rows);
        }

        Assert.Equal("i0,i2,i4,i5", Buckets(file)["t"]);
        Assert.Equal("i1,i3", Buckets(file)["u"]);
    }

    [Fact]
    public async Task AnExplicitTransactionBuildsTheMissingIndexWhole()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            db.Items.Add(new Item { Id = "i6", Tag = "t", Text = "new" });
            await db.SaveChangesAsync();
            db.Items.Remove((await db.Items.FindAsync("i0"))!);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal("i1,i2,i3,i4,i5,i6", Buckets(file)["t"]);
    }

    [Fact]
    public async Task SeveralMissingIndexesAreBuiltTogether()
    {
        var directory = await SeedAsync();
        var tag = IndexFile(directory, typeof(Item), "Tag");
        var text = IndexFile(directory, typeof(Item), "Text");
        File.Delete(tag);
        File.Delete(text);

        await using (var db = new Db(directory))
        {
            db.Items.Add(new Item { Id = "i6", Tag = "t", Text = "new" });
            await db.SaveChangesAsync();
        }

        Assert.Equal(SixTagged + ",i6", AllIds(tag));
        Assert.Equal(SixTagged + ",i6", AllIds(text));
    }

    [Fact]
    public async Task AMissingUniqueIndexIsBuiltAndStillEnforced()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Uq), "Code");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            db.Uqs.Add(new Uq { Id = "u6", Code = "c6" });
            await db.SaveChangesAsync();
        }

        Assert.Equal("u0,u1,u2,u3,u4,u5,u6", AllIds(file));
        await using (var db = new Db(directory))
        {
            db.Uqs.Add(new Uq { Id = "u7", Code = "c0" });
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            Assert.Contains("unique", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("u0,u1,u2,u3,u4,u5,u6", AllIds(file));
    }

    [Fact]
    public async Task ADuplicateAgainstAMissingUniqueIndexIsRefusedAndNothingIsWritten()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Uq), "Code");
        File.Delete(file);

        await using (var db = new Db(directory))
        {
            db.Uqs.Add(new Uq { Id = "u9", Code = "c0" });
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            Assert.Contains("unique", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.False(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(typeof(Uq).FullName!),
            "records",
            "u9.json")));
    }

    [Fact]
    public async Task ARecordsDuplicatesAreRefusedWhenAMissingUniqueIndexIsBuilt()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Uq), "Code");
        File.Delete(file);
        var record = Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(typeof(Uq).FullName!),
            "records",
            "u1.json");
        File.WriteAllText(record, File.ReadAllText(record).Replace("\"c1\"", "\"c0\"", StringComparison.Ordinal));

        await using (var db = new Db(directory))
        {
            db.Uqs.Add(new Uq { Id = "u6", Code = "c6" });
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            // Without the store's folder, whose random name may hold the value.
            Assert.Contains("c0", exception.Message.Replace(directory, "", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task ANewEntityWithoutRecordsHasNoIndexFileYetAndTheFirstSaveCreatesIt()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Fresh), "Name");
        Assert.False(File.Exists(file));

        await using (var db = new Db(directory))
        {
            db.Fresh.Add(new Fresh { Id = "f1", Name = "n" });
            await db.SaveChangesAsync();
        }

        Assert.Equal("f1", AllIds(file));
    }

    [Fact]
    public async Task ImportingLegacyRecordsIntoAStoreWithAMissingIndexKeepsEveryRow()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Item), "Tag");
        File.Delete(file);
        var legacy = Path.Combine(directory, nameof(Item));
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(
            Path.Combine(legacy, "i9.json"),
            JsonSerializer.Serialize(new Item { Id = "i9", Tag = "t", Text = "legacy" }));

        await using (var db = new Db(directory))
        {
            db.Database.EnsureCreated();
        }

        Assert.Equal(SixTagged + ",i9", AllIds(file));
    }

    [Fact]
    public async Task RecordsOnlyInTheOldLayoutAreInTheBuiltIndexToo()
    {
        var directory = await SeedAsync();
        var file = IndexFile(directory, typeof(Fresh), "Name");
        var legacy = Path.Combine(directory, nameof(Fresh));
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(
            Path.Combine(legacy, "f9.json"),
            JsonSerializer.Serialize(new Fresh { Id = "f9", Name = "n" }));

        await using (var db = new Db(directory))
        {
            db.Fresh.Add(new Fresh { Id = "f1", Name = "n" });
            await db.SaveChangesAsync();
        }

        Assert.Equal("f1,f9", AllIds(file));
    }
}
