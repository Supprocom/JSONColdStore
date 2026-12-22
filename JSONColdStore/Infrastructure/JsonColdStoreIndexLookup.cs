using System.Globalization;
using System.Linq.Expressions;

namespace JSONColdStore.Infrastructure;

// An index file and a record id name a value by Convert.ToString(value, InvariantCulture), and that text is
// not the value for every type. A lookup through a key or index therefore only has to deliver a superset
// of the matching records; the compiled filter always runs over what it delivers.
internal enum JsonColdStoreLookupKind
{
    // The text is looked up as it is: it is the same for the same values (and for no others), or it is
    // shortened the same way for the stored and the searched value.
    Key,

    // One value, several texts (decimal 1.0 and 1.00, DateTimeOffset in another offset, 0.0 and -0.0):
    // the index entries are parsed and compared as a range [v, v].
    Range,

    // No usable text (byte[], a type that arrives as another one): every entry of the index is a candidate.
    All,

    // A number that the property's type can't hold (2.5 for an int): no stored value equals it.
    None,
}

internal sealed record JsonColdStoreLookup(JsonColdStoreLookupKind Kind, object? Value, bool ExactText);

internal static class JsonColdStoreIndexLookup
{
    internal const string NullKeyText = "<null>";

    // A converted property is looked up by the text of the converted value. Where that text is not exact, or
    // the converter gives another value each time, every entry is a candidate. The filter always runs on top.
    internal static JsonColdStoreLookup ForIndex(JsonColdStorePropertyDescriptor property, object? value)
    {
        if (!property.IsConverted || value is null || !TryConvert(property.ClrType, value, out var converted))
            return ForIndex(property.ClrType, value);

        var exact = property.Conversion!.IsStable(converted)
            && property.ToStored(converted) is var stored
            && (stored is byte[] || Classify(stored) is TextKind.Exact or TextKind.Shortened);
        return new JsonColdStoreLookup(
            exact ? JsonColdStoreLookupKind.Key : JsonColdStoreLookupKind.All,
            converted,
            ExactText: false);
    }

    internal static JsonColdStoreLookup? ForKey(JsonColdStorePropertyDescriptor property, object? value)
    {
        if (!property.IsConverted || value is null || !TryConvert(property.ClrType, value, out var converted))
            return ForKey(property.ClrType, value);

        var stored = property.ToStored(converted);
        return stored is not byte[] && string.IsNullOrWhiteSpace(Convert.ToString(stored, CultureInfo.InvariantCulture))
            ? new JsonColdStoreLookup(JsonColdStoreLookupKind.None, converted, ExactText: false)
            : new JsonColdStoreLookup(JsonColdStoreLookupKind.Key, converted, ExactText: false);
    }

    internal static Func<string, bool>? KeyNameMatcher(JsonColdStorePropertyDescriptor property, object value) =>
        property.IsConverted ? null : KeyNameMatcher(property.ClrType, value);

    // Index lookup: always possible, as wide as the value needs.
    internal static JsonColdStoreLookup ForIndex(Type propertyType, object? value)
    {
        if (value is null)
            return new JsonColdStoreLookup(JsonColdStoreLookupKind.Key, null, ExactText: false);

        if (!TryConvert(propertyType, value, out var converted))
        {
            return new JsonColdStoreLookup(
                CannotBeHeld(propertyType, value) ? JsonColdStoreLookupKind.None : JsonColdStoreLookupKind.All,
                value,
                ExactText: false);
        }

        return Classify(converted) switch
        {
            // null is written as the empty text in an index, so the entry of "" also holds the records with null.
            TextKind.Exact => new JsonColdStoreLookup(
                JsonColdStoreLookupKind.Key,
                converted,
                ExactText: !IsNullText(converted) && converted is not ""),
            TextKind.Shortened => new JsonColdStoreLookup(JsonColdStoreLookupKind.Key, converted, ExactText: false),
            TextKind.SeveralTexts => new JsonColdStoreLookup(JsonColdStoreLookupKind.Range, converted, ExactText: false),
            _ => new JsonColdStoreLookup(JsonColdStoreLookupKind.All, converted, ExactText: false),
        };
    }

    // Primary key lookup: reads one record by its id, so only a text that is looked up as it is will do.
    internal static JsonColdStoreLookup? ForKey(Type propertyType, object? value)
    {
        if (value is null)
            return null;

        if (!TryConvert(propertyType, value, out var converted))
        {
            return CannotBeHeld(propertyType, value)
                ? new JsonColdStoreLookup(JsonColdStoreLookupKind.None, value, ExactText: false)
                : null;
        }

        // A key's text can't be empty or white space (saving such a key throws), so no record has it.
        if (string.IsNullOrWhiteSpace(Convert.ToString(converted, CultureInfo.InvariantCulture)))
            return new JsonColdStoreLookup(JsonColdStoreLookupKind.None, converted, ExactText: false);

        return Classify(converted) switch
        {
            TextKind.Exact => new JsonColdStoreLookup(JsonColdStoreLookupKind.Key, converted, ExactText: !IsNullText(converted)),
            TextKind.Shortened => new JsonColdStoreLookup(JsonColdStoreLookupKind.Key, converted, ExactText: false),
            _ => null,
        };
    }

    // A number against a numeric or enum property that it doesn't fit exactly: the comparison is made in
    // the wider type, so no stored value can be equal to it.
    private static bool CannotBeHeld(Type propertyType, object value)
    {
        var target = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        return value is not Enum && IsNumeric(value.GetType()) && (target.IsEnum || IsNumeric(target));
    }

    // For a primary key whose record name can't be built from the searched value: which names might be
    // the searched value, by the value the name reads as. Null: no name tells, every record is read.
    internal static Func<string, bool>? KeyNameMatcher(Type propertyType, object value)
    {
        if (!TryConvert(propertyType, value, out var converted))
            return null;

        switch (converted)
        {
            case decimal wanted:
                return name => !decimal.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var read)
                    || read == wanted;
            case DateTimeOffset wanted:
            {
                // The name stops at whole seconds.
                var seconds = wanted.UtcTicks - wanted.UtcTicks % TimeSpan.TicksPerSecond;
                return name => !DateTimeOffset.TryParse(name, CultureInfo.InvariantCulture, DateTimeStyles.None, out var read)
                    || read.UtcTicks == seconds;
            }

            case float or double when Convert.ToDouble(converted, CultureInfo.InvariantCulture) == 0:
                return name => !double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var read)
                    || read == 0;
            default:
                return null;
        }
    }

    internal static IReadOnlyList<JsonColdStoreRangeConstraint> EqualityRange(object value) =>
    [
        new JsonColdStoreRangeConstraint(value, ExpressionType.GreaterThanOrEqual),
        new JsonColdStoreRangeConstraint(value, ExpressionType.LessThanOrEqual),
    ];

    private enum TextKind
    {
        Exact,
        Shortened,
        SeveralTexts,
        None,
    }

    private static bool IsNullText(object? value) =>
        string.Equals(Convert.ToString(value, CultureInfo.InvariantCulture), NullKeyText, StringComparison.Ordinal);

    // The one list of types whose text is exact is JsonColdStoreKeyDescriptor.HasExactText. The other types
    // are told apart here by what their text does: the same for equal values (looked up as it is, and
    // the filter decides), or not (decimal, DateTimeOffset, 0.0 and -0.0), or nothing usable.
    private static TextKind Classify(object? value)
    {
        switch (value)
        {
            case null:
                return TextKind.Exact;
            case var exact when JsonColdStoreKeyDescriptor.HasExactText(exact.GetType()):
                return TextKind.Exact;
            case DateTime or TimeOnly or TimeSpan:
                return TextKind.Shortened;
            case float f:
                return f == 0 ? TextKind.SeveralTexts : TextKind.Shortened;
            case double d:
                return d == 0 ? TextKind.SeveralTexts : TextKind.Shortened;
            case decimal or DateTimeOffset:
                return TextKind.SeveralTexts;
            default:
                return TextKind.None;
        }
    }

    // The searched value as the property's type, only if no information is lost on the way.
    internal static bool TryConvert(Type propertyType, object value, out object converted)
    {
        converted = value;
        var target = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (target.IsInstanceOfType(value))
            return true;

        if (!IsNumeric(value.GetType()) || value is Enum)
            return false;

        try
        {
            if (target.IsEnum)
            {
                var underlying = Enum.GetUnderlyingType(target);
                var number = Convert.ChangeType(value, underlying, CultureInfo.InvariantCulture);
                if (!RoundTrips(number, value))
                    return false;

                converted = Enum.ToObject(target, number);
                return true;
            }

            if (!IsNumeric(target))
                return false;

            var result = Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
            if (!RoundTrips(result, value))
                return false;

            converted = result;
            return true;
        }
        catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException)
        {
            return false;
        }
    }

    // Converting back gives the original value: nothing was rounded, cut off or wrapped.
    internal static bool RoundTrips(object converted, object original)
    {
        try
        {
            return Equals(
                Convert.ChangeType(converted, original.GetType(), CultureInfo.InvariantCulture),
                original);
        }
        catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException)
        {
            return false;
        }
    }

    internal static bool IsNumeric(Type type) =>
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort)
        || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal) || type == typeof(char);
}
