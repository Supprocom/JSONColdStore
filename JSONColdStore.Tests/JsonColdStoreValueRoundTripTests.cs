using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public readonly struct RtGetOnly
{
    public RtGetOnly(int v) { V = v; }

    public int V { get; }
}

public struct RtReadable
{
    public int V { get; set; }
}

public class RtHolder<T>
{
    public int Id { get; set; }

    public T P { get; set; } = default!;

    public string Other { get; set; } = "o";
}

public class RtText
{
    public string Id { get; set; } = "";

    public string Text { get; set; } = "";
}

public sealed class RtDb<T>(DbContextOptions options) : DbContext(options) where T : class
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<T>();
        if (typeof(T).GetProperty("Id")?.PropertyType == typeof(int))
            modelBuilder.Entity<T>().Property("Id").ValueGeneratedNever();
    }
}

public sealed class JsonColdStoreValueRoundTripTests
{
    private static (DbContextOptions Options, string Directory) Store()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        return (
            new DbContextOptionsBuilder()
                .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
                .Options,
            directory);
    }

    [Fact]
    public async Task AValueThatReadsBackEqualIsStored()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtReadable>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtReadable> { Id = 1, P = new RtReadable { V = 7 } });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtReadable>>(options);
        Assert.Equal(7, read.Set<RtHolder<RtReadable>>().AsNoTracking().Single().P.V);
    }

    [Fact]
    public async Task ADefaultValueOfATypeThatCannotComeBackIsStoredBecauseNothingIsLost()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtGetOnly>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtGetOnly> { Id = 1 });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtGetOnly>>(options);
        Assert.Equal(0, read.Set<RtHolder<RtGetOnly>>().AsNoTracking().Single().P.V);
    }

    [Fact]
    public async Task AStringWithHalfOfATwoPartCharacterIsRefusedAsAValueAndAsAKey()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtText>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtText { Id = "a", Text = "a\uD800b" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using (var context = new RtDb<RtText>(options))
        {
            context.Add(new RtText { Id = "a\uD800", Text = "t" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using var read = new RtDb<RtText>(options);
        Assert.Empty(read.Set<RtText>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task AFileWithoutAPropertyKeepsWhatTheClassGivesIt()
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<int>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<int> { Id = 1, P = 5, Other = "x" });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Other\": \"x\",", "", StringComparison.Ordinal));

        await using var read = new RtDb<RtHolder<int>>(options);
        var row = read.Set<RtHolder<int>>().AsNoTracking().Single();
        Assert.Equal(5, row.P);
        Assert.Equal("o", row.Other);
    }

    public class RtLists
    {
        public int Id { get; set; }

        public List<string> L { get; set; } = [];

        public string[] A { get; set; } = [];

        public Dictionary<string, string> D { get; set; } = new();

        public char C { get; set; } = 'a';
    }

    public class RtAddress
    {
        public string City { get; set; } = "";
    }

    public class RtWithComplex
    {
        public int Id { get; set; }

        public RtAddress Home { get; set; } = new();
    }

    [Fact]
    public async Task HalfACharacterIsRefusedInsideListsArraysDictionariesAndChars()
    {
        var bad = "a\uD800b";
        foreach (var make in new Func<RtLists>[]
                 {
                     () => new RtLists { Id = 1, L = ["ok", bad] },
                     () => new RtLists { Id = 1, A = [bad] },
                     () => new RtLists { Id = 1, D = new Dictionary<string, string> { [bad] = "v" } },
                     () => new RtLists { Id = 1, D = new Dictionary<string, string> { ["k"] = bad } },
                     () => new RtLists { Id = 1, C = '\uD800' },
                 })
        {
            var (options, _) = Store();
            await using var context = new RtDb<RtLists>(options);
            await context.Database.EnsureCreatedAsync();
            context.Add(make());
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        var (okOptions, _) = Store();
        await using var ok = new RtDb<RtLists>(okOptions);
        await ok.Database.EnsureCreatedAsync();
        ok.Add(new RtLists { Id = 1, L = ["\uD83D\uDE00"], C = 'x' });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task HalfACharacterIsRefusedInsideAComplexProperty()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<ComplexDb>()
            .UseJsonColdStoreDatabase(directory)
            .Options;
        await using var context = new ComplexDb(options);
        await context.Database.EnsureCreatedAsync();
        context.Add(new RtWithComplex { Id = 1, Home = new RtAddress { City = "a\uD800" } });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("'Home'", ex.Message);
        Assert.Contains("Nothing was saved", ex.Message);
    }

    private sealed class ComplexDb(DbContextOptions<ComplexDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RtWithComplex>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<RtWithComplex>().ComplexProperty(x => x.Home);
        }
    }
}
