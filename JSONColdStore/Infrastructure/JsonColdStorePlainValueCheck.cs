using System.Text.Json;
using System.Text.Json.Serialization;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Decides whether a JSON value found in a hand-editable record fits the CLR type of its
/// property. The serializer then performs the safe conversions: whole numbers into long,
/// double or decimal, fractional numbers into double or decimal, and enums given as a
/// name or as a number. Everything else is reported so it can be named in an error.
/// </summary>
internal static class JsonColdStorePlainValueCheck
{
    private const int RawValueLimit = 60;

    private static readonly JsonSerializerOptions EnumNameOptions = new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Returns <see langword="null"/> when the value fits, otherwise the reason it does not.</summary>
    internal static string? Check(JsonElement value, Type propertyType)
    {
        var underlying = Nullable.GetUnderlyingType(propertyType);
        var type = underlying ?? propertyType;

        if (value.ValueKind == JsonValueKind.Null)
        {
            return underlying is null && type.IsValueType
                ? "null is not allowed for a property that is not nullable"
                : null;
        }

        if (type == typeof(string))
            return value.ValueKind == JsonValueKind.String ? null : "a string is expected";

        if (type == typeof(bool))
        {
            return value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? null
                : "true or false is expected";
        }

        if (type.IsEnum)
            return CheckEnum(value, type);

        if (type == typeof(Guid))
            return value.ValueKind == JsonValueKind.String && value.TryGetGuid(out _) ? null : "a GUID string is expected";

        if (type == typeof(DateTime))
        {
            return JsonColdStoreDateTimeText.TryGetDateTime(value, out _)
                ? null
                : "an ISO 8601 date and time string is expected";
        }

        if (type == typeof(DateTimeOffset))
        {
            return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _)
                ? null
                : "an ISO 8601 date and time string is expected";
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.SByte => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetSByte(out _)),
            TypeCode.Byte => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetByte(out _)),
            TypeCode.Int16 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetInt16(out _)),
            TypeCode.UInt16 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetUInt16(out _)),
            TypeCode.Int32 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)),
            TypeCode.UInt32 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out _)),
            TypeCode.Int64 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _)),
            TypeCode.UInt64 => Whole(value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out _)),
            TypeCode.Single => Number(value.ValueKind == JsonValueKind.Number
                && value.TryGetSingle(out var single)
                && float.IsFinite(single)),
            TypeCode.Double => Number(value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out var number)
                && double.IsFinite(number)),
            TypeCode.Decimal => Number(value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _)),
            _ => null,
        };
    }

    /// <summary>The value as written in the file, shortened for messages.</summary>
    internal static string Describe(JsonElement value)
    {
        var raw = value.GetRawText();
        return raw.Length > RawValueLimit ? raw[..RawValueLimit] + "..." : raw;
    }

    /// <summary>A short readable type name, with <c>?</c> for nullable value types.</summary>
    internal static string DescribeType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        return underlying is null ? type.Name : underlying.Name + "?";
    }

    private static string? Whole(bool fits) =>
        fits ? null : "a whole number that fits the type is expected";

    private static string? Number(bool fits) =>
        fits ? null : "a finite number that fits the type is expected";

    private static bool SerializerReads(JsonElement value, Type enumType)
    {
        try
        {
            _ = value.Deserialize(enumType, EnumNameOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? CheckEnum(JsonElement value, Type enumType)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            // The serializer also knows names given by [JsonStringEnumMemberName], which Enum does not.
            return Enum.TryParse(enumType, value.GetString(), ignoreCase: true, out _) || SerializerReads(value, enumType)
                ? null
                : "the text is not a member name of the enum";
        }

        if (value.ValueKind != JsonValueKind.Number)
            return "an enum member name or number is expected";

        if (!value.TryGetInt64(out var whole))
            return "a whole number is expected for an enum";

        try
        {
            _ = Convert.ChangeType(whole, Enum.GetUnderlyingType(enumType), System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }
        catch (OverflowException)
        {
            return "the number is outside the range of the enum";
        }
    }
}
