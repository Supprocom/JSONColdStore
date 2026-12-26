using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A plain store promises hand-editable files: a record changed, added or deleted by hand is never silently left
// out of a query, and no save erases such a change without a word.
public sealed class JsonColdStoreHandEditTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "hand-edits", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        JsonColdStoreRecordWatch.Forget(_directory);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task AnIndexedValueChangedByHandIsFoundByItsNewValue()
    {
        await SeedAsync();
        Edit("a", "\"OLD\"", "\"NEW\"");

        await using var context = Open();
        Assert.Equal("a", Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync()).Id);
        Assert.Equal("b", Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync()).Id);
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AQueryWritesNothingAndTheNextSaveBringsTheIndexInLine()
    {
        await SeedAsync();
        Edit("a", "\"OLD\"", "\"NEW\"");
        var before = Files();

        await using (var context = Open())
            Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync());

        Assert.Equal(before, Files());

        await using (var context = Open())
        {
            context.Items.Add(new Item { Id = "c", Tag = "OTHER", Code = "3" });
            await context.SaveChangesAsync();
        }

        await using (var context = Open())
        {
            Assert.Equal("a", Assert.Single(await context.Database.ReadJsonColdStoreIndexAsync<Item>(nameof(Item.Tag), "NEW")).Id);
            await context.Database.VerifyJsonColdStoreAsync();
        }
    }

    [Fact]
    public async Task AUniqueValueChangedByHandIsTakenAndItsOldValueIsFree()
    {
        await SeedAsync();
        Edit("a", "\"1\"", "\"9\"");

        await using (var context = Open())
        {
            context.Items.Add(new Item { Id = "c", Tag = "x", Code = "9" });
            await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        }

        await using (var context = Open())
        {
            context.Items.Add(new Item { Id = "d", Tag = "x", Code = "1" });
            await context.SaveChangesAsync();
            await context.Database.VerifyJsonColdStoreAsync();
        }
    }

    [Fact]
    public async Task TwoHandEditsWithOneUniqueValueStayReadableAndVerifyNamesBothFiles()
    {
        await SeedAsync();
        Edit("a", "\"1\"", "\"7\"");
        Edit("b", "\"2\"", "\"7\"");

        await using var context = Open();
        Assert.Equal(2, (await context.Items.AsNoTracking().Where(x => x.Code == "7").ToListAsync()).Count);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());
        Assert.Contains(RecordPath("a"), exception.Message);
        Assert.Contains(RecordPath("b"), exception.Message);
    }

    [Fact]
    public async Task AForeignKeyChangedByHandMovesTheRecord()
    {
        await SeedAsync();
        Edit("k", "\"a\"", "\"b\"");

        await using var context = Open();
        Assert.Single(await context.Children.AsNoTracking().Where(x => x.ItemId == "b").ToListAsync());
        Assert.Empty(await context.Children.AsNoTracking().Where(x => x.ItemId == "a").ToListAsync());
        var items = await context.Items.AsNoTracking().Include(x => x.Children).ToListAsync();
        Assert.Single(items.Single(x => x.Id == "b").Children);
    }

    [Fact]
    public async Task ARecordFileAddedByHandIsFound()
    {
        await SeedAsync();
        File.WriteAllText(
            Path.Combine(Path.GetDirectoryName(RecordPath("a"))!, "n.json"),
            "{ \"Id\": \"n\", \"Tag\": \"NEW\", \"Code\": \"5\" }");

        await using var context = Open();
        Assert.Equal("n", Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync()).Id);
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task ARecordFileDeletedByHandLeavesIndexesHashesAndStampsAtTheNextSave()
    {
        await SeedAsync();
        var stamps = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(RecordPath("a"))!)!, "stamps.json");
        File.Delete(RecordPath("a"));

        await using var context = Open();
        Assert.Equal("b", Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync()).Id);
        await context.Database.VerifyJsonColdStoreAsync();

        context.Items.Add(new Item { Id = "c", Tag = "x", Code = "1" });
        await context.SaveChangesAsync();
        Assert.DoesNotContain("\"a\"", File.ReadAllText(stamps));
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task ACopiedStoreWhoseTimesAreAllNewReadsAsBefore()
    {
        await SeedAsync();
        foreach (var file in Directory.GetFiles(_directory, "*.json", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));

        await using var context = Open();
        Assert.Equal(2, (await context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync()).Count);
        context.Items.Add(new Item { Id = "c", Tag = "x", Code = "3" });
        await context.SaveChangesAsync();
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task ASaveDoesNotWriteOverAnEditMadeSinceTheRecordWasRead()
    {
        await SeedAsync();
        await using var context = Open();
        var item = await context.Items.SingleAsync(x => x.Id == "a");
        Edit("a", "\"OLD\"", "\"NEW\"");
        item.Code = "8";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Contains("\"NEW\"", File.ReadAllText(RecordPath("a")));
    }

    [Fact]
    public async Task ASaveDoesNotWriteOverAnEditThatAnotherSaveHasTakenIn()
    {
        await SeedAsync();
        await using var first = Open();
        var item = await first.Items.SingleAsync(x => x.Id == "a");
        Edit("a", "\"OLD\"", "\"NEW\"");
        await using (var second = Open())
        {
            second.Items.Add(new Item { Id = "c", Tag = "x", Code = "3" });
            await second.SaveChangesAsync();
        }

        item.Code = "8";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
    }

    [Fact]
    public async Task TwoContextsWithoutAHandEditSaveAsBefore()
    {
        await SeedAsync();
        await using var first = Open();
        var item = await first.Items.SingleAsync(x => x.Id == "a");
        await using (var second = Open())
        {
            (await second.Items.SingleAsync(x => x.Id == "a")).Code = "6";
            await second.SaveChangesAsync();
        }

        // Without concurrency tokens the last save wins, as it did: the library's own write is no hand edit.
        item.Tag = "LAST";
        await first.SaveChangesAsync();
        item.Tag = "AGAIN";
        await first.SaveChangesAsync();
        await first.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AnEditWhileATransactionIsOpenIsNotOverwrittenByItsCommit()
    {
        await SeedAsync();
        await using var context = Open();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var item = await context.Items.SingleAsync(x => x.Id == "a");
        item.Code = "8";
        await context.SaveChangesAsync();
        Edit("a", "\"OLD\"", "\"NEW\"");

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => transaction.CommitAsync());

        Assert.Contains("\"NEW\"", File.ReadAllText(RecordPath("a")));
    }

    [Fact]
    public async Task AFileInAnotherEncodingIsRefusedByName()
    {
        await SeedAsync();
        File.WriteAllBytes(RecordPath("a"), Encoding.Latin1.GetBytes("{ \"Id\": \"a\", \"Tag\": \"é\", \"Code\": \"1\" }"));

        await using var context = Open();
        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync());

        Assert.Contains("a.json", exception.ToString());
        Assert.Contains("Save it as UTF-8", exception.ToString());
    }

    [Fact]
    public async Task AHalfWrittenFileIsReadAgainUntilItIsWhole()
    {
        await SeedAsync();
        var path = RecordPath("a");
        File.WriteAllText(path, "{ \"Id\": \"a\", \"Ta");
        var finish = Task.Run(async () =>
        {
            await Task.Delay(300);
            File.WriteAllText(path, "{ \"Id\": \"a\", \"Tag\": \"NEW\", \"Code\": \"1\" }");
        });

        await using var context = Open();
        var found = await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync();
        await finish;

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreWithoutStampsGetsThemFromTheFirstSave(bool edited)
    {
        await SeedAsync();
        foreach (var file in Directory.GetFiles(_directory, "stamps.json", SearchOption.AllDirectories))
            File.Delete(file);
        if (edited)
            Edit("a", "\"OLD\"", "\"NEW\"");

        await using var context = Open();
        var expected = edited ? 1 : 2;
        Assert.Equal(expected, (await context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync()).Count);
        context.Items.Add(new Item { Id = "c", Tag = "x", Code = "3" });
        await context.SaveChangesAsync();

        var stamps = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(RecordPath("a"))!)!, "stamps.json"));
        Assert.Contains("\"a\"", stamps);
        Assert.Contains("\"b\"", stamps);
        Assert.Equal(expected, (await context.Items.AsNoTracking().Where(x => x.Tag == "OLD").ToListAsync()).Count);
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AStoreNobodyEditedIsNotWrittenByQueriesOrEmptySaves()
    {
        await SeedAsync();
        var before = Files();

        await using var context = Open();
        Assert.Equal(2, (await context.Items.Where(x => x.Tag == "OLD").ToListAsync()).Count);
        Assert.Equal("a", Assert.Single(await context.Items.Where(x => x.Code == "1").ToListAsync()).Id);
        Assert.Single(await context.Children.Where(x => x.ItemId == "a").ToListAsync());
        await context.SaveChangesAsync();

        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task AWatchedFolderSeesAnEditMadeAfterItsFirstUse()
    {
        JsonColdStoreRecordWatch.LimitForTests.Value = 0;
        await SeedAsync();
        await using var context = Open();
        Assert.Empty(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync());

        Edit("a", "\"OLD\"", "\"NEW\"");

        // The notification arrives on another thread.
        var found = new List<Item>();
        for (var attempt = 0; attempt < 100 && found.Count == 0; attempt++)
        {
            await Task.Delay(100);
            found = await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync();
        }

        Assert.Equal("a", Assert.Single(found).Id);
    }

    [Fact]
    public async Task AQueryForSeveralValuesLooksAtTheRecordsOnce()
    {
        await SeedAsync();
        Edit("a", "\"OLD\"", "\"NEW\"");
        await using var context = Open();
        var tags = new List<string> { "OLD", "NEW", "NONE", "OTHER" };
        var looks = new List<string>();
        JsonColdStoreRecordWatch.LooksForTests.Value = looks;

        var found = await context.Items.AsNoTracking().Where(x => tags.Contains(x.Tag)).ToListAsync();

        Assert.Equal(2, found.Count);
        Assert.Equal(typeof(Item).FullName, Assert.Single(looks));
    }

    [Fact]
    public async Task ASaveTakesInTheEditsOfItsOwnTypesOnly()
    {
        await SeedAsync();
        Edit("k", "\"a\"", "\"b\"");
        var indexes = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(RecordPath("k"))!)!, "indexes");
        var before = Text(indexes);

        await using (var context = Open())
        {
            context.Items.Add(new Item { Id = "c", Tag = "x", Code = "3" });
            await context.SaveChangesAsync();
        }

        Assert.Equal(before, Text(indexes));
        await using (var context = Open())
        {
            Assert.Single(await context.Children.AsNoTracking().Where(x => x.ItemId == "b").ToListAsync());
            context.Children.Add(new Child { Id = "m", ItemId = "c" });
            await context.SaveChangesAsync();
        }

        Assert.NotEqual(before, Text(indexes));
        await using (var context = Open())
        {
            Assert.Equal("k", Assert.Single(
                await context.Database.ReadJsonColdStoreIndexAsync<Child>(nameof(Child.ItemId), "b")).Id);
            await context.Database.VerifyJsonColdStoreAsync();
        }

        static string Text(string directory) => string.Join('\n', Directory
            .EnumerateFiles(directory)
            .Order(StringComparer.Ordinal)
            .Select(file => File.ReadAllText(file)));
    }

    [Fact]
    public async Task AWatchedStoreThatIsReplacedByACopyUnderItsNameIsLookedAtAgain()
    {
        // Windows doesn't let a watched folder's parent be renamed.
        if (!OperatingSystem.IsLinux())
            return;

        JsonColdStoreRecordWatch.LimitForTests.Value = 0;
        await SeedAsync();
        await using (var context = Open())
            Assert.Empty(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync());

        var away = _directory + "-away";
        Directory.Move(_directory, away);
        try
        {
            foreach (var file in Directory.EnumerateFiles(away, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(_directory, Path.GetRelativePath(away, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }

            Edit("a", "\"OLD\"", "\"NEW\"");

            // At once: no notification tells of this, the folder itself does.
            await using var context = Open();
            Assert.Equal("a", Assert.Single(await context.Items.AsNoTracking().Where(x => x.Tag == "NEW").ToListAsync()).Id);
        }
        finally
        {
            Directory.Delete(away, recursive: true);
        }
    }

    private async Task SeedAsync()
    {
        await using var context = Open();
        context.Items.Add(new Item { Id = "a", Tag = "OLD", Code = "1" });
        context.Items.Add(new Item { Id = "b", Tag = "OLD", Code = "2" });
        context.Children.Add(new Child { Id = "k", ItemId = "a" });
        await context.SaveChangesAsync();
    }

    private Db Open() => new(_directory);

    private string RecordPath(string id)
    {
        var folder = Path.Combine(
            _directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(typeof(Item).FullName!),
            "records");
        if (id == "k")
        {
            folder = Path.Combine(
                _directory,
                "entities",
                JsonColdStoreNameEncoder.EncodePathSegment(typeof(Child).FullName!),
                "records");
        }

        return Path.Combine(folder, id + ".json");
    }

    private void Edit(string id, string from, string to)
    {
        var path = RecordPath(id);
        var text = File.ReadAllText(path);
        Assert.Contains(from, text);
        // "k" holds "a" once, as its foreign key.
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
    }

    private string Files() => string.Join('\n', Directory
        .EnumerateFiles(Path.Combine(_directory, "entities"), "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{file}|{new FileInfo(file).LastWriteTimeUtc.Ticks}|{File.ReadAllText(file)}"));

    private sealed class Db(string path) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Child> Children => Set<Child>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(item =>
            {
                item.HasIndex(x => x.Tag);
                item.HasIndex(x => x.Code).IsUnique();
                item.HasMany(x => x.Children).WithOne().HasForeignKey(x => x.ItemId);
            });
        }
    }

    private sealed class Item
    {
        public string Id { get; set; } = string.Empty;

        public string Tag { get; set; } = string.Empty;

        public string Code { get; set; } = string.Empty;

        public List<Child> Children { get; set; } = [];
    }

    private sealed class Child
    {
        public string Id { get; set; } = string.Empty;

        public string ItemId { get; set; } = string.Empty;
    }
}
