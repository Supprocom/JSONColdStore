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
public record CxRec(string Name, int N);
public class CxRecHost { public int Id { get; set; } public CxRec Rec { get; set; } = new("none", 0); }
public class CxCtorHost
{
    public CxCtorHost(int id, string name) { Id = id; Name = name; }
    public int Id { get; private set; }
    public string Name { get; private set; }
    public CxAddr Home { get; set; } = new() { City = "default city" };
}
public class CxCollHost
{
    public int Id { get; set; }
    public List<CxGeo> Points { get; set; } = [];
    public List<CxRec> Recs { get; set; } = [];
}
public class CxJ { [System.Text.Json.Serialization.JsonIgnore] public string Secret { get; set; } = ""; public string Shown { get; set; } = ""; }
public class CxJHost { public int Id { get; set; } public CxJ J { get; set; } = new(); }

public class CxBag { public List<string> Tags { get; set; } = []; public int[] Nums { get; set; } = []; public Dictionary<string, string> Map { get; set; } = new(); public CxGeo Pos { get; set; } = new(); }
public class CxBagHost { public int Id { get; set; } public CxBag Bag { get; set; } = new(); }

public class CxSvcHost { readonly Microsoft.EntityFrameworkCore.Infrastructure.ILazyLoader _loader; public CxSvcHost(Microsoft.EntityFrameworkCore.Infrastructure.ILazyLoader loader) { _loader = loader; } public int Id { get; set; } public CxGeo Pos { get; set; } = new(); }
public sealed class CxSvcDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b) { b.Entity<CxSvcHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexProperty(y => y.Pos); }); }
}

public sealed class CxMoreDb(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<CxRecHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexProperty(y => y.Rec); });
        b.Entity<CxCtorHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexProperty(y => y.Home); });
        b.Entity<CxCollHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexCollection(y => y.Points); x.ComplexCollection(y => y.Recs); });
        b.Entity<CxBagHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexProperty(y => y.Bag, c => c.ComplexProperty(z => z.Pos)); });
        b.Entity<CxJHost>(x => { x.Property(y => y.Id).ValueGeneratedNever(); x.ComplexProperty(y => y.J); });
    }
}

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

    private static CxMoreDb OpenMore(string path) => new(Options<CxMoreDb>(path));

    [Fact]
    public async Task A_complex_record_made_through_constructor_parameters_comes_back_and_changes()
    {
        var path = NewPath();
        await using (var db = OpenMore(path)) { db.Add(new CxRecHost { Id = 1, Rec = new CxRec("a", 1) }); await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxRecHost>().SingleAsync(); Assert.Equal(new CxRec("a", 1), h.Rec); h.Rec = h.Rec with { N = 5 }; await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) Assert.Equal(new CxRec("a", 5), (await db.Set<CxRecHost>().SingleAsync()).Rec);
    }

    [Fact]
    public async Task An_entity_made_through_constructor_parameters_keeps_its_complex_property()
    {
        var path = NewPath();
        await using (var db = OpenMore(path)) { db.Add(new CxCtorHost(1, "n") { Home = new CxAddr { Street = "s", City = "c", Geo = new CxGeo { Lat = 3 } } }); await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxCtorHost>().SingleAsync(); Assert.Equal("n", h.Name); Assert.Equal("c", h.Home.City); Assert.Equal(3, h.Home.Geo.Lat); h.Home.City = "c2"; await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxCtorHost>().SingleAsync(); Assert.Equal("c2", h.Home.City); Assert.Equal("s", h.Home.Street); }
    }

    [Fact]
    public async Task A_complex_collection_is_stored_changed_in_place_replaced_and_emptied()
    {
        var path = NewPath();
        await using (var db = OpenMore(path))
        {
            db.Add(new CxCollHost { Id = 1, Points = [new CxGeo { Lat = 1, Lon = 2 }, new CxGeo { Lat = 3, Lon = 4 }], Recs = [new CxRec("r", 1)] });
            await db.SaveChangesAsync();
        }
        await using (var db = OpenMore(path))
        {
            var h = await db.Set<CxCollHost>().SingleAsync();
            Assert.Equal([1d, 3d], h.Points.Select(p => p.Lat).ToArray());
            Assert.Equal([new CxRec("r", 1)], h.Recs.ToArray());
            h.Points[0].Lat = 10;
            h.Points.Add(new CxGeo { Lat = 5 });
            await db.SaveChangesAsync();
        }
        await using (var db = OpenMore(path))
        {
            var h = await db.Set<CxCollHost>().SingleAsync();
            Assert.Equal([10d, 3d, 5d], h.Points.Select(p => p.Lat).ToArray());
            Assert.Equal(1, await db.Set<CxCollHost>().CountAsync(x => x.Points.Any(p => p.Lat == 3)));
            h.Points = [new CxGeo { Lat = 7 }];
            h.Recs = [];
            await db.SaveChangesAsync();
        }
        await using (var db = OpenMore(path))
        {
            var h = await db.Set<CxCollHost>().SingleAsync();
            Assert.Equal([7d], h.Points.Select(p => p.Lat).ToArray());
            Assert.Empty(h.Recs);
            h.Points.Clear();
            await db.SaveChangesAsync();
        }
        await using (var db = OpenMore(path)) Assert.Empty((await db.Set<CxCollHost>().SingleAsync()).Points);
    }

    [Fact]
    public async Task An_inner_property_with_a_json_ignore_attribute_is_stored_because_the_model_counts()
    {
        var path = NewPath();
        await using (var db = OpenMore(path)) { db.Add(new CxJHost { Id = 1, J = new CxJ { Secret = "s", Shown = "v" } }); await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxJHost>().SingleAsync(); Assert.Equal("s", h.J.Secret); Assert.Equal("v", h.J.Shown); }
    }

    [Fact]
    public async Task Complex_values_are_stored_in_an_encrypted_store_and_the_file_does_not_show_them()
    {
        var path = NewPath();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        DbContextOptions<CxDb> Enc() => new DbContextOptionsBuilder<CxDb>()
            .UseJsonColdStoreDatabase(path, s => s.UseEncryptionKey(key).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options;
        await using (var db = new CxDb(Enc())) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = new CxDb(Enc())) Assert.Equal(SampleShown, Show(await db.Set<CxHost>().SingleAsync()));
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(f => f.Contains("records")))
            Assert.DoesNotContain("Ilica 1", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public async Task ExecuteUpdate_on_an_inner_value_is_refused_and_changes_nothing()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path))
        {
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                db.Set<CxHost>().Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.Home.City, "changed")));
        }
        await using (var db = Open(path)) Assert.Equal(SampleShown, Show(await db.Set<CxHost>().SingleAsync()));
    }

    private static string BagShown(CxBag b) => I($"{string.Join(",", b.Tags)}|{string.Join(",", b.Nums)}|{string.Join(",", b.Map.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value))}|{b.Pos.Lat}");

    [Fact]
    public async Task A_change_inside_a_list_array_dictionary_or_class_in_a_complex_type_is_seen_and_saved()
    {
        var path = NewPath();
        await using (var db = OpenMore(path)) { db.Add(new CxBagHost { Id = 1, Bag = new CxBag { Tags = ["a"], Nums = [1, 2], Map = new() { ["k"] = "v" }, Pos = new CxGeo { Lat = 1 } } }); await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxBagHost>().SingleAsync(); Assert.Equal("a|1,2|k=v|1", BagShown(h.Bag)); h.Bag.Tags.Add("b"); await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxBagHost>().SingleAsync(); Assert.Equal("a,b|1,2|k=v|1", BagShown(h.Bag)); h.Bag.Nums[0] = 9; await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxBagHost>().SingleAsync(); Assert.Equal("a,b|9,2|k=v|1", BagShown(h.Bag)); h.Bag.Map["k"] = "v2"; await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) { var h = await db.Set<CxBagHost>().SingleAsync(); Assert.Equal("a,b|9,2|k=v2|1", BagShown(h.Bag)); h.Bag.Pos.Lat = 5; await db.SaveChangesAsync(); }
        await using (var db = OpenMore(path)) Assert.Equal("a,b|9,2|k=v2|5", BagShown((await db.Set<CxBagHost>().SingleAsync()).Bag));
    }

    [Fact]
    public async Task An_unchanged_complex_value_writes_nothing()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        var file = Directory.EnumerateFiles(path, "1.json", SearchOption.AllDirectories).Single(f => f.Contains("records"));
        var before = File.GetLastWriteTimeUtc(file);
        await Task.Delay(50);
        await using (var db = Open(path)) { await db.Set<CxHost>().SingleAsync(); Assert.Equal(0, await db.SaveChangesAsync()); }
        Assert.Equal(before, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public async Task A_change_inside_an_explicit_transaction_in_an_encrypted_store_is_saved_and_a_rollback_discards_it()
    {
        var path = NewPath();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        CxDb OpenEnc() => new(new DbContextOptionsBuilder<CxDb>()
            .UseJsonColdStoreDatabase(path, s => s.UseEncryptionKey(key).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options);
        await using (var db = OpenEnc()) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = OpenEnc())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var h = await db.Set<CxHost>().SingleAsync();
            h.Home.Geo.Lat = 77;
            h.Price = new CxMoney { Amount = 1m, Currency = "USD" };
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        await using (var db = OpenEnc()) Assert.Equal("host1|Ilica 1/Zagreb/77/15.97|Work 2/Split/43.5/16.44|1 USD|S1/t-S1", Show(await db.Set<CxHost>().SingleAsync()));
        await using (var db = OpenEnc())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            (await db.Set<CxHost>().SingleAsync()).Home.City = "rolled back";
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        await using (var db = OpenEnc()) Assert.Equal("Zagreb", (await db.Set<CxHost>().SingleAsync()).Home.City);
    }

    [Fact]
    public async Task ExecuteUpdate_of_another_property_leaves_the_complex_values_as_they_are()
    {
        var path = NewPath();
        await using (var db = Open(path)) { db.Add(Sample(1)); await db.SaveChangesAsync(); }
        await using (var db = Open(path)) await db.Set<CxHost>().Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, "updated"));
        await using (var db = Open(path)) Assert.Equal(SampleShown.Replace("host1", "updated"), Show(await db.Set<CxHost>().SingleAsync()));
    }

    [Fact]
    public async Task An_entity_made_through_a_constructor_that_takes_a_service_is_refused_with_its_names()
    {
        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await using var db = new CxSvcDb(Options<CxSvcDb>(NewPath()));
            db.Add(new CxSvcHost(null) { Id = 1 });
            await db.SaveChangesAsync();
        });
        Assert.Contains("CxSvcHost", ex.Message);
        Assert.Contains("Pos", ex.Message);
    }
}
