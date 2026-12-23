using JSONColdStore.Infrastructure;

namespace JSONColdStore.Tests;

// The key types whose record name (the key's text) is proven exact, and the types that are checked.
public sealed class JsonColdStoreKeyTextTests
{
    public enum Color { Red = 0, Green = 1, Blue = 2 }

    [Flags]
    public enum Parts { None = 0, A = 1, B = 2, C = 4 }

    private readonly struct Custom
    {
        public override string ToString() => "same";
    }

    private static JsonColdStoreKeyDescriptor Key(params Type[] types) =>
        new(types.Select((type, index) => new JsonColdStorePropertyDescriptor("P" + index, type, null)).ToArray());

    private static void AssertEveryValueHasItsOwnText<T>(params T[] values)
    {
        var key = Key(typeof(T));
        var names = values.Select(value => key.CreateRecordId(value)).ToArray();
        Assert.Equal(values.Length, names.Distinct(StringComparer.Ordinal).Count());
        Assert.False(key.CanNeedCheck);
        Assert.All(values, value => Assert.False(key.NeedsCheck([value])));
    }

    [Fact]
    public void IntegerKeysHaveATextForEachValue()
    {
        AssertEveryValueHasItsOwnText<byte>(0, 1, 9, 10, 100, 255);
        AssertEveryValueHasItsOwnText<sbyte>(sbyte.MinValue, -1, 0, 1, sbyte.MaxValue);
        AssertEveryValueHasItsOwnText<short>(short.MinValue, -1, 0, 1, 10, short.MaxValue);
        AssertEveryValueHasItsOwnText<ushort>(0, 1, 10, ushort.MaxValue);
        AssertEveryValueHasItsOwnText<int>(int.MinValue, -10, -1, 0, 1, 10, 100, int.MaxValue);
        AssertEveryValueHasItsOwnText<uint>(0, 1, 10, uint.MaxValue);
        AssertEveryValueHasItsOwnText<long>(long.MinValue, -1, 0, 1, 10, long.MaxValue);
        AssertEveryValueHasItsOwnText<ulong>(0, 1, 10, ulong.MaxValue - 1, ulong.MaxValue);
        AssertEveryValueHasItsOwnText<int?>(0, 1, -1);
    }

    [Fact]
    public void GuidKeysHaveATextForEachValue() =>
        AssertEveryValueHasItsOwnText(
            Guid.Empty,
            new Guid("00000000-0000-0000-0000-000000000001"),
            new Guid("10000000-0000-0000-0000-000000000000"),
            new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"),
            new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"));

    [Fact]
    public void StringKeysHaveATextForEachValue() =>
        AssertEveryValueHasItsOwnText("a", "A", "a ", " a", "ab", "a\u001Fb", "\u00E4", "a\u0308", "1", "1.0", "01");

    [Fact]
    public void BoolAndCharKeysHaveATextForEachValue()
    {
        AssertEveryValueHasItsOwnText(true, false);
        AssertEveryValueHasItsOwnText('a', 'A', '1', '\u00E9', '\u0301', '~');
    }

    [Fact]
    public void DateOnlyKeysHaveATextForEachValue() =>
        AssertEveryValueHasItsOwnText(
            DateOnly.MinValue,
            DateOnly.MaxValue,
            new DateOnly(2020, 1, 2),
            new DateOnly(2020, 2, 1),
            new DateOnly(2020, 2, 29),
            new DateOnly(2020, 3, 1),
            new DateOnly(1999, 12, 31));

    [Fact]
    public void EnumKeysHaveATextForEachValue()
    {
        AssertEveryValueHasItsOwnText(Color.Red, Color.Green, Color.Blue, (Color)3, (Color)42, (Color)(-1));
        AssertEveryValueHasItsOwnText(Parts.None, Parts.A, Parts.B, Parts.C, Parts.A | Parts.B, Parts.A | Parts.B | Parts.C, (Parts)8);
    }

    [Fact]
    public void EveryOtherKeyTypeIsChecked()
    {
        foreach (var type in new[]
                 {
                     typeof(DateTime), typeof(DateTimeOffset), typeof(TimeOnly), typeof(TimeSpan), typeof(byte[]),
                     typeof(double), typeof(float), typeof(decimal), typeof(Custom), typeof(Half), typeof(nint),
                 })
        {
            var key = Key(type);
            Assert.True(key.CanNeedCheck, type.Name);
        }

        Assert.True(Key(typeof(DateTime)).NeedsCheck([new DateTime(1998, 5, 4, 15, 30, 10)]));
        Assert.True(Key(typeof(byte[])).NeedsCheck([new byte[] { 1 }]));
    }

    [Fact]
    public void ACompositeKeyIsCheckedWhenOnePartIsOfAnotherType()
    {
        var key = Key(typeof(int), typeof(string), typeof(DateTime));
        Assert.True(key.CanNeedCheck);
        Assert.True(key.NeedsCheck([1, "a", new DateTime(1998, 5, 4)]));
    }

    [Fact]
    public void ACompositeKeyOfExactTypesIsCheckedOnlyWhenATextPartHoldsTheSeparator()
    {
        var key = Key(typeof(string), typeof(string));
        Assert.True(key.CanNeedCheck);
        Assert.False(key.NeedsCheck(["a", "b"]));
        Assert.True(key.NeedsCheck(["a\u001Fb", "c"]));
        Assert.True(key.NeedsCheck(["a", "b\u001Fc"]));
        Assert.Equal(key.CreateRecordId(new object?[] { "a\u001Fb", "c" }), key.CreateRecordId(new object?[] { "a", "b\u001Fc" }));

        var chars = Key(typeof(char), typeof(int));
        Assert.True(chars.CanNeedCheck);
        Assert.False(chars.NeedsCheck(['a', 1]));
        Assert.True(chars.NeedsCheck(['\u001F', 1]));

        var numbers = Key(typeof(int), typeof(Guid), typeof(DateOnly));
        Assert.False(numbers.CanNeedCheck);
    }

    [Fact]
    public void TheSameKeyIsWhatTheKeyComparerSaysAndNotTheText()
    {
        var key = Key(typeof(DateTime));
        var a = new DateTime(1998, 5, 4, 15, 30, 10);
        Assert.True(key.KeysEqual([a], [a]));
        Assert.False(key.KeysEqual([a], [a.AddMilliseconds(500)]));
        Assert.False(key.KeysEqual([a], [a.AddTicks(1)]));

        var bytes = Key(typeof(byte[]));
        Assert.True(bytes.KeysEqual([new byte[] { 1, 2 }], [new byte[] { 1, 2 }]));
        Assert.False(bytes.KeysEqual([new byte[] { 1, 2 }], [new byte[] { 1, 3 }]));
    }

    [Fact]
    public void TheMessageShowsAKeyExactly()
    {
        var t = new DateTime(1998, 5, 4, 15, 30, 10, 500);
        Assert.Equal("1998-05-04T15:30:10.5000000", Key(typeof(DateTime)).DescribeKey([t]));
        Assert.Equal("(\"a\\u001Fb\", 1998-05-04T15:30:10.5000000)", Key(typeof(string), typeof(DateTime)).DescribeKey(["a\u001Fb", t]));
        Assert.Equal("010203", Key(typeof(byte[])).DescribeKey([new byte[] { 1, 2, 3 }]));
    }

    [Fact]
    public void ValuesOfOneTypeAreEqualByValueAndNeverByText()
    {
        var t = new DateTime(1998, 5, 4, 15, 30, 10);
        Assert.False(JsonColdStoreValueComparer.ValuesEqual(t, t.AddMilliseconds(500)));
        Assert.True(JsonColdStoreValueComparer.ValuesEqual(t, t));
        Assert.False(JsonColdStoreValueComparer.ValuesEqual(new TimeOnly(10, 0, 0), new TimeOnly(10, 0, 30)));
        Assert.False(JsonColdStoreValueComparer.ValuesEqual(new byte[] { 1 }, new byte[] { 2 }));
        Assert.True(JsonColdStoreValueComparer.ValuesEqual(new byte[] { 1 }, new byte[] { 1 }));
        Assert.True(JsonColdStoreValueComparer.ValuesEqual(5, 5L));
    }
}
