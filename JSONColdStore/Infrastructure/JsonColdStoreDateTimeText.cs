using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Reads a DateTime the way a record stores it. System.Text.Json writes a <see cref="DateTimeKind.Local"/> value
/// as its local time followed by the offset of the machine's zone. At the very ends of the range (year 1 east of
/// UTC, year 9999 west of it) the instant that text names lies outside DateTime's range, so the default parse
/// refuses text the writer itself produced. The local time that was written is the value, with Kind Local.
/// Text that parses the usual way is read the usual way; only text that does not parse, and whose only
/// fault is the offset, is read as local time.
/// </summary>
internal static partial class JsonColdStoreDateTimeText
{
    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)[+-](\d{2}):(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex WrittenLocal();

    private static readonly string[] LocalFormats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    internal static bool TryReadWrittenLocal(string? text, out DateTime value)
    {
        value = default;
        if (text is null)
            return false;

        var match = WrittenLocal().Match(text);
        if (!match.Success || int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) > 14
            || int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) > 59)
        {
            return false;
        }

        if (!DateTime.TryParseExact(match.Groups[1].Value, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return false;

        value = DateTime.SpecifyKind(local, DateTimeKind.Local);
        return true;
    }

    /// <summary>The usual parse of a JSON string, then the written-local-time reading if that fails.</summary>
    internal static bool TryGetDateTime(JsonElement element, out DateTime value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.String)
            return false;

        return element.TryGetDateTime(out value) || TryReadWrittenLocal(element.GetString(), out value);
    }

    internal static DateTime GetDateTime(JsonElement element) =>
        TryGetDateTime(element, out var value) ? value : element.GetDateTime();

    /// <summary>Reads every DateTime of a record (own properties, lists, own classes) with the fallback above.</summary>
    internal sealed class Converter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.TryGetDateTime(out var value))
                    return value;
                if (TryReadWrittenLocal(reader.GetString(), out var local))
                    return local;
            }

            return reader.GetDateTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);

        // A DateTime as the key of a dictionary: read as System.Text.Json reads it, then as written local time.
        // The reader stands on a property name, where its own TryGetDateTime cannot be used.
        // Written as System.Text.Json writes it (the text of the default serializer, '+' not escaped).
        public override DateTime ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var text = reader.GetString();
            try
            {
                return JsonMetadataServices.DateTimeConverter.ReadAsPropertyName(ref reader, typeToConvert, options);
            }
            catch (FormatException)
            {
                if (TryReadWrittenLocal(text, out var local))
                    return local;

                throw;
            }
        }

        public override void WriteAsPropertyName(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            var text = JsonSerializer.Serialize(value);
            writer.WritePropertyName(JsonEncodedText.Encode(text.AsSpan(1, text.Length - 2), JavaScriptEncoder.UnsafeRelaxedJsonEscaping));
        }
    }
}
