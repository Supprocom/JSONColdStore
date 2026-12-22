using JSONColdStore;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>Another OrderBy replaces the one before it, as with EF Core's InMemory provider.</summary>
public sealed class JsonColdStoreOrderByTests
{
    [Fact]
    public async Task ASecondOrderByReplacesTheFirst()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var name = Guid.NewGuid().ToString("N");

        var expected = await OrderedAsync(() => new RowContext(directory, name, inMemory: true));
        var actual = await OrderedAsync(() => new RowContext(directory, name, inMemory: false));

        Assert.Equal(expected, actual);
    }

    // Second is different in every row, so it alone settles the order.
    private static async Task<string[]> OrderedAsync(Func<RowContext> open)
    {
        await using (var context = open())
        {
            context.Rows.AddRange(
                new Row { Id = 1, First = 1, Second = 30 },
                new Row { Id = 2, First = 1, Second = 20 },
                new Row { Id = 3, First = 2, Second = 10 },
                new Row { Id = 4, First = 2, Second = 40 });
            await context.SaveChangesAsync();
        }

        await using var read = open();
        var rows = read.Rows.AsNoTracking();
        return
        [
            Ids(await rows.OrderBy(row => row.First).OrderBy(row => row.Second).ToListAsync()),
            Ids(await rows.OrderBy(row => row.First).OrderByDescending(row => row.Second).ToListAsync()),
            Ids(await rows.OrderByDescending(row => row.First).OrderBy(row => row.Second).ToListAsync()),
            Ids(await rows.OrderBy(row => row.Second).OrderBy(row => row.First).ThenBy(row => row.Second).ToListAsync()),
        ];
    }

    private static string Ids(List<Row> rows) => string.Join(",", rows.Select(row => row.Id));

    private sealed class RowContext(string directory, string name, bool inMemory) : DbContext
    {
        public DbSet<Row> Rows => Set<Row>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (inMemory)
                options.UseInMemoryDatabase(name);
            else
                options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Row>().Property(row => row.Id).ValueGeneratedNever();
    }

    private sealed class Row
    {
        public int Id { get; set; }

        public int First { get; set; }

        public int Second { get; set; }
    }
}
