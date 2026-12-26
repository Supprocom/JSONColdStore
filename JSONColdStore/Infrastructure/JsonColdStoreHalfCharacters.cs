using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// A string with half of a two-part character (a lone surrogate) is stored as another character, so what is read back
/// is not what was saved. Such a value is refused at save: a string, a char, an element of a list or an array, a key or a
/// value of a dictionary, a value inside a complex property. A string inside a class of the app's own that is a property
/// value, or inside a JsonObject, is not looked into.
/// </summary>
internal static class JsonColdStoreHalfCharacters
{
    // System.Text.Json's default MaxDepth, which records are written with: nothing nested deeper is stored.
    private const int SerializerMaxDepth = 64;

    internal static void ThrowIfAny(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload,
        IUpdateEntry? entry)
    {
        foreach (var (name, value) in payload)
        {
            if (value is not null && Holds(value, 0))
            {
                throw new DbUpdateException(
                    $"The JSONColdStore entity '{descriptor.EntityName}' property '{name}' has half of a two-part "
                    + "character, which is stored as another character. Nothing was saved.",
                    entry is null ? [] : [entry]);
            }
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

    // False for a type that cannot hold a string or a char: numbers, dates, ids, enums.
    private static bool CanHoldText(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return !(type.IsEnum
            || (type.IsPrimitive && type != typeof(char))
            || type == typeof(decimal) || type == typeof(Guid) || type == typeof(DateTime)
            || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(DateOnly)
            || type == typeof(TimeOnly));
    }

    private static bool Holds(object value, int depth)
    {
        switch (value)
        {
            case string text:
                return HasLoneSurrogate(text);
            case char character:
                return char.IsSurrogate(character);
            case byte[]:
                return false;
            case Array array when !CanHoldText(array.GetType().GetElementType()!):
                return false;
            case IEnumerable when value.GetType().IsGenericType
                && value.GetType().GetGenericArguments().All(argument => !CanHoldText(argument)):
                return false;
            case IDictionary dictionary:
                if (depth >= SerializerMaxDepth)
                    return false;
                foreach (DictionaryEntry pair in dictionary)
                {
                    if ((pair.Key is not null && Holds(pair.Key, depth + 1))
                        || (pair.Value is not null && Holds(pair.Value, depth + 1)))
                    {
                        return true;
                    }
                }

                return false;
            case IEnumerable sequence:
                if (depth >= SerializerMaxDepth)
                    return false;
                foreach (var element in sequence)
                {
                    if (element is not null && Holds(element, depth + 1))
                        return true;
                }

                return false;
            default:
                return false;
        }
    }
}
