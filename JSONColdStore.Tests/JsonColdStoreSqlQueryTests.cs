using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreSqlQueryTests
{
    [Fact]
    public void FromSqlRawIsRefusedInsteadOfIgnoringTheSql()
    {
        using var context = SeededContext();

        var exception = Assert.Throws<NotSupportedException>(
            () => context.Items.FromSqlRaw("select 1").ToList());
        Assert.Contains("SQL queries", exception.Message);
    }

    [Fact]
    public void FromSqlInterpolatedIsRefusedInsteadOfIgnoringTheSql()
    {
        using var context = SeededContext();
        var id = 1;

        var exception = Assert.Throws<NotSupportedException>(
            () => context.Items.FromSqlInterpolated($"select * from Items where Id = {id}").ToList());
        Assert.Contains("SQL queries", exception.Message);
    }

    [Fact]
    public void SqlQueryRawIsRefused()
    {
        using var context = SeededContext();

        Assert.ThrowsAny<Exception>(() => context.Database.SqlQueryRaw<int>("select 1").ToList());
    }

    [Fact]
    public void AnOrdinaryQueryStillWorks()
    {
        using var context = SeededContext();

        Assert.Equal(3, context.Items.Count());
        Assert.Equal([2], context.Items.Where(i => i.Id == 2).Select(i => i.Id).ToArray());
    }

    private static SqlContext SeededContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-sql-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var builder = new DbContextOptionsBuilder<SqlContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store => store
                .UseFsyncOnWrite(false)
                .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        var context = new SqlContext(builder.Options);
        context.Database.EnsureCreated();
        context.Items.AddRange(new SqlItem { Id = 1 }, new SqlItem { Id = 2 }, new SqlItem { Id = 3 });
        context.SaveChanges();
        return context;
    }

    private sealed class SqlContext(DbContextOptions<SqlContext> options) : DbContext(options)
    {
        public DbSet<SqlItem> Items => Set<SqlItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<SqlItem>().Property(value => value.Id).ValueGeneratedNever();
    }

    private sealed class SqlItem
    {
        public int Id { get; set; }
    }
}
