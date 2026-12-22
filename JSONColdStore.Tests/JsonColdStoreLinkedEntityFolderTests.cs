using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A folder below the store folder that is a link is refused by reads too, and nothing behind it changes.</summary>
public sealed class JsonColdStoreLinkedEntityFolderTests
{
    [Theory]
    [InlineData("entities")]
    [InlineData("entity")]
    [InlineData("records")]
    public async Task RecordsBehindALinkedFolderAreNotRead(string linked)
    {
        var root = NewDirectory();
        await AddAsync(root, 1, "one");
        var outside = MoveOutsideAndLink(FolderOf(root, linked));
        var before = Contents(outside);

        await RefusedAsync(root, context => context.Items.AsNoTracking().ToListAsync());
        await RefusedAsync(root, context => context.Items.CountAsync());
        await RefusedAsync(root, context => context.Items.FindAsync(1).AsTask());
        await RefusedAsync(root, context => context.Items.Where(item => item.Name == "one").ToListAsync());
        await RefusedAsync(root, context => context.Database.VerifyJsonColdStoreAsync());
        await RefusedAsync(root, context => context.Database.RepairJsonColdStoreAsync());
        await RefusedAsync(root, context => context.Database.RebuildJsonColdStoreIndexesAsync());
        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => AddAsync(root, 2, "two"));

        // A refused save leaves nothing that a later opening would have to finish.
        var pending = Path.Combine(root, "_transactions", "pending");
        Assert.True(!Directory.Exists(pending) || Directory.GetFiles(pending).Length == 0);
        Assert.Equal(before, Contents(outside));
    }

    [Fact]
    public async Task AnIndexDocumentBehindALinkedFolderIsNotRead()
    {
        var root = NewDirectory();
        await AddAsync(root, 1, "one");
        var outside = MoveOutsideAndLink(FolderOf(root, "indexes"));
        var before = Contents(outside);

        await RefusedAsync(root, context => context.Items.Where(item => item.Name == "one").ToListAsync());

        Assert.Equal(before, Contents(outside));
    }

    [Fact]
    public async Task ADamagedRecordBehindALinkedFolderStaysWhereItIs()
    {
        var root = NewDirectory();
        await AddAsync(root, 1, "one");
        var outside = MoveOutsideAndLink(FolderOf(root, "entity"));
        var record = Assert.Single(Directory.GetFiles(Path.Combine(outside, "records")));
        await File.WriteAllTextAsync(record, "damaged");

        await RefusedAsync(root, context => context.Database.RebuildJsonColdStoreIndexesAsync());

        Assert.Equal("damaged", await File.ReadAllTextAsync(record));
        Assert.False(Directory.Exists(Path.Combine(root, "_quarantine")));
    }

    [Fact]
    public async Task AFolderThatDoesNotExistYetReadsAsEmpty()
    {
        var root = NewDirectory();
        await using (var context = new FolderContext(root))
        {
            Assert.Empty(await context.Items.ToListAsync());
            Assert.Null(await context.Items.FindAsync(1));
            Assert.Empty(await context.Items.Where(item => item.Name == "one").ToListAsync());
        }

        await AddAsync(root, 1, "one");
        await using (var context = new FolderContext(root))
            Assert.Empty(await context.Others.ToListAsync());
    }

    [Fact]
    public async Task AStoreBelowALinkedFolderWorks()
    {
        var link = Path.Combine(NewDirectory(), "link");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            link,
            NewDirectory(),
            nameof(AStoreBelowALinkedFolderWorks));
        var root = Path.Combine(link, "store");

        await AddAsync(root, 1, "one");

        await using var context = new FolderContext(root);
        Assert.Equal("one", (await context.Items.SingleAsync(item => item.Name == "one")).Name);
        Assert.Equal("one", (await context.Items.FindAsync(1))?.Name);
    }

    private static async Task RefusedAsync<TResult>(string root, Func<FolderContext, Task<TResult>> read)
    {
        await using var context = new FolderContext(root);
        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => read(context));
    }

    private static async Task AddAsync(string root, int id, string name)
    {
        await using var context = new FolderContext(root);
        context.Items.Add(new Item { Id = id, Name = name });
        await context.SaveChangesAsync();
    }

    private static string FolderOf(string root, string kind)
    {
        var entities = Path.Combine(root, "entities");
        var entity = Assert.Single(Directory.GetDirectories(entities));
        return kind switch
        {
            "entities" => entities,
            "entity" => entity,
            _ => Path.Combine(entity, kind),
        };
    }

    private static string MoveOutsideAndLink(string folder)
    {
        var outside = Path.Combine(NewDirectory(), "outside");
        Directory.Move(folder, outside);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            folder,
            outside,
            nameof(JsonColdStoreLinkedEntityFolderTests));
        return outside;
    }

    private static string[] Contents(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => file + " " + Convert.ToHexString(File.ReadAllBytes(file)))];

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class FolderContext(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Other> Others => Set<Other>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder => builder
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().HasIndex(item => item.Name);
        }
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class Other
    {
        public int Id { get; set; }
    }
}
