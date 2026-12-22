#nullable disable
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace JSONColdStore.Tests;

public class CxGeo { public double Lat { get; set; } public double Lon { get; set; } }
public class CxAddr { public string Street { get; set; } = ""; public string City { get; set; } = ""; public CxGeo Geo { get; set; } = new(); }
public struct CxMoney { public decimal Amount { get; set; } public string Currency { get; set; } }
public class CxSealed { public string Code { get; private set; } = ""; public string Tag { get; internal set; } = ""; public void SetCode(string c) => Code = c; }
public class CxHost
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public CxAddr Home { get; set; } = new() { Street = "default street", City = "default city" };
    public CxAddr Work { get; set; }
    public CxMoney Price { get; set; }
    public CxSealed Seal { get; set; } = new();
}
public class CxArgs { public CxArgs(string v) { V = v; } public string V { get; private set; } }
public class CxArgsHost { public int Id { get; set; } public CxArgs Part { get; set; } }
public class CxCollHost { public int Id { get; set; } public List<CxGeo> Points { get; set; } = []; }

public sealed class CxDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<CxHost>(x =>
        {
            x.Property(y => y.Id).ValueGeneratedNever();
            x.ComplexProperty(y => y.Home, h => h.ComplexProperty(a => a.Geo));
            x.ComplexProperty(y => y.Work, h => h.ComplexProperty(a => a.Geo));
            x.ComplexProperty(y => y.Price);
            x.ComplexProperty(y => y.Seal);
        });
    }
}
public sealed class CxDbOld(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) =>
        b.Entity<CxHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.Ignore(y => y.Home); x.Ignore(y => y.Work); x.Ignore(y => y.Price); x.Ignore(y => y.Seal); });
}
public sealed class CxArgsDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) { b.Entity<CxArgsHost>().Property(y => y.Id).ValueGeneratedNever(); b.Entity<CxArgsHost>().ComplexProperty(y => y.Part); }
}
public sealed class CxCollDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) { b.Entity<CxCollHost>().Property(y => y.Id).ValueGeneratedNever(); b.Entity<CxCollHost>().ComplexCollection(y => y.Points); }
}

public sealed class JsonColdStoreComplexPropertyTests
{
    private static string NewPath() => Path.Combine(Path.GetTempPath(), "jcs-cx-" + Guid.NewGuid().ToString("N"));

    private static DbContextOptions<T> Options<T>(string path) where T : DbContext =>
        new DbContextOptionsBuilder<T>()
            .UseJsonColdStoreDatabase(path, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;

    private static CxDb Open(string path) => new(Options<CxDb>(path));

    private static CxHost Sample(int id) => new()
    {
        Id = id,
        Name = "host" + id,
        Home = new CxAddr { Street = "Ilica 1", City = "Zagreb", Geo = new CxGeo { Lat = 45.8, Lon = 15.97 } },
        Work = new CxAddr { Street = "Work 2", City = "Split", Geo = new CxGeo { Lat = 43.5, Lon = 16.44 } },
        Price = new CxMoney { Amount = 12.34m, Currency = "EUR" },
        Seal = Sealed("S1"),
    };

    private static CxSealed Sealed(string code) { var s = new CxSealed { Tag = "t-" + code }; s.SetCode(code); return s; }

    private static string I(FormattableString f) => f.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Show(CxHost h) =>
        I($"{h.Name}|{h.Home?.Street}/{h.Home?.City}/{h.Home?.Geo?.Lat}/{h.Home?.Geo?.Lon}|")
        + (h.Work is null ? "no work" : I($"{h.Work.Street}/{h.Work.City}/{h.Work.Geo.Lat}/{h.Work.Geo.Lon}"))
        + I($"|{h.Price.Amount} {h.Price.Currency}|{h.Seal?.Code}/{h.Seal?.Tag}");

    private const string SampleShown = "host1|Ilica 1/Zagreb/45.8/15.97|Work 2/Split/43.5/16.44|12.34 EUR|S1/t-S1";

    [Fact]
    public async Task What_was_saved_comes_back_equal_in_a_new_context()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path)) Assert.Equal(SampleShown, Show(await db.Set<CxHost>().SingleAsync()));
    }

    [Fact]
    public async Task Changing_one_inner_value_is_saved_and_the_rest_stays()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path)) { var h = await db.Set<CxHost>().SingleAsync(); h.Home.Geo.Lat = 50; h.Price = new CxMoney { Amount = 99m, Currency = "EUR" }; await db.SaveChangesAsync(); }
        await using (var db = Open(path)) Assert.Equal("host1|Ilica 1/Zagreb/50/15.97|Work 2/Split/43.5/16.44|99 EUR|S1/t-S1", Show(await db.Set<CxHost>().SingleAsync()));
    }

    [Fact]
    public async Task Changing_another_property_does_not_lose_the_complex_values()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path)) { (await db.Set<CxHost>().SingleAsync()).Name = "renamed"; await db.SaveChangesAsync(); }
        await using (var db = Open(path)) Assert.Equal(SampleShown.Replace("host1", "renamed"), Show(await db.Set<CxHost>().SingleAsync()));
    }

    [Fact]
    public async Task Replacing_the_whole_object_is_saved()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path))
        {
            var h = await db.Set<CxHost>().SingleAsync();
            h.Home = new CxAddr { Street = "New 5", City = "Rijeka", Geo = new CxGeo { Lat = 1, Lon = 2 } };
            h.Seal = Sealed("S2");
            await db.SaveChangesAsync();
        }
        await using (var db = Open(path)) Assert.Equal("host1|New 5/Rijeka/1/2|Work 2/Split/43.5/16.44|12.34 EUR|S2/t-S2", Show(await db.Set<CxHost>().SingleAsync()));
    }

    [Fact]
    public async Task An_optional_complex_property_can_be_null_and_become_set_and_null_again()
    {
        var path = NewPath();
        await using (var db = Open(path)) { var h = Sample(1); h.Work = null; db.Add(h); await db.SaveChangesAsync(); }
        await using (var db = Open(path)) { var h = await db.Set<CxHost>().SingleAsync(); Assert.Null(h.Work); h.Work = new CxAddr { City = "Pula" }; await db.SaveChangesAsync(); }
        await using (var db = Open(path)) { var h = await db.Set<CxHost>().SingleAsync(); Assert.Equal("Pula", h.Work.City); h.Work = null; await db.SaveChangesAsync(); }
        await using (var db = Open(path)) Assert.Null((await db.Set<CxHost>().SingleAsync()).Work);
    }

    [Fact]
    public async Task Filters_sorting_and_projection_work_on_inner_values()
    {
        var path = NewPath();
        await using (var db = Open(path))
        {
            for (var i = 1; i <= 3; i++)
            {
                var h = Sample(i);
                h.Home.City = i == 2 ? "Zagreb" : "Osijek";
                h.Home.Geo.Lat = 10 - i;
                h.Price = new CxMoney { Amount = i * 10m, Currency = "EUR" };
                db.Add(h);
            }
            await db.SaveChangesAsync();
        }
        await using (var db = Open(path))
        {
            Assert.Equal([2], await db.Set<CxHost>().Where(x => x.Home.City == "Zagreb").Select(x => x.Id).ToListAsync());
            Assert.Equal([3, 2, 1], await db.Set<CxHost>().OrderBy(x => x.Home.Geo.Lat).Select(x => x.Id).ToListAsync());
            Assert.Equal([3, 2, 1], await db.Set<CxHost>().OrderByDescending(x => x.Price.Amount).Select(x => x.Id).ToListAsync());
            Assert.Equal(["Osijek", "Zagreb", "Osijek"], await db.Set<CxHost>().OrderBy(x => x.Id).Select(x => x.Home.City).ToListAsync());
            Assert.Equal(2, await db.Set<CxHost>().CountAsync(x => x.Price.Amount > 10m));
        }
    }

    [Fact]
    public async Task A_record_written_before_the_complex_property_existed_keeps_what_the_class_gives()
    {
        var path = NewPath();
        await using (var old = new CxDbOld(Options<CxDbOld>(path)))
        {
            old.Add(new CxHost { Id = 1, Name = "old" });
            await old.SaveChangesAsync();
        }

        await using (var db = Open(path))
        {
            var h = await db.Set<CxHost>().SingleAsync();
            Assert.Equal("old", h.Name);
            Assert.Equal("default street", h.Home.Street);
            Assert.Null(h.Work);
            h.Home.City = "added later";
            await db.SaveChangesAsync();
        }
        await using (var db = Open(path)) Assert.Equal("added later", (await db.Set<CxHost>().SingleAsync()).Home.City);
    }

    [Fact]
    public async Task The_record_file_holds_the_complex_values_as_a_nested_object()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        var file = Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Single(f => f.Contains("records") && Path.GetFileName(f) == "1.json");
        var text = File.ReadAllText(file);
        Assert.Contains("\"Home\"", text);
        Assert.Contains("Ilica 1", text);
        Assert.Contains("\"Geo\"", text);
        Assert.Contains("EUR", text);
    }

    [Fact]
    public async Task A_complex_type_made_through_a_constructor_with_parameters_is_refused_with_its_names()
    {
        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await using var db = new CxArgsDb(Options<CxArgsDb>(NewPath()));
            db.Add(new CxArgsHost { Id = 1, Part = new CxArgs("x") });
            await db.SaveChangesAsync();
        });
        Assert.Contains("CxArgsHost", ex.Message);
        Assert.Contains("Part", ex.Message);
    }

    [Fact]
    public async Task A_complex_collection_is_refused_with_its_names()
    {
        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await using var db = new CxCollDb(Options<CxCollDb>(NewPath()));
            db.Add(new CxCollHost { Id = 1, Points = [new CxGeo()] });
            await db.SaveChangesAsync();
        });
        Assert.Contains("CxCollHost", ex.Message);
        Assert.Contains("Points", ex.Message);
    }
}
