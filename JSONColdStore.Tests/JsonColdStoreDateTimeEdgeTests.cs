using System.Globalization;
using System.Text.Json;
using JSONColdStore.Infrastructure;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreDateTimeEdgeTests
{
    private static readonly JsonSerializerOptions Read = new() { Converters = { new JsonColdStoreDateTimeText.Converter() } };

    public sealed class Holder
    {
        public DateTime V { get; set; }
        public DateTime? N { get; set; }
        public List<DateTime> L { get; set; } = [];
    }

    // The text System.Text.Json wrote for a Local value in Zagreb (year 1: +01:03) and in New York (year 9999: -05:00).
    [Theory]
    [InlineData("0001-01-01T00:00:00+01:03", 0L)]
    [InlineData("9999-12-31T23:59:59.9999999-05:00", 3155378975999999999L)]
    [InlineData("0001-01-01T00:00:00.0000001+14:00", 1L)]
    public void TheLocalTimeThatWasWrittenIsReadWithKindLocal(string text, long ticks)
    {
        var json = $"{{\"V\":\"{text}\",\"N\":\"{text}\",\"L\":[\"{text}\",\"{text}\"]}}";
        var holder = JsonSerializer.Deserialize<Holder>(json, Read)!;
        Assert.Equal(ticks, holder.V.Ticks);
        Assert.Equal(DateTimeKind.Local, holder.V.Kind);
        Assert.Equal(ticks, holder.N!.Value.Ticks);
        Assert.Equal(DateTimeKind.Local, holder.N.Value.Kind);
        Assert.All(holder.L, value => { Assert.Equal(ticks, value.Ticks); Assert.Equal(DateTimeKind.Local, value.Kind); });
        Assert.Null(JsonColdStorePlainValueCheck.Check(JsonDocument.Parse($"\"{text}\"").RootElement, typeof(DateTime)));
    }

    // Every other text is read exactly as System.Text.Json reads it, or refused as before.
    [Theory]
    [InlineData("2026-12-22T01:02:03.1234567+05:30")]
    [InlineData("2026-12-22T01:02:03.1234567Z")]
    [InlineData("2026-12-22T01:02:03")]
    [InlineData("0001-01-01T00:00:00")]
    [InlineData("0001-01-01T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59.9999999")]
    [InlineData("not a date")]
    [InlineData("0001-01-01T00:00:00+15:00")]
    [InlineData("0001-02-30T00:00:00+01:03")]
    [InlineData("0001-01-01T00:00:00+01:60")]
    [InlineData("2026-12-22T01:02:03+0530")]
    public void EverythingElseIsAsBefore(string text)
    {
        var json = $"\"{text}\"";
        object expected;
        try { expected = JsonSerializer.Deserialize<DateTime>(json); }
        catch (Exception ex) { expected = ex.GetType(); }
        object actual;
        try { actual = JsonSerializer.Deserialize<DateTime>(json, Read); }
        catch (Exception ex) { actual = ex.GetType(); }

        if (expected is DateTime left && actual is DateTime right)
        {
            Assert.Equal(left.Ticks, right.Ticks);
            Assert.Equal(left.Kind, right.Kind);
        }
        else
        {
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void TheWriterIsNotChanged()
    {
        foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Unspecified })
        {
            var value = new DateTime(2026, 12, 22, 1, 2, 3, kind).AddTicks(1234567);
            Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(value, Read));
        }
    }

    public sealed class WithDictionary
    {
        public Dictionary<DateTime, string> D { get; set; } = [];
    }

    // The keys of a Dictionary<DateTime, ...> are written as before (the writer has no converter) and read as before.
    [Fact]
    public void DictionaryKeysAreWrittenAndReadAsBefore()
    {
        var value = new WithDictionary();
        value.D[new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567)] = "utc";
        value.D[new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Unspecified)] = "unspecified";
        value.D[new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Local)] = "local";
        var plain = JsonSerializer.Serialize(value);
        Assert.Equal(plain, JsonSerializer.Serialize(value, Read));
        var left = JsonSerializer.Deserialize<WithDictionary>(plain)!;
        var right = JsonSerializer.Deserialize<WithDictionary>(plain, Read)!;
        Assert.Equal(left.D.Count, right.D.Count);
        foreach (var pair in left.D)
        {
            var other = right.D.Single(p => p.Key.Ticks == pair.Key.Ticks && p.Key.Kind == pair.Key.Kind);
            Assert.Equal(pair.Value, other.Value);
        }
    }

    // A key at the edge of the range is refused by System.Text.Json; it is read now as the written local time.
    [Fact]
    public void ADictionaryKeyAtTheEdgeIsReadAsTheWrittenLocalTime()
    {
        var json = "{\"D\":{\"0001-01-01T00:00:00+01:03\":\"x\"}}";
        var holder = JsonSerializer.Deserialize<WithDictionary>(json, Read)!;
        var key = Assert.Single(holder.D).Key;
        Assert.Equal(0L, key.Ticks);
        Assert.Equal(DateTimeKind.Local, key.Kind);
    }

    // An integer, null or any other token where a date is expected gives the same error as before.
    [Theory]
    [InlineData("123")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\"2026-12-22\"")]
    public void OtherTokensGiveTheSameErrorAsBefore(string json)
    {
        static (Type? Type, string? Message) Try(string text, JsonSerializerOptions? options)
        {
            try { JsonSerializer.Deserialize<DateTime>(text, options); return (null, null); }
            catch (Exception ex) { return (ex.GetType(), ex.Message); }
        }

        Assert.Equal(Try(json, null), Try(json, Read));
        var holder = "{\"V\":" + json + "}";
        Assert.Equal(TryHolder(holder, null), TryHolder(holder, Read));
        var nullable = "{\"N\":" + json + "}";
        Assert.Equal(TryHolder(nullable, null), TryHolder(nullable, Read));
    }

    private static (Type? Type, string? Message) TryHolder(string text, JsonSerializerOptions? options)
    {
        try { JsonSerializer.Deserialize<Holder>(text, options); return (null, null); }
        catch (Exception ex) { return (ex.GetType(), ex.Message); }
    }
}
