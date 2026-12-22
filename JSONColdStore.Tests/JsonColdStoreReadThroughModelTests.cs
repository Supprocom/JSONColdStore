#nullable disable
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public class RdPrivSet { public int Id { get; set; } public string Name { get; private set; } = ""; public string Other { get; set; } = "o"; public RdPrivSet() { } public RdPrivSet(string n) { Name = n; } }
public class RdProtSet { public int Id { get; set; } public string Name { get; protected set; } = ""; public string Other { get; set; } = "o"; public RdProtSet() { } public RdProtSet(string n) { Name = n; } }
public class RdIntSet { public int Id { get; set; } public string Name { get; internal set; } = ""; public string Other { get; set; } = "o"; }
public class RdInitSet { public int Id { get; set; } public string Name { get; init; } = ""; public string Other { get; set; } = "o"; }
public class RdKeyPriv { public int Id { get; private set; } public string Name { get; set; } = ""; public string Other { get; set; } = "o"; public RdKeyPriv() { } public RdKeyPriv(int id) { Id = id; } }
public class RdFkPar { public int Id { get; set; } public List<RdFkChi> Kids { get; set; } = []; }
public class RdFkChi { public int Id { get; set; } public int ParId { get; private set; } public RdFkPar Par { get; set; } public string Other { get; set; } = "o"; public RdFkChi() { } public RdFkChi(int p) { ParId = p; } }
public class RdFieldOnly { public int Id { get; set; } string _name = ""; public string Name => _name; public string Other { get; set; } = "o"; public RdFieldOnly() { } public RdFieldOnly(string n) { _name = n; } }
public class RdHasFld { public int Id { get; set; } string _n = ""; public string Name { get => _n; } public string Other { get; set; } = "o"; public RdHasFld() { } public RdHasFld(string n) { _n = n; } }
public class RdPrivFieldProp { public int Id { get; set; } string _hid = ""; public string Other { get; set; } = "o"; public RdPrivFieldProp() { } public RdPrivFieldProp(string n) { _hid = n; } public string Hid => _hid; }
public class RdPrivProp { public int Id { get; set; } string Hidden { get; set; } = ""; public string Other { get; set; } = "o"; public RdPrivProp() { } public RdPrivProp(string n) { Hidden = n; } public string Peek => Hidden; }
public class RdCtorOnly { public RdCtorOnly(int id, string name) { Id = id; Name = name; } public int Id { get; private set; } public string Name { get; private set; } public string Other { get; set; } = "o"; }
public class RdPrivCtor { RdPrivCtor() { } public RdPrivCtor(int id, string name) { Id = id; Name = name; } public int Id { get; set; } public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdThrowCtor { public RdThrowCtor(int id, string name) { Id = id; Name = name ?? throw new ArgumentNullException(nameof(name)); } public int Id { get; private set; } public string Name { get; private set; } public string Other { get; set; } = "o"; }
public class RdJIgnAlways { public int Id { get; set; } [JsonIgnore] public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdJIgnNull { public int Id { get; set; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Name { get; set; } public string Other { get; set; } = "o"; }
public class RdJIgnDef { public int Id { get; set; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int N { get; set; } public string Other { get; set; } = "o"; }
public class RdJName { public int Id { get; set; } [JsonPropertyName("n")] public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdUpperConv : JsonConverter<string> { public override string Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.GetString().ToLower(); public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v.ToUpper()); }
public class RdJConv { public int Id { get; set; } [JsonConverter(typeof(RdUpperConv))] public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdJReq { public int Id { get; set; } [JsonRequired] public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdJIncl { public int Id { get; set; } [JsonInclude] public string Name { get; private set; } = ""; public string Other { get; set; } = "o"; public RdJIncl() { } public RdJIncl(string n) { Name = n; } }
public class RdCConv { public int Id { get; set; } public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }
[JsonNumberHandling(JsonNumberHandling.WriteAsString)] public class RdCNum { public int Id { get; set; } public int N { get; set; } public string Other { get; set; } = "o"; }
public class RdCCtor { [JsonConstructor] public RdCCtor(int id, string name) { Id = id; Name = name + "?"; } public int Id { get; set; } public string Name { get; set; } public string Other { get; set; } = "o"; }
public class RdReq { public int Id { get; set; } public required string Name { get; set; } public string Other { get; set; } = "o"; }
public class RdSideEff { public int Id { get; set; } string _v = ""; public string V { get => _v; set => _v = value + "!"; } public string Other { get; set; } = "o"; }
public class RdValidating { public int Id { get; set; } string _v = ""; public string V { get => _v; set { if (value == "bad") throw new ArgumentException("bad"); _v = value; } } public string Other { get; set; } = "o"; }
public class RdColL { public int Id { get; set; } public List<string> L { get; private set; } = new(); public string Other { get; set; } = "o"; }
public class RdColD { public int Id { get; set; } public Dictionary<string, string> D { get; private set; } = new(); public string Other { get; set; } = "o"; }
public class RdColH { public int Id { get; set; } public HashSet<int> H { get; private set; } = new(); public string Other { get; set; } = "o"; }
public class RdColA { public int Id { get; set; } public string[] A { get; private set; } = []; public string Other { get; set; } = "o"; }
public class RdTwoCase { public int Id { get; set; } public string Name { get; set; } = ""; public string name { get; set; } = ""; public string Other { get; set; } = "o"; }
public class RdOwnPart { public string Code { get; private set; } = ""; public RdOwnPart() { } public RdOwnPart(string c) { Code = c; } }
public class RdOwnHost { public int Id { get; set; } public RdOwnPart Part { get; set; } public string Other { get; set; } = "o"; }
public class RdCtorNeeds { public RdCtorNeeds(int id, int count, string name, int? maybe) { Id = id; Count = count; Name = name; Maybe = maybe; } public int Id { get; private set; } public int Count { get; private set; } public string Name { get; private set; } public int? Maybe { get; private set; } }
public class RdCtorDefault { public RdCtorDefault(int id, int priority = 3, DateTime? when = null) { Id = id; Priority = priority; When = when; } public int Id { get; private set; } public int Priority { get; private set; } public DateTime? When { get; private set; } public string Other { get; set; } = "o"; }
public class RdPlain { public int Id { get; set; } public string Name { get; set; } = ""; public string Other { get; set; } = "o"; }


public sealed class RdDb<T>(DbContextOptions options) : DbContext(options) where T : class
{
    internal static Action<ModelBuilder> Configure = _ => { };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var builder = modelBuilder.Entity<T>();
        if (typeof(T).GetProperty("Id") is not null)
            builder.Property("Id").ValueGeneratedNever();
        Configure(modelBuilder);
    }
}

// Every shape of entity: save, read in a new context, change ANOTHER property, save, read: nothing is lost.
public sealed class JsonColdStoreReadThroughModelTests
{
    private static async Task Matrix<E>(Func<E> make, Func<E, string> show, Action<E> change, Action<ModelBuilder> configure = null)
        where E : class
    {
        RdDb<E>.Configure = configure ?? (_ => { });
        var options = new DbContextOptionsBuilder<RdDb<E>>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-read-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using (var context = new RdDb<E>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(make());
            await context.SaveChangesAsync();
        }

        var expected = show(make());
        await using (var context = new RdDb<E>(options))
            Assert.Equal(expected, show(context.Set<E>().AsNoTracking().Single()));
        await using (var context = new RdDb<E>(options))
        {
            change(context.Set<E>().Single());
            await context.SaveChangesAsync();
        }

        await using (var context = new RdDb<E>(options))
        {
            var changed = make();
            change(changed);
            Assert.Equal(show(changed), show(context.Set<E>().AsNoTracking().Single()));
        }
    }

    [Fact] public Task PrivateSet() => Matrix(() => new RdPrivSet("x"), e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task ProtectedSet() => Matrix(() => new RdProtSet("x"), e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task InternalSet() => Matrix(() => new RdIntSet { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task InitSet() => Matrix(() => new RdInitSet { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact]
    public Task HasFieldProperty() => Matrix(
        () => new RdHasFld("x"),
        e => e.Name + "/" + e.Other,
        e => e.Other = "c",
        m => m.Entity<RdHasFld>().Property(x => x.Name).HasField("_n"));

    [Fact]
    public Task PrivatePropertyMappedByName() => Matrix(
        () => new RdPrivProp("x"),
        e => e.Peek + "/" + e.Other,
        e => e.Other = "c",
        m => m.Entity<RdPrivProp>().Property<string>("Hidden"));

    [Fact] public Task ConstructorWithParameters() => Matrix(() => new RdCtorOnly(1, "x"), e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task PrivateConstructor() => Matrix(() => new RdPrivCtor(1, "x"), e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task ConstructorThatThrowsOnNull() => Matrix(() => new RdThrowCtor(1, "x"), e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task JsonIgnoreAlways() => Matrix(() => new RdJIgnAlways { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task JsonPropertyName() => Matrix(() => new RdJName { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task RequiredProperty() => Matrix(() => new RdReq { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact] public Task SetterWithSideEffectIsNotRunByRead() => Matrix(() => new RdSideEff { V = "x" }, e => e.V + "/" + e.Other, e => e.Other = "c");

    [Fact]
    public Task ListWithPrivateSet() => Matrix(
        () => { var e = new RdColL(); e.L.Add("a"); return e; },
        e => string.Join(",", e.L) + "/" + e.Other,
        e => e.Other = "c");

    [Fact]
    public Task DictionaryWithPrivateSet() => Matrix(
        () => { var e = new RdColD(); e.D["k"] = "v"; return e; },
        e => string.Join(",", e.D) + "/" + e.Other,
        e => e.Other = "c");

    [Fact]
    public Task HashSetWithPrivateSet() => Matrix(
        () => { var e = new RdColH(); e.H.Add(1); return e; },
        e => string.Join(",", e.H) + "/" + e.Other,
        e => e.Other = "c");

    [Fact]
    public Task KeyWithPrivateSet() => Matrix(
        () => new RdKeyPriv(5) { Name = "x" },
        e => e.Id + "/" + e.Name + "/" + e.Other,
        e => e.Other = "c",
        m => m.Entity<RdKeyPriv>().Property(x => x.Id).ValueGeneratedNever());

    [Fact]
    public Task ForeignKeyWithPrivateSet() => Matrix(
        () => new RdFkChi(9) { Id = 1 },
        e => "ParId=" + e.ParId + "/" + e.Other,
        e => e.Other = "c",
        m =>
        {
            m.Entity<RdFkPar>().Property(x => x.Id).ValueGeneratedNever();
            m.Entity<RdFkChi>().HasOne(x => x.Par).WithMany(x => x.Kids).HasForeignKey(x => x.ParId);
        });

    [Fact] public Task PlainControl() => Matrix(() => new RdPlain { Name = "x" }, e => e.Name + "/" + e.Other, e => e.Other = "c");

    [Fact]
    public async Task AValueTheConstructorNeedsThatIsNotInTheFileIsNamedOrNullWhereNullIsAllowed()
    {
        RdDb<RdCtorNeeds>.Configure = _ => { };
        var directory = Path.Combine(Path.GetTempPath(), "jcs-read-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<RdDb<RdCtorNeeds>>().UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options;
        await using (var context = new RdDb<RdCtorNeeds>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RdCtorNeeds(1, 5, "n", 7));
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file);
        // A class version that had neither Name nor Maybe: null is allowed for both.
        var withoutNullable = System.Text.RegularExpressions.Regex.Replace(text, "\"(Name|Maybe)\": [^,\\n]*,?", "");
        File.WriteAllText(file, withoutNullable);
        await using (var context = new RdDb<RdCtorNeeds>(options))
        {
            var read = context.Set<RdCtorNeeds>().AsNoTracking().Single();
            Assert.Equal(5, read.Count);
            Assert.Null(read.Name);
            Assert.Null(read.Maybe);
        }

        // A class version without Count: the type's default, as on 0.2.0, and the records stay readable.
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\"Count\": [^,\\n]*,?", ""));
        await using (var context = new RdDb<RdCtorNeeds>(options))
            Assert.Equal(0, context.Set<RdCtorNeeds>().AsNoTracking().Single().Count);

        // A class version without the key is an error that names it.
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\"Id\": [^,\\n]*,?", ""));
        await using (var context = new RdDb<RdCtorNeeds>(options))
        {
            var ex = Assert.Throws<InvalidDataException>(() => context.Set<RdCtorNeeds>().AsNoTracking().ToList());
            Assert.Contains("'Id'", ex.Message);
        }
    }

    [Fact]
    public async Task AParameterDefaultOfTheConstructorIsWhatAMissingValueGets()
    {
        RdDb<RdCtorDefault>.Configure = _ => { };
        var directory = Path.Combine(Path.GetTempPath(), "jcs-read-" + Guid.NewGuid().ToString("N"));
        var options = new DbContextOptionsBuilder<RdDb<RdCtorDefault>>().UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options;
        await using (var context = new RdDb<RdCtorDefault>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RdCtorDefault(1, 9, new DateTime(2020, 1, 2)));
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file);
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\"(Priority|When)\": [^,\\n]*,?", ""));
        await using var read = new RdDb<RdCtorDefault>(options);
        var row = read.Set<RdCtorDefault>().AsNoTracking().Single();
        Assert.Equal(3, row.Priority);
        Assert.Null(row.When);
    }
}
