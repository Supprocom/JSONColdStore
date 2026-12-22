using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

internal abstract class QueryFaultContext(string path) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase(
            path,
            store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

    internal static string NewDirectory() => Directory.CreateTempSubdirectory("jcs-fault-").FullName;
}

// Contains over a set with its own comparer answers as the set does, also over an indexed property and the key.
public sealed class JsonColdStoreOwnEqualityContainsTests
{
    [Fact]
    public void ASetsComparerDecidesWhatMatches()
    {
        var directory = QueryFaultContext.NewDirectory();
        using (var seed = new ContainsContext(directory))
        {
            seed.Add(new Named { Id = "a", Name = "alpha" });
            seed.Add(new Named { Id = "b", Name = "beta" });
            seed.SaveChanges();
        }

        using var db = new ContainsContext(directory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ALPHA" };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "B" };

        Assert.Equal(["a"], db.Items.Where(item => names.Contains(item.Name)).AsEnumerable().Select(item => item.Id).ToArray());
        Assert.Equal(["b"], db.Items.Where(item => ids.Contains(item.Id)).AsEnumerable().Select(item => item.Id).ToArray());
    }

    private sealed class ContainsContext(string path) : QueryFaultContext(path)
    {
        public DbSet<Named> Items => Set<Named>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Named>().HasIndex(item => item.Name);
    }

    private sealed class Named
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }
}
