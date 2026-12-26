using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Shared-type entities: a class added under a name, and a dictionary type.
public sealed class JsonColdStoreSharedTypeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jcs-shared-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public class Part
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class Db(string directory) : DbContext
    {
        public DbSet<Part> Parts => Set<Part>("Parts");

        public DbSet<Part> Spares => Set<Part>("Spares");

        public DbSet<Dictionary<string, object>> Bags => Set<Dictionary<string, object>>("Bag");

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.SharedTypeEntity<Part>("Parts").HasQueryFilter(part => part.Name != "hidden");
            model.SharedTypeEntity<Part>("Spares");
            model.SharedTypeEntity<Dictionary<string, object>>("Bag", bag =>
            {
                bag.IndexerProperty<int>("Id");
                bag.IndexerProperty<string>("Name");
                bag.HasKey("Id");
            });
        }
    }

    [Fact]
    public async Task AClassUnderANameIsReadChangedAndVerified()
    {
        await using (var context = new Db(_directory))
        {
            context.Parts.Add(new Part { Id = 1, Name = "wheel" });
            context.Parts.Add(new Part { Id = 2, Name = "hidden" });
            context.Spares.Add(new Part { Id = 1, Name = "tube" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(_directory))
        {
            var part = Assert.Single(await context.Parts.ToListAsync());
            Assert.Equal("wheel", part.Name);
            Assert.Equal("tube", Assert.Single(await context.Spares.ToListAsync()).Name);
            Assert.Equal(2, await context.Parts.IgnoreQueryFilters().CountAsync());
            Assert.Same(part, await context.Parts.FirstAsync(value => value.Name == "wheel"));
            Assert.Same(part, await context.Parts.FindAsync(1));
            part.Name = "rim";
            await context.SaveChangesAsync();
        }

        await using var read = new Db(_directory);
        Assert.Equal("rim", Assert.Single(await read.Parts.ToListAsync()).Name);
        Assert.Equal("tube", Assert.Single(await read.Spares.ToListAsync()).Name);
        Assert.Equal(3, (await read.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    // The rows of a shared type are one document in the old layout.
    [Fact]
    public async Task TheOldRowsDocumentIsNotReadOnceForEverySavedRow()
    {
        Assert.Equal(await OpensOfTheRowsDocumentAsync(1), await OpensOfTheRowsDocumentAsync(5));
    }

    private async Task<int> OpensOfTheRowsDocumentAsync(int saved)
    {
        var directory = Path.Combine(_directory, "old-" + saved);
        Directory.CreateDirectory(Path.Combine(directory, "Bag"));
        var rows = string.Join(",", Enumerable.Range(1, 5).Select(id => $$"""{"Id":{{id}},"Name":"old"}"""));
        await File.WriteAllTextAsync(Path.Combine(directory, "Bag", "_rows.json"), $"[{rows}]");
        await using var context = new Db(directory);
        for (var id = 1; id <= saved; id++)
            context.Bags.Update(new Dictionary<string, object> { ["Id"] = id, ["Name"] = "new" });

        var opens = 0;
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = path =>
        {
            if (path.EndsWith("_rows.json", StringComparison.Ordinal))
                Interlocked.Increment(ref opens);
        };
        try
        {
            await context.SaveChangesAsync();
        }
        finally
        {
            JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = null;
        }

        return opens;
    }

    [Fact]
    public async Task OldRowsOfAClassUnderANameAreRefused()
    {
        var folder = Path.Combine(_directory, "Parts");
        Directory.CreateDirectory(folder);
        var rows = Path.Combine(folder, "_rows.json");
        await File.WriteAllTextAsync(rows, """[{"Id":1,"Name":"old"}]""");

        await using var context = new Db(_directory);
        context.Spares.Add(new Part { Id = 1, Name = "tube" });
        var error = await Assert.ThrowsAnyAsync<NotSupportedException>(() => context.SaveChangesAsync());

        Assert.Contains("'Parts'", error.Message, StringComparison.Ordinal);
        Assert.Equal("""[{"Id":1,"Name":"old"}]""", await File.ReadAllTextAsync(rows));
        var records = Path.Combine(_directory, "entities");
        Assert.False(Directory.Exists(records) && Directory.EnumerateFiles(records, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task ADictionaryTypeIsReadChangedAndRemoved()
    {
        await using (var context = new Db(_directory))
        {
            context.Bags.Add(new Dictionary<string, object> { ["Id"] = 1, ["Name"] = "one" });
            context.Bags.Add(new Dictionary<string, object> { ["Id"] = 2, ["Name"] = "two" });
            await context.SaveChangesAsync();
        }

        await using (var context = new Db(_directory))
        {
            var one = Assert.Single(await context.Bags.Where(bag => (string)bag["Name"] == "one").ToListAsync());
            Assert.Equal(1, one["Id"]);
            one["Name"] = "first";
            context.Bags.Remove((await context.Bags.FindAsync(2))!);
            await context.SaveChangesAsync();
        }

        await using var read = new Db(_directory);
        Assert.Equal("first", Assert.Single(await read.Bags.ToListAsync())["Name"]);
        Assert.Equal(1, (await read.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }
}
