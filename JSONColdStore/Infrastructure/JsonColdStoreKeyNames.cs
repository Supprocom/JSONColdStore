using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using JSONColdStore.Storage;

namespace JSONColdStore.Infrastructure;

/// <summary>The names one key's record can have.</summary>
internal readonly record struct JsonColdStoreNames(
    // The record id made of the key's text, as before; null when that name can't be a file name.
    string? OldId,
    // The record id made of the exact form of the key.
    string ExactId,
    // Whether the key's text gives the key back, so that a new record may take the old name.
    bool OldIsExact);

/// <summary>
/// Every key gets its own file. A key whose text is exact keeps the name made of that text. Any other key,
/// and a key whose name is taken or too long, gets a name made of its exact form. A lookup tries both.
/// </summary>
internal static class JsonColdStoreKeyNames
{
    internal static JsonColdStoreNames For(JsonColdStoreKeyDescriptor key, IReadOnlyList<object?> keyValues)
    {
        var oldId = key.CreateRecordIdFromValues(keyValues);
        var oldIsExact = !oldId.StartsWith(JsonColdStoreNameEncoder.ExactIdMarker);
        for (var index = 0; index < keyValues.Count; index++)
            oldIsExact &= TextIsExact(Named(key.Properties[index], keyValues[index]), keyValues.Count > 1);

        var fits = JsonColdStoreNameEncoder.GetRecordFileNameLength(oldId) <= JsonColdStoreNameEncoder.MaxFileNameLength;
        return new JsonColdStoreNames(
            fits ? oldId : null,
            JsonColdStoreNameEncoder.CreateExactId(ExactText(key, keyValues)),
            fits && oldIsExact);
    }

    // One text per key: what tells two keys apart, also where their old names do not.
    internal static string ExactText(JsonColdStoreKeyDescriptor key, IReadOnlyList<object?> keyValues) =>
        string.Join('\u001F', keyValues.Select((value, index) => Part(Stored(key.Properties[index], value))));

    // A key of a type that is not read back as it was written (a struct with a constructor and no setters comes
    // back as its default value) says nothing about which record this is: every instance is its own.
    internal static string Identity(JsonColdStoreEntityDescriptor descriptor, object entity) =>
        descriptor.Key.ReadsBackExactly()
            ? ExactText(descriptor.Key, descriptor.Key.GetKeyValues(entity))
            : "\u001E" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(entity)
                .ToString(CultureInfo.InvariantCulture);

    // Groups keys as the lookups find them: by the exact text, or by the key's comparer where a key has
    // several spellings.
    internal static IEqualityComparer<IReadOnlyList<object?>> Grouping(JsonColdStoreKeyDescriptor key) =>
        new KeyGrouping(key, HasSeveralSpellings(key));

    private sealed class KeyGrouping(JsonColdStoreKeyDescriptor key, bool byComparer)
        : IEqualityComparer<IReadOnlyList<object?>>
    {
        public bool Equals(IReadOnlyList<object?>? left, IReadOnlyList<object?>? right) =>
            left is not null && right is not null
            && (byComparer ? key.KeysEqual(left, right) : ExactText(key, left) == ExactText(key, right));

        public int GetHashCode(IReadOnlyList<object?> values)
        {
            if (!byComparer)
                return ExactText(key, values).GetHashCode(StringComparison.Ordinal);

            var hash = new HashCode();
            for (var index = 0; index < values.Count; index++)
            {
                var property = key.Properties[index];
                var value = values[index];
                var comparer = property.Metadata?.GetKeyValueComparer();
                hash.Add(value is null
                    ? 0
                    : comparer is not null && property.ClrType.IsInstanceOfType(value)
                        ? comparer.GetHashCode(value)
                        : System.Collections.StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
            }

            return hash.ToHashCode();
        }
    }

    // Keys of these types are equal under more than one text (1.0 and 1.00, 0.0 and -0.0, a comparer that
    // ignores case), so an old record can have a name that the searched value does not give.
    internal static bool HasSeveralSpellings(JsonColdStoreKeyDescriptor key) =>
        key.Properties.Any(property =>
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            return type == typeof(decimal) || type == typeof(double) || type == typeof(float)
                || property.Metadata?.FindAnnotation("ValueComparer") is not null
                || property.Metadata?.FindAnnotation("ValueComparerType") is not null
                // A runtime model keeps no annotation: a text comparer is asked directly.
                || (type == typeof(string) && property.Metadata?.GetKeyValueComparer() is { } comparer
                    && (comparer.Equals("a", "A") || comparer.Equals("a", "a ")));
        });

    // The value the old name is made of. To be pointed at ToProviderKeyValue when keys apply converters.
    private static object? Named(JsonColdStorePropertyDescriptor property, object? value) => value;

    // The value as stored: after the model's converter.
    private static object? Stored(JsonColdStorePropertyDescriptor property, object? value) =>
        value is not null && property.Metadata?.GetValueConverter() is { } converter
            ? converter.ConvertToProvider(value)
            : value;

    private static bool TextIsExact(object? value, bool composite) => value switch
    {
        string text => !composite || !text.Contains('\u001F'),
        char character => !composite || character != '\u001F',
        DateTime dateTime => dateTime.Ticks % TimeSpan.TicksPerSecond == 0,
        DateTimeOffset moment => moment.Ticks % TimeSpan.TicksPerSecond == 0,
        TimeOnly time => time.Ticks % TimeSpan.TicksPerMinute == 0,
        byte or sbyte or short or ushort or int or uint or long or ulong or bool or Guid or DateOnly
            or decimal or double or float or TimeSpan or Enum => true,
        _ => false,
    };

    private static string Part(object? value) => value switch
    {
        null => "",
        string text => Escape(text),
        char character => Escape(character.ToString()),
        DateTime dateTime => dateTime.Ticks.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset moment => string.Create(CultureInfo.InvariantCulture, $"{moment.Ticks}/{moment.Offset.Ticks}"),
        TimeOnly time => time.Ticks.ToString(CultureInfo.InvariantCulture),
        TimeSpan span => span.Ticks.ToString(CultureInfo.InvariantCulture),
        decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
        double number => number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture),
        float number => number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        byte or sbyte or short or ushort or int or uint or long or ulong or bool or Guid or Enum =>
            Convert.ToString(value, CultureInfo.InvariantCulture)!,
        DateOnly date => date.DayNumber.ToString(CultureInfo.InvariantCulture),
        _ => Escape(JsonColdStoreEntityRecordStore.ToJson(value)),
    };

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\u001F", "\\u001F", StringComparison.Ordinal);
}
