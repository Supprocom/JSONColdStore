#nullable disable
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Tests;

public enum RdMode { A, B }

public enum RdByte : byte { Zero, One }

public enum RdCase { a = 1, A = 2 }

public enum RdNamed
{
    First,
    [JsonStringEnumMemberName("second-name")]
    Second,
}

public record RdDefaults(
    int Id,
    DateTime D = default,
    Guid G = default,
    RdMode E = RdMode.B,
    RdMode? NE = RdMode.B,
    int? NI = 5,
    decimal M = 1.5m,
    string S = "x",
    string NS = null,
    int Plain = 0);

public class RdEnumHolder
{
    public int Id { get; set; }

    public RdByte B { get; set; }

    public RdCase C { get; set; }

    public RdNamed N { get; set; }
}

public record RdGrown(int Id, string Text)
{
    public string Extra { get; set; } = "x";

    public int Number { get; set; } = 5;

    public bool Flag { get; set; } = true;

    public int? Maybe { get; set; } = 7;

    public string Init { get; init; } = "i";

    internal string Show() => $"{Id} {Text} {Extra ?? "null"} {Number} {Flag} {Maybe?.ToString() ?? "null"} {Init ?? "null"}";
}

public record RdGrownSaved(int Id)
{
    public string Text { get; set; }

    public string Extra { get; set; } = "x";
}

public record RdGrownWatched(int Id)
{
    public string Extra { get; set; } = "x";

    public string Other { get; set; } = "o";
}

public class RdGrownPart(string code)
{
    public string Code { get; private set; } = code;

    public string Note { get; set; } = "n";
}

public class RdGrownHost
{
    public int Id { get; set; }

    public RdGrownPart Part { get; set; }
}

public class RdGrownWithServices
{
    public RdGrownWithServices(int id)
    {
        Id = id;
    }

    private RdGrownWithServices(DbContext context, ILazyLoader loader, int id)
    {
        Context = context;
        Loader = loader;
        Id = id;
    }

    internal DbContext Context { get; }

    internal ILazyLoader Loader { get; }

    public int Id { get; private set; }

    public string Extra { get; set; } = "x";
}

public class RdGrownOnlyContext
{
    public RdGrownOnlyContext()
        : this(null)
    {
    }

    private RdGrownOnlyContext(DbContext context) => Context = context;

    internal DbContext Context { get; }

    public int Id { get; set; }

    public string Extra { get; set; } = "x";
}

// What a record that lacks a value, or holds an enum as text, reads back as: what the serializer gives.
public sealed class JsonColdStoreReadDefaultsTests
{
    private static (DbContextOptions<RdDb<T>> Options, string Directory) Store<T>() where T : class
    {
        RdDb<T>.Configure = _ => { };
        var directory = Path.Combine(Path.GetTempPath(), "jcs-read-" + Guid.NewGuid().ToString("N"));
        return (new DbContextOptionsBuilder<RdDb<T>>().UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans)).Options, directory);
    }

    [Fact]
    public async Task AValueTheConstructorHasADefaultForIsWhatAMissingValueGets()
    {
        var (options, directory) = Store<RdDefaults>();
        await using (var context = new RdDb<RdDefaults>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RdDefaults(1, new DateTime(2020, 1, 2), Guid.NewGuid(), RdMode.A, RdMode.A, 9, 7.5m, "s", "ns", 4));
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file);
        File.WriteAllText(file, Regex.Replace(text, "\"(D|G|E|NE|NI|M|S|NS|Plain)\": [^\\n]*?(,|(?=\\n}))\\s*", ""));
        await using var read = new RdDb<RdDefaults>(options);
        var row = read.Set<RdDefaults>().AsNoTracking().Single();
        Assert.Equal(default, row.D);
        Assert.Equal(Guid.Empty, row.G);
        Assert.Equal(RdMode.B, row.E);
        Assert.Equal(RdMode.B, row.NE);
        Assert.Equal(5, row.NI);
        Assert.Equal(1.5m, row.M);
        Assert.Equal("x", row.S);
        Assert.Null(row.NS);
        Assert.Equal(0, row.Plain);
    }

    // Saves the entity, takes the named values out of its stored file, and gives the options and that file.
    private static async Task<(DbContextOptions<RdDb<T>> Options, string File)> StoredWithout<T>(
        T entity,
        string[] missing,
        Action<ModelBuilder> configure = null)
        where T : class
    {
        var (options, directory) = Store<T>();
        RdDb<T>.Configure = configure ?? (_ => { });
        await using (var context = new RdDb<T>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(entity);
            await context.SaveChangesAsync();
        }

        var file = Directory
            .EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
            .Single(path => path.Contains(Path.DirectorySeparatorChar + "records" + Path.DirectorySeparatorChar)
                && JsonNode.Parse(File.ReadAllText(path)).AsObject().ContainsKey(missing[0]));
        var record = JsonNode.Parse(File.ReadAllText(file)).AsObject();
        foreach (var name in missing)
            Assert.True(record.Remove(name));
        File.WriteAllText(file, record.ToJsonString());
        return (options, file);
    }

    [Theory]
    [InlineData("Extra", "1 text x 50 False 70 init")]
    [InlineData("Number", "1 text extra 5 False 70 init")]
    [InlineData("Flag", "1 text extra 50 True 70 init")]
    [InlineData("Maybe", "1 text extra 50 False 7 init")]
    [InlineData("Init", "1 text extra 50 False 70 i")]
    [InlineData("Extra,Number,Flag,Maybe,Init", "1 text x 5 True 7 i")]
    [InlineData("Text,Extra", "1  x 50 False 70 init")]
    public async Task AMissingValueTheConstructorDoesNotTakeKeepsWhatTheClassGivesIt(string missing, string expected)
    {
        var (options, _) = await StoredWithout(
            new RdGrown(1, "text") { Extra = "extra", Number = 50, Flag = false, Maybe = 70, Init = "init" },
            missing.Split(','));

        await using var untracked = new RdDb<RdGrown>(options);
        Assert.Equal(expected, untracked.Set<RdGrown>().AsNoTracking().Single().Show());
        await using var tracked = new RdDb<RdGrown>(options);
        Assert.Equal(expected, (await tracked.Set<RdGrown>().FindAsync(1)).Show());
    }

    [Fact]
    public async Task ANullInTheFileStaysNullBesideAMissingValue()
    {
        var (options, _) = await StoredWithout(
            new RdGrown(1, "text") { Extra = null, Number = 50, Flag = false, Maybe = null, Init = null },
            ["Number"]);

        await using var context = new RdDb<RdGrown>(options);
        Assert.Equal("1 text null 5 False null null", context.Set<RdGrown>().AsNoTracking().Single().Show());
    }

    [Fact]
    public async Task AMissingValueOfAnOwnedTypeKeepsWhatTheClassGivesIt()
    {
        var (options, _) = await StoredWithout(
            new RdGrownHost { Id = 1, Part = new RdGrownPart("code") { Note = "note" } },
            ["Note"],
            model => model.Entity<RdGrownHost>().OwnsOne(host => host.Part));

        await using var context = new RdDb<RdGrownHost>(options);
        var part = context.Set<RdGrownHost>().Single().Part;
        Assert.Equal("code", part.Code);
        Assert.Equal("n", part.Note);
    }

    [Fact]
    public async Task AMissingValueIsKeptWhenTheConstructorAlsoTakesServices()
    {
        var (options, _) = await StoredWithout(new RdGrownWithServices(1) { Extra = "extra" }, ["Extra"]);

        await using var context = new RdDb<RdGrownWithServices>(options);
        var row = context.Set<RdGrownWithServices>().Single();
        Assert.Same(context, row.Context);
        Assert.NotNull(row.Loader);
        Assert.Equal(1, row.Id);
        Assert.Equal("x", row.Extra);
    }

    [Fact]
    public async Task AMissingValueIsKeptWhenTheContextIsAllThatAConstructorTakes()
    {
        var (options, _) = await StoredWithout(new RdGrownOnlyContext { Id = 1, Extra = "extra" }, ["Extra"]);

        await using var context = new RdDb<RdGrownOnlyContext>(options);
        Assert.Equal("x", context.Set<RdGrownOnlyContext>().Single().Extra);
    }

    [Fact]
    public async Task SavingAnotherChangeWritesTheInitialValueOfAMissingOne()
    {
        var (options, file) = await StoredWithout(new RdGrownSaved(1) { Text = "text", Extra = "extra" }, ["Extra"]);

        await using (var context = new RdDb<RdGrownSaved>(options))
        {
            context.Set<RdGrownSaved>().Single().Text = "changed";
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        var saved = JsonNode.Parse(File.ReadAllText(file));
        Assert.Equal("changed", (string)saved["Text"]);
        Assert.Equal("x", (string)saved["Extra"]);
    }

    [Fact]
    public async Task AMaterializationInterceptorSeesTheInitialValueAndItsOwnChangeStays()
    {
        var (options, _) = await StoredWithout(new RdGrownWatched(1) { Extra = "extra", Other = "other" }, ["Extra"]);
        var watcher = new Watcher();

        await using var context = new RdDb<RdGrownWatched>(
            new DbContextOptionsBuilder<RdDb<RdGrownWatched>>(options).AddInterceptors(watcher).Options);
        var row = context.Set<RdGrownWatched>().AsNoTracking().Single();
        Assert.Equal(["x"], watcher.Seen);
        Assert.Equal("x, seen", row.Extra);
        Assert.Equal("other", row.Other);
    }

    private sealed class Watcher : IMaterializationInterceptor
    {
        internal List<string> Seen { get; } = [];

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            var row = (RdGrownWatched)entity;
            Seen.Add(row.Extra);
            row.Extra += ", seen";
            return row;
        }
    }

    private static async Task<(RdDb<RdEnumHolder> Context, string File)> EnumFile(string replaceFrom, string replaceTo)
    {
        var (options, directory) = Store<RdEnumHolder>();
        await using (var context = new RdDb<RdEnumHolder>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RdEnumHolder { Id = 1 });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(file, Regex.Replace(File.ReadAllText(file), replaceFrom, replaceTo));
        return (new RdDb<RdEnumHolder>(options), file);
    }

    [Fact]
    public async Task ANumberThatDoesNotFitTheEnumIsAnErrorNotACutOffValue()
    {
        var (context, _) = await EnumFile("\"B\": 0", "\"B\": 300");
        await using (context)
            Assert.ThrowsAny<Exception>(() => context.Set<RdEnumHolder>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task EnumNamesAreReadAsTheSerializerReadsThem()
    {
        var (context, _) = await EnumFile("\"C\": 0", "\"C\": \"A\"");
        await using (context)
            Assert.Equal(RdCase.A, context.Set<RdEnumHolder>().AsNoTracking().Single().C);

        var (lower, _) = await EnumFile("\"C\": 0", "\"C\": \"a\"");
        await using (lower)
            Assert.Equal(RdCase.a, lower.Set<RdEnumHolder>().AsNoTracking().Single().C);

        var (named, _) = await EnumFile("\"N\": 0", "\"N\": \"second-name\"");
        await using (named)
            Assert.Equal(RdNamed.Second, named.Set<RdEnumHolder>().AsNoTracking().Single().N);

        var (ignoreCase, _) = await EnumFile("\"N\": 0", "\"N\": \"first\"");
        await using (ignoreCase)
            Assert.Equal(RdNamed.First, ignoreCase.Set<RdEnumHolder>().AsNoTracking().Single().N);
    }
}
