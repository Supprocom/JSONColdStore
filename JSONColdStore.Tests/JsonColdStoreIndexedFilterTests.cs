using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// The examples behind the type table: each filter below returned no rows, or rows that don't match,
// before a key or index lookup only picked candidates. Every property is indexed, so each one is looked up.
public sealed class JsonColdStoreIndexedFilterTests
{
    private static readonly DateTime Moment = new(1998, 5, 4, 15, 30, 10);

    // A compiled query keeps the conversion around its parameter in the tree, where a captured variable is folded.
    private static readonly Func<Indexed, double, int> CountTruncated =
        EF.CompileQuery((Indexed context, double value) => context.Rows.Count(row => row.Code == (int)value));

    [Fact]
    public void AnEnumIsFoundByItsValue()
    {
        using var context = Seeded();
        Assert.Equal([2, 4], Ids(context.Rows.Where(row => row.Status == Status.Paid)));
        Assert.Equal([2, 4], Ids(context.Rows.Where(row => (int)row.Status == 1)));
        var wanted = new[] { Status.Shipped, Status.New };
        Assert.Equal([1, 3], Ids(context.Rows.Where(row => wanted.Contains(row.Status))));
        Assert.Equal(2, context.Rows.Where(row => row.Status == Status.Paid).ExecuteUpdate(update => update.SetProperty(row => row.Name, "paid")));
    }

    [Fact]
    public void ACharIsFoundByItsValue()
    {
        using var context = Seeded();
        Assert.Equal([1], Ids(context.Rows.Where(row => row.Letter == 'a')));
        Assert.Equal([2], Ids(context.Rows.Where(row => row.Letter == 98)));
    }

    [Fact]
    public void ADecimalIsFoundWhateverItsScale()
    {
        using var context = Seeded();
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.Price == 1.000m)));
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Price == 2.5m)));
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.Price >= 1m && row.Price < 2m)));
    }

    [Fact]
    public void ZeroAndNegativeZeroAreEqual()
    {
        using var context = Seeded();
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.Ratio == 0)));
        var negativeZero = -0.0;
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.Ratio == negativeZero)));
    }

    [Fact]
    public void ADateTimeEqualsOnlyTheSameTicks()
    {
        using var context = Seeded();
        Assert.Equal([1], Ids(context.Rows.Where(row => row.At == Moment)));
        var withFraction = Moment.AddTicks(1234960);
        Assert.Equal([2], Ids(context.Rows.Where(row => row.At == withFraction)));
        var oneTickMore = Moment.AddTicks(1);
        Assert.Empty(context.Rows.Where(row => row.At == oneTickMore).ToArray());
    }

    [Fact]
    public void ADateRangeKeepsTheRowsAtItsBounds()
    {
        using var context = Seeded();
        var upper = Moment.AddTicks(1234960);
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.At >= Moment && row.At <= upper)));
        Assert.Equal([2, 3, 4], Ids(context.Rows.Where(row => row.At > Moment)));
        var oneTickMore = Moment.AddTicks(1);
        Assert.Equal([1], Ids(context.Rows.Where(row => row.At < oneTickMore)));
        var nextDay = Moment.AddDays(1);
        Assert.Equal([1, 2, 3], Ids(context.Rows.Where(row => row.At >= Moment && row.At <= nextDay)));
    }

    // Deliberate: the same moment in another offset is equal, as in C# and in the relational databases.
    // The InMemory provider compares offsets too and says it isn't.
    [Fact]
    public void TheSameMomentInAnotherOffsetIsEqual()
    {
        using var context = Seeded();
        var sameMoment = new DateTimeOffset(1998, 5, 4, 17, 30, 10, TimeSpan.FromHours(2));
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => row.Offset == sameMoment)));
        var list = new List<DateTimeOffset> { sameMoment };
        Assert.Equal([1, 2], Ids(context.Rows.Where(row => list.Contains(row.Offset))));
        Assert.Equal([3, 4], Ids(context.Rows.AsJsonColdStoreExplicitScan().Where(row => row.Offset != sameMoment)));
        var later = sameMoment.AddDays(2);
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Offset > sameMoment && row.Offset < later)));
    }

    [Fact]
    public void ATimeOnlyKeepsItsSeconds()
    {
        using var context = Seeded();
        var minute = new TimeOnly(10, 30, 0);
        var seconds = new TimeOnly(10, 30, 45);
        Assert.Equal([1], Ids(context.Rows.Where(row => row.Clock == minute)));
        Assert.Equal([2], Ids(context.Rows.Where(row => row.Clock == seconds)));
    }

    [Fact]
    public void ANumberThePropertyCannotHoldFindsNothingAndANarrowedPropertyIsNotLookedUp()
    {
        using var context = Seeded();
        Assert.Empty(context.Rows.Where(row => row.Code == 1.5).ToArray());
        long tooBig = 5000000000L;
        Assert.Empty(context.Rows.Where(row => row.Code == tooBig).ToArray());
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Wide == 4294967301L)));
        Assert.Equal([3], Ids(context.Rows.AsJsonColdStoreExplicitScan().Where(row => (int)row.Wide == 5)));
        Assert.Equal([2], Ids(context.Rows.Where(row => row.Code < 2.5 && row.Code > 1.5)));
    }

    [Fact]
    public void ASearchedValueIsConvertedAsWrittenNotLookedUpAsItWas()
    {
        using var context = Seeded();
        double d = 3.7;
        long wraps = 4294967299L;
        int threeHundred = 300;
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Code == (int)d)));
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Code == (int)wraps)));
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Small == (byte)threeHundred)));
        Assert.Equal([3, 4], Ids(context.Rows.Where(row => new[] { (int)d, 4 }.Contains(row.Code))));
        Assert.Equal(1, context.Rows.Where(row => row.Id == 1).ExecuteUpdate(update => update.SetProperty(row => row.Code, (int)d)));
        Assert.Equal(3, context.Rows.Single(row => row.Id == 1).Code);
    }

    [Fact]
    public void AConversionAroundACompiledQueryParameterIsApplied()
    {
        using var context = Seeded();
        Assert.Equal(1, CountTruncated(context, 3.7));
        Assert.Equal(0, CountTruncated(context, 7.2));
    }

    [Fact]
    public void NullIsFoundAndAStringThatLooksLikeTheNullKeyIsNot()
    {
        using var context = Seeded();
        Assert.Equal([4], Ids(context.Rows.AsJsonColdStoreExplicitScan().Where(row => row.Note == null)));
        Assert.Equal([3], Ids(context.Rows.Where(row => row.Note == "<null>")));
        Assert.Equal(3, context.Rows.First(row => row.Note == "<null>").Id);
        var notes = new List<string?> { "<null>", null };
        Assert.Equal([3, 4], Ids(context.Rows.Where(row => notes.Contains(row.Note))));
    }

    private static int[] Ids(IQueryable<Row> query) => query.OrderBy(row => row.Id).Select(row => row.Id).ToArray();

    private static Indexed Seeded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "indexed-" + Guid.NewGuid().ToString("N"));
        using (var seed = new Indexed(directory))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new Row { Id = 1, Status = Status.Shipped, Letter = 'a', Price = 1.0m, Ratio = 0.0, At = Moment, Offset = new DateTimeOffset(1998, 5, 4, 15, 30, 10, TimeSpan.Zero), Clock = new TimeOnly(10, 30, 0), Code = 1, Small = 1, Wide = 1, Note = "a" },
                new Row { Id = 2, Status = Status.Paid, Letter = 'b', Price = 1.00m, Ratio = -0.0, At = Moment.AddTicks(1234960), Offset = new DateTimeOffset(1998, 5, 4, 17, 30, 10, TimeSpan.FromHours(2)), Clock = new TimeOnly(10, 30, 45), Code = 2, Small = 2, Wide = 2, Note = "b" },
                new Row { Id = 3, Status = Status.New, Letter = 'c', Price = 2.5m, Ratio = 0.5, At = Moment.AddDays(1), Offset = new DateTimeOffset(1998, 5, 5, 0, 0, 0, TimeSpan.FromHours(1)), Clock = new TimeOnly(23, 59, 59), Code = 3, Small = 44, Wide = 4294967301L, Note = "<null>" },
                new Row { Id = 4, Status = Status.Paid, Letter = 'd', Price = 3m, Ratio = 1, At = Moment.AddDays(30), Offset = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero), Clock = new TimeOnly(1, 2, 3), Code = 4, Small = 4, Wide = 4, Note = null });
            seed.SaveChanges();
        }

        return new Indexed(directory);
    }

    private enum Status { New, Paid, Shipped }

    private sealed class Row
    {
        public int Id { get; set; }

        public Status Status { get; set; }

        public char Letter { get; set; }

        public decimal Price { get; set; }

        public double Ratio { get; set; }

        public DateTime At { get; set; }

        public DateTimeOffset Offset { get; set; }

        public TimeOnly Clock { get; set; }

        public int Code { get; set; }

        public byte Small { get; set; }

        public long Wide { get; set; }

        public string? Note { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class Indexed(string directory) : DbContext
    {
        public DbSet<Row> Rows => Set<Row>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                builder => builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowExplicitScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<Row>();
            row.Property(item => item.Id).ValueGeneratedNever();
            row.HasIndex(item => item.Status);
            row.HasIndex(item => item.Letter);
            row.HasIndex(item => item.Price);
            row.HasIndex(item => item.Ratio);
            row.HasIndex(item => item.At);
            row.HasIndex(item => item.Offset);
            row.HasIndex(item => item.Clock);
            row.HasIndex(item => item.Code);
            row.HasIndex(item => item.Small);
            row.HasIndex(item => item.Wide);
            row.HasIndex(item => item.Note);
        }
    }
}
