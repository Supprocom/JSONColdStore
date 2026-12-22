using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreFileInTheWayTests
{
    [Fact]
    public void EnsureCreatedSaysWhichFileIsInTheWay()
    {
        var path = FileAtTheStorePath(out var content);
        using var context = Open(path);

        var exception = Assert.Throws<IOException>(() => context.Database.EnsureCreated());

        AssertNamesTheFile(exception, path);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void SaveChangesWithoutEnsureCreatedSaysWhichFileIsInTheWay()
    {
        var path = FileAtTheStorePath(out var content);
        using var context = Open(path);
        context.Items.Add(new Item { Id = 1 });

        var exception = Assert.Throws<IOException>(() => context.SaveChanges());

        AssertNamesTheFile(exception, path);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void AnOrdinaryNewFolderIsStillCreated()
    {
        var path = Path.Combine(Path.GetTempPath(), "jsoncoldstore-fileinway-tests", Guid.NewGuid().ToString("N"), "store");
        using var context = Open(path);

        context.Database.EnsureCreated();
        context.Items.Add(new Item { Id = 1 });
        context.SaveChanges();

        Assert.True(Directory.Exists(path));
    }

    // Not changed by this fix: a read finds nothing and creates nothing.
    [Fact]
    public void BeforeAnySaveCanConnectIsFalseAndAQueryFindsNoRows()
    {
        var path = FileAtTheStorePath(out var content);
        using var context = Open(path);

        Assert.False(context.Database.CanConnect());
        Assert.Empty(context.Items.ToList());
        Assert.Equal(content, File.ReadAllText(path));
    }

    private static void AssertNamesTheFile(IOException exception, string path)
    {
        Assert.Contains(Path.GetFullPath(path), exception.Message);
        Assert.Contains("a file with that name is in the way", exception.Message);
        Assert.IsAssignableFrom<IOException>(exception.InnerException);
    }

    private static string FileAtTheStorePath(out string content)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-fileinway-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "notes");
        content = "not a store";
        File.WriteAllText(path, content);
        return path;
    }

    private static InWayContext Open(string path)
    {
        var builder = new DbContextOptionsBuilder<InWayContext>();
        builder.UseJsonColdStoreDatabase(path, store => store
            .UseFsyncOnWrite(false)
            .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new InWayContext(builder.Options);
    }

    private sealed class InWayContext(DbContextOptions<InWayContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Item>().Property(value => value.Id).ValueGeneratedNever();
    }

    private sealed class Item
    {
        public int Id { get; set; }
    }
}
