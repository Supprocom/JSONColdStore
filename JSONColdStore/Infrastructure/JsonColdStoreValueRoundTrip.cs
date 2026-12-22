using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// A record holds single property values as JSON. A value of a built-in type reads back as it was written.
/// A value of any other type (BigInteger, a struct with fields, a derived value in a base-typed property) may not:
/// it is written, comes back as another value, and the next save of the entity overwrites the file with that.
/// So such a value is compared at save, and at read, and never stored or used when it does not read back equal.
/// </summary>
internal static class JsonColdStoreValueRoundTrip
{
    internal static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };

    private static readonly ConcurrentDictionary<Type, bool> BuiltIn = new();

    internal static bool IsBuiltIn(Type clrType) => BuiltIn.GetOrAdd(clrType, ComputeBuiltIn);

    private static bool ComputeBuiltIn(Type clrType)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (type.IsEnum
            || type.IsPrimitive
            || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(Uri) || type == typeof(Version))
        {
            return true;
        }

        if (type.IsArray)
            return IsBuiltIn(type.GetElementType()!);

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            var arguments = type.GetGenericArguments();
            if (definition == typeof(List<>) || definition == typeof(HashSet<>))
                return IsBuiltIn(arguments[0]);
            if (definition == typeof(Dictionary<,>))
                return arguments[0] == typeof(string) && IsBuiltIn(arguments[1]);
        }

        return false;
    }

    // At save: a string with half of a two-part character is stored as another character.
    internal static void ThrowIfHalfCharacter(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload,
        IUpdateEntry? entry)
    {
        foreach (var property in descriptor.Properties)
        {
            if (payload.TryGetValue(property.Name, out var value)
                && value is string text
                && HasLoneSurrogate(text))
            {
                throw Lost(descriptor, property, entry, "has half of a two-part character, which is stored as another character");
            }
        }
    }

    // Not called yet (the comparison of values is step 2): a value that does not read back equal.
    internal static void ThrowIfLost(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload,
        IUpdateEntry? entry)
    {
        foreach (var property in descriptor.Properties)
        {
            if (!payload.TryGetValue(property.Name, out var value) || value is null)
                continue;

            if (value is string text)
            {
                if (HasLoneSurrogate(text))
                    throw Lost(descriptor, property, entry, "has half of a two-part character, which is stored as another character");
                continue;
            }

            if (IsBuiltIn(property.ClrType))
                continue;

            string? reason = null;
            try
            {
                // The same read-back as a filter on a value of this type uses.
                var back = JsonColdStoreEntityRecordStore.ReadBack(value, property.ClrType);
                var comparer = property.Metadata?.GetValueComparer();
                var equal = comparer is not null
                    ? comparer.Equals(value, back)
                    : System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(value, back);
                if (!equal)
                    reason = "does not read back as the same value";
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or NotSupportedException or JsonException)
            {
                reason = "cannot be written or read as JSON: " + exception.Message;
            }

            if (reason is not null)
                throw Lost(descriptor, property, entry, reason);
        }
    }

    internal static bool HasLoneSurrogate(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (char.IsHighSurrogate(c))
            {
                if (index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                    index++;
                else
                    return true;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }

    private static DbUpdateException Lost(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStorePropertyDescriptor property,
        IUpdateEntry? entry,
        string reason) =>
        new(
            $"The JSONColdStore entity '{descriptor.EntityName}' property '{property.Name}' of type "
            + $"'{property.ClrType.FullName ?? property.ClrType.Name}' {reason}. Nothing was saved. "
            + "Give the type public properties that hold its value (with setters, or a [JsonConstructor]), "
            + "or use a built-in type for the property.",
            entry is null ? [] : [entry]);

    // At read: the value read, written again, must be the JSON in the file, or the next save would overwrite
    // the file with something else.
    internal static void ThrowIfNotTheFile(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStorePropertyDescriptor property,
        JsonElement fileValue,
        object? value)
    {
        if (value is null || IsBuiltIn(property.ClrType))
            return;

        var again = JsonSerializer.SerializeToElement(value, value.GetType(), WriteOptions);
        if (JsonElement.DeepEquals(again, fileValue))
            return;

        throw new InvalidDataException(
            $"The JSONColdStore entity '{descriptor.EntityName}' property '{property.Name}' of type "
            + $"'{property.ClrType.FullName ?? property.ClrType.Name}' does not read back as what the file holds, "
            + "and the next save would overwrite the file with the value read. Nothing was changed. "
            + "Make the type readable ([JsonConstructor] or [JsonInclude]), or use a built-in type for the property.");
    }
}
