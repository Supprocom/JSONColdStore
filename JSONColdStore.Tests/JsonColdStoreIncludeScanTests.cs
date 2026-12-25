using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace JSONColdStore.Tests;

// An Include under the default scan policy: it reads the related records of the records that were read, and where
// it could only find them by reading every record it says so.
[Collection(RelatedReads.Collection)]
public sealed class JsonColdStoreIncludeScanTests
{
    [Fact]
    public void AnIncludeReadsOnlyTheChildrenOfTheParentsRead()
    {
        var directory = RelatedReads.Seed<CabinetDb>();

        using var db = RelatedReads.Open<CabinetDb>(directory);
        RelatedReads.Forget();
        var cabinet = db.Set<Cabinet>().Include(cabinet => cabinet.Drawers).Single(cabinet => cabinet.Id == 1);

        Assert.Equal([11, 12], cabinet.Drawers.Select(drawer => drawer.Id).Order().ToArray());
        Assert.Equal(["drawer 11", "drawer 12"], RelatedReads.Records());
    }

    [Fact]
    public void AnIncludeOverAForeignKeyWithoutAnIndexNeedsAnAllowedScan()
    {
        var directory = RelatedReads.Seed<UnindexedCabinetDb>();

        using var db = RelatedReads.Open<UnindexedCabinetDb>(directory);
        var error = Assert.Throws<NotSupportedException>(
            () => db.Set<Cabinet>().Include(cabinet => cabinet.Drawers).Single(cabinet => cabinet.Id == 1));
        Assert.Contains("full scan", error.Message);
        Assert.Contains("'CabinetId'", error.Message);
        Assert.Contains("Declare a single-property index", error.Message);

        using var allowed = RelatedReads.Open<UnindexedCabinetDb>(directory, JsonColdStoreScanPolicy.AllowExplicitScans);
        var found = allowed.Set<Cabinet>()
            .AsJsonColdStoreExplicitScan()
            .Include(cabinet => cabinet.Drawers)
            .Single(cabinet => cabinet.Id == 1);
        Assert.Equal([11, 12], found.Drawers.Select(drawer => drawer.Id).Order().ToArray());
    }
}

// The same for AutoInclude and for the principal's side of a one-to-one.
[Collection(RelatedReads.Collection)]
public sealed class JsonColdStoreRelatedIndexScanTests
{
    [Fact]
    public void AnAutoIncludeReadsOnlyTheChildrenOfTheParentsRead()
    {
        var directory = RelatedReads.Seed<AutoCabinetDb>();

        using var db = RelatedReads.Open<AutoCabinetDb>(directory);
        RelatedReads.Forget();
        var cabinet = db.Set<Cabinet>().Single(cabinet => cabinet.Id == 1);

        Assert.Equal([11, 12], cabinet.Drawers.Select(drawer => drawer.Id).Order().ToArray());
        Assert.Equal(["drawer 11", "drawer 12"], RelatedReads.Records());
    }

    [Fact]
    public void AnAutoIncludeOverAForeignKeyWithoutAnIndexNeedsAnAllowedScan()
    {
        var directory = RelatedReads.Seed<UnindexedAutoCabinetDb>();

        using var db = RelatedReads.Open<UnindexedAutoCabinetDb>(directory);
        var error = Assert.Throws<NotSupportedException>(
            () => db.Set<Cabinet>().Single(cabinet => cabinet.Id == 1));
        Assert.Contains("full scan", error.Message);
        Assert.Contains("'CabinetId'", error.Message);

        using var allowed = RelatedReads.Open<UnindexedAutoCabinetDb>(
            directory,
            JsonColdStoreScanPolicy.AllowExplicitScans);
        var found = allowed.Set<Cabinet>().AsJsonColdStoreExplicitScan().Single(cabinet => cabinet.Id == 1);
        Assert.Equal([11, 12], found.Drawers.Select(drawer => drawer.Id).Order().ToArray());
    }

    [Fact]
    public void AnIncludeOfAOneToOneReadsOnlyTheRecordOfTheParentRead()
    {
        var directory = RelatedReads.Seed<CabinetDb>();

        using var db = RelatedReads.Open<CabinetDb>(directory);
        RelatedReads.Forget();
        var cabinet = db.Set<Cabinet>().Include(cabinet => cabinet.Plate).Single(cabinet => cabinet.Id == 1);

        Assert.Equal(10, cabinet.Plate?.Id);
        Assert.Equal(["plate 10"], RelatedReads.Records());
    }

    [Fact]
    public void AnIncludeOfAOneToOneWithoutAnIndexNeedsAnAllowedScan()
    {
        var directory = RelatedReads.Seed<UnindexedCabinetDb>();

        using var db = RelatedReads.Open<UnindexedCabinetDb>(directory);
        var error = Assert.Throws<NotSupportedException>(
            () => db.Set<Cabinet>().Include(cabinet => cabinet.Plate).Single(cabinet => cabinet.Id == 1));
        Assert.Contains("full scan", error.Message);
        Assert.Contains("'CabinetId'", error.Message);

        using var allowed = RelatedReads.Open<UnindexedCabinetDb>(directory, JsonColdStoreScanPolicy.AllowExplicitScans);
        var found = allowed.Set<Cabinet>()
            .AsJsonColdStoreExplicitScan()
            .Include(cabinet => cabinet.Plate)
            .Single(cabinet => cabinet.Id == 1);
        Assert.Equal(10, found.Plate?.Id);
    }
}

// Three cabinets, each with two drawers and a plate. The setter of a label notes which records were read; the
// classes that use it are in one collection, so they don't run at the same time.
internal static class RelatedReads
{
    internal const string Collection = "related reads";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Read = new();

    internal static void Note(string label) => Read.TryAdd(label, true);

    internal static void Forget() => Read.Clear();

    internal static string[] Records() => Read.Keys.Order(StringComparer.Ordinal).ToArray();

    internal static TContext Open<TContext>(
        string directory,
        JsonColdStoreScanPolicy policy = JsonColdStoreScanPolicy.FailUnlessExplicit)
        where TContext : CabinetDb
    {
        var options = new DbContextOptionsBuilder<TContext>()
            .UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false).UseFullScanPolicy(policy))
            .Options;
        return (TContext)Activator.CreateInstance(typeof(TContext), options)!;
    }

    internal static string Seed<TContext>()
        where TContext : CabinetDb
    {
        var directory = Directory.CreateTempSubdirectory("jcs-related-").FullName;
        using var db = Open<TContext>(directory);
        for (var id = 1; id <= 3; id++)
        {
            db.Add(new Cabinet
            {
                Id = id,
                Drawers =
                [
                    new Drawer { Id = (id * 10) + 1, Label = $"drawer {(id * 10) + 1}" },
                    new Drawer { Id = (id * 10) + 2, Label = $"drawer {(id * 10) + 2}" },
                ],
                Plate = new Plate { Id = id * 10, Label = $"plate {id * 10}" },
            });
        }

        db.SaveChanges();
        return directory;
    }
}

internal class CabinetDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Cabinet>(entity =>
        {
            entity.Property(cabinet => cabinet.Id).ValueGeneratedNever();
            entity.HasOne(cabinet => cabinet.Plate).WithOne().HasForeignKey<Plate>(plate => plate.CabinetId);
            entity.HasMany(cabinet => cabinet.Drawers).WithOne().HasForeignKey(drawer => drawer.CabinetId);
        });
        modelBuilder.Entity<Drawer>().Property(drawer => drawer.Id).ValueGeneratedNever();
        modelBuilder.Entity<Plate>().Property(plate => plate.Id).ValueGeneratedNever();
        // Records are made by EF, which writes backing fields: the setters are what note the reads.
        modelBuilder.Entity<Drawer>().Property(drawer => drawer.Label).UsePropertyAccessMode(PropertyAccessMode.Property);
        modelBuilder.Entity<Plate>().Property(plate => plate.Label).UsePropertyAccessMode(PropertyAccessMode.Property);
    }
}

internal sealed class UnindexedCabinetDb(DbContextOptions<UnindexedCabinetDb> options) : CabinetDb(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
}

internal class AutoCabinetDb(DbContextOptions options) : CabinetDb(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Cabinet>().Navigation(cabinet => cabinet.Drawers).AutoInclude();
    }
}

internal sealed class UnindexedAutoCabinetDb(DbContextOptions<UnindexedAutoCabinetDb> options) : AutoCabinetDb(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
}

internal sealed class Cabinet
{
    public int Id { get; set; }

    public List<Drawer> Drawers { get; set; } = [];

    public Plate? Plate { get; set; }
}

internal sealed class Drawer
{
    private string label = "";

    public int Id { get; set; }

    public int CabinetId { get; set; }

    public string Label
    {
        get => label;
        set
        {
            label = value;
            RelatedReads.Note(value);
        }
    }
}

internal sealed class Plate
{
    private string label = "";

    public int Id { get; set; }

    public int CabinetId { get; set; }

    public string Label
    {
        get => label;
        set
        {
            label = value;
            RelatedReads.Note(value);
        }
    }
}
