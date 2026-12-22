#nullable disable
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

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
