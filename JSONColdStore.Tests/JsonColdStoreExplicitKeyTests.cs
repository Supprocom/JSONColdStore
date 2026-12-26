using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A class with Id and Name and no configuration: a key the application sets is kept, one it leaves at 0 is numbered.
public sealed class JsonColdStoreExplicitKeyTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jcs-set-key-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    public class LongItem
    {
        public long Id { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class Db(string directory) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<LongItem> LongItems => Set<LongItem>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASetKeyIsKeptAndALeftOutOneGetsTheNextNumber(bool inTransaction)
    {
        await using (var context = new Db(_directory))
        {
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            var set = new Item { Id = 1, Name = "set" };
            context.Add(set);
            await context.SaveChangesAsync();
            var numbered = new Item { Name = "numbered" };
            context.Add(numbered);
            await context.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();

            Assert.Equal((1, 2), (set.Id, numbered.Id));
        }

        await using var read = new Db(_directory);
        Assert.Equal(
            ["1 set", "2 numbered"],
            (await read.Items.ToListAsync()).OrderBy(item => item.Id).Select(item => $"{item.Id} {item.Name}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASetKeyAndALeftOutOneInOneSaveDoNotCollide(bool inTransaction)
    {
        await using var context = new Db(_directory);
        await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
        var numbered = new Item { Name = "numbered" };
        var set = new Item { Id = 1, Name = "set" };
        context.AddRange(numbered, set);
        await context.SaveChangesAsync();
        if (transaction is not null)
            await transaction.CommitAsync();

        Assert.Equal((2, 1), (numbered.Id, set.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASetKeyThatIsStoredIsRefused(bool inTransaction)
    {
        await using (var context = new Db(_directory))
        {
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            context.Add(new Item { Id = 1, Name = "first" });
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            context.Add(new Item { Id = 1, Name = "second" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            if (transaction is not null)
                await transaction.CommitAsync();
        }

        await using var read = new Db(_directory);
        Assert.Equal("first", Assert.Single(await read.Items.ToListAsync()).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongKeysBehaveTheSame(bool inTransaction)
    {
        await using (var context = new Db(_directory))
        {
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            var set = new LongItem { Id = 1, Name = "set" };
            context.Add(set);
            await context.SaveChangesAsync();
            var numbered = new LongItem { Name = "numbered" };
            context.Add(numbered);
            await context.SaveChangesAsync();
            Assert.Equal((1L, 2L), (set.Id, numbered.Id));

            context.ChangeTracker.Clear();
            context.Add(new LongItem { Id = 1, Name = "again" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            if (transaction is not null)
                await transaction.CommitAsync();
        }

        await using var read = new Db(_directory);
        Assert.Equal(
            ["set", "numbered"],
            (await read.LongItems.ToListAsync()).OrderBy(item => item.Id).Select(item => item.Name));
    }
}
