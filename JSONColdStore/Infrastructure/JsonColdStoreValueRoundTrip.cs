using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// A record holds a value as JSON, and not every value comes back from its JSON as it was: a struct with fields, a
/// property without a setter, a derived value in a base-typed property, a type without a public form. Such a value
/// stops the save. It is written and read here exactly as a record writes and reads it, and then compared: the same
/// type and the same content of every field, and for a collection the same elements.
/// </summary>
internal static class JsonColdStoreValueRoundTrip
{
    private static readonly ConcurrentDictionary<Type, bool> ExactScalars = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> ComparedFields = new();

    /// <summary>Checks every value of the payload, or only those of the named properties.</summary>
    internal static void ThrowIfLost(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload,
        object entity,
        IUpdateEntry? entry,
        IReadOnlySet<string>? onlyProperties = null)
    {
        foreach (var property in descriptor.Properties)
        {
            if (onlyProperties?.Contains(property.Name) == false || IsConvertedKey(property.Metadata))
                continue;

            if (payload.TryGetValue(property.Name, out var value))
                Check(property.Name, property.ClrType, value);
        }

        if (descriptor.EntityType is null || onlyProperties is not null)
            return;

        foreach (var complexProperty in descriptor.EntityType.GetComplexProperties())
        {
            if (payload.TryGetValue(complexProperty.Name, out var value))
                CheckComplex(complexProperty, value, complexProperty.Name);
        }

        void CheckComplex(IComplexProperty complexProperty, object? value, string path)
        {
            switch (value)
            {
                case List<object?> items:
                    for (var index = 0; index < items.Count; index++)
                        CheckComplex(complexProperty, items[index], $"{path}[{index}]");
                    break;
                case Dictionary<string, object?> members:
                    foreach (var property in complexProperty.ComplexType.GetProperties())
                        Check(path + "." + property.Name, property.ClrType, members[property.Name]);
                    foreach (var nested in complexProperty.ComplexType.GetComplexProperties())
                        CheckComplex(nested, members[nested.Name], path + "." + nested.Name);
                    break;
            }
        }

        void Check(string path, Type propertyType, object? value)
        {
            if (value is null || IsSurelyExact(propertyType, value))
                return;

            string reason;
            Exception? cause = null;
            try
            {
                var back = JsonColdStoreEntityRecordStore.ReadBack(value, propertyType, descriptor.EntityName, path);
                var difference = Difference(value, back, string.Empty, new HashSet<(object, object)>(PairComparer.Instance));
                if (difference is null)
                    return;

                reason = difference.Length == 0
                    ? "It comes back as another value."
                    : $"Its '{difference.TrimStart('.')}' comes back as another value.";
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                // Whatever the type's own code throws here, it would throw at every read of the record.
                cause = exception;
                reason = (exception.InnerException ?? exception).Message;
            }

            var held = value.GetType();
            var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
            IReadOnlyList<IUpdateEntry> entries = entry is null ? [] : [entry];
            throw new DbUpdateException(
                $"The JSONColdStore entity '{descriptor.EntityName}' property '{path}' of type '{type}'"
                + (held == type ? string.Empty : $", which holds a '{held}',")
                + $" would not come back from the store as it is, in the record with the key "
                + $"{descriptor.Key.DescribeKey(descriptor.Key.GetKeyValues(entity, entry))}. {reason} Nothing was saved. "
                + "Give the type public properties with setters or a [JsonConstructor], use a built-in type for the property, "
                + "or put [JsonIgnore] on a member that need not be stored.",
                cause,
                entries);
        }
    }

    // The app has allowed this key to be stored without its converter. Such a key is found by its stored text and never
    // by the value read back (JsonColdStoreKeyCheck), so it is not compared.
    private static bool IsConvertedKey(IProperty? property) =>
        property is not null
        && (property.IsKey() || property.IsForeignKey())
        && property.GetValueConverter() is not null;

    // The values nearly every property has: they come back exactly, so they are not written twice.
    private static bool IsSurelyExact(Type propertyType, object value)
    {
        var type = value.GetType();
        if (IsExactScalar(type))
            return type == (Nullable.GetUnderlyingType(propertyType) ?? propertyType) && IsPlainNumberOrDate(value);

        Type? element = null;
        if (type.IsSZArray)
        {
            element = type.GetElementType();
        }
        else if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            var arguments = type.GetGenericArguments();
            if (definition == typeof(List<>) || definition == typeof(HashSet<>))
                element = arguments[0];
            else if (definition == typeof(Dictionary<,>) && arguments[0] == typeof(string))
                element = arguments[1];
        }

        if (element is null || (type != propertyType && !IsSequenceInterface(propertyType, element)))
            return false;

        element = Nullable.GetUnderlyingType(element) ?? element;
        if (!IsExactScalar(element) || element == typeof(DateTime))
            return false;
        if (element == typeof(double))
            return value is IEnumerable<double> doubles && doubles.All(double.IsFinite);
        if (element == typeof(float))
            return value is IEnumerable<float> floats && floats.All(float.IsFinite);

        return true;
    }

    private static bool IsSequenceInterface(Type propertyType, Type element) =>
        propertyType.IsInterface
        && propertyType.IsGenericType
        && propertyType.GetGenericArguments() is [var argument]
        && argument == element
        && propertyType.GetGenericTypeDefinition() is var definition
        && (definition == typeof(IEnumerable<>) || definition == typeof(ICollection<>) || definition == typeof(IList<>)
            || definition == typeof(IReadOnlyCollection<>) || definition == typeof(IReadOnlyList<>));

    // A number JSON has no text for cannot be written. A local time inside the hour that a clock change leaves out
    // comes back moved by that hour.
    private static bool IsPlainNumberOrDate(object value) => value switch
    {
        double number => double.IsFinite(number),
        float number => float.IsFinite(number),
        DateTime time => time.Kind != DateTimeKind.Local,
        _ => true,
    };

    private static bool IsExactScalar(Type type) => ExactScalars.GetOrAdd(type, static candidate =>
        candidate.IsEnum
            ? !candidate.IsDefined(typeof(JsonConverterAttribute), inherit: false)
            : (candidate.IsPrimitive && candidate != typeof(IntPtr) && candidate != typeof(UIntPtr))
                || candidate == typeof(string) || candidate == typeof(decimal) || candidate == typeof(Guid)
                || candidate == typeof(DateTime) || candidate == typeof(DateTimeOffset) || candidate == typeof(DateOnly)
                || candidate == typeof(TimeOnly) || candidate == typeof(TimeSpan));

    // Null when both are the same, otherwise the path of the first difference (empty for the value itself).
    private static string? Difference(object? left, object? right, string path, HashSet<(object, object)> compared)
    {
        if (ReferenceEquals(left, right))
            return null;
        if (left is null || right is null)
            return path;
        if (SameSimpleValue(left, right) is { } same)
            return same ? null : path;

        var type = left.GetType();
        if (!type.IsValueType && !compared.Add((left, right)))
            return null;

        if (left is IEnumerable sequence)
        {
            // Another collection of the framework with the same elements is accepted: a property typed as an interface
            // comes back as a List or a Dictionary. A collection class of the app's own may hold more than elements.
            if (right is not IEnumerable other || (!IsFramework(type) && type != right.GetType()))
                return path;

            return ElementDifference(sequence, other, path, compared)
                ?? (IsFramework(type) ? null : FieldDifference(type, left, right, path, compared));
        }

        if (type != right.GetType())
            return path;

        var difference = FieldDifference(type, left, right, path, compared);

        // A field that differs is accepted when the type itself says both are equal and both are stored the same,
        // for example a cached value.
        return difference is not null && OverridesEquals(type) && left.Equals(right)
            && string.Equals(
                JsonColdStoreEntityRecordStore.ToJson(left),
                JsonColdStoreEntityRecordStore.ToJson(right),
                StringComparison.Ordinal)
                ? null
                : difference;
    }

    // Null when the type is not a simple one.
    private static bool? SameSimpleValue(object left, object right)
    {
        switch (left)
        {
            case string text:
                return right is string otherText && string.Equals(text, otherText, StringComparison.Ordinal);
            case DateTime time:
                return right is DateTime otherTime && time.Ticks == otherTime.Ticks && time.Kind == otherTime.Kind;
            case DateTimeOffset time:
                return right is DateTimeOffset otherOffset && time.EqualsExact(otherOffset);
            case double number:
                return right is double otherDouble && number.Equals(otherDouble)
                    && (double.IsNaN(number) || double.IsNegative(number) == double.IsNegative(otherDouble));
            case float number:
                return right is float otherFloat && number.Equals(otherFloat)
                    && (float.IsNaN(number) || float.IsNegative(number) == float.IsNegative(otherFloat));
            case Uri uri:
                return right is Uri otherUri
                    && string.Equals(uri.OriginalString, otherUri.OriginalString, StringComparison.Ordinal);
            case JsonElement json:
                return right is JsonElement otherJson && JsonElement.DeepEquals(json, otherJson);
            case JsonDocument document:
                return right is JsonDocument otherDocument
                    && JsonElement.DeepEquals(document.RootElement, otherDocument.RootElement);
            case JsonNode node:
                return right is JsonNode otherNode && JsonNode.DeepEquals(node, otherNode);
            case ReadOnlyMemory<byte> bytes:
                return right is ReadOnlyMemory<byte> otherBytes && bytes.Span.SequenceEqual(otherBytes.Span);
            case Memory<byte> bytes:
                return right is Memory<byte> otherMemory && bytes.Span.SequenceEqual(otherMemory.Span);
            case Delegate:
                return right is Delegate;
        }

        var type = left.GetType();
        if (type.IsPrimitive || type.IsEnum
            || left is decimal or Guid or DateOnly or TimeOnly or TimeSpan or Half or Int128 or UInt128 or Version or Type)
        {
            return left.Equals(right);
        }

        return null;
    }

    private static string? ElementDifference(
        IEnumerable left,
        IEnumerable right,
        string path,
        HashSet<(object, object)> compared)
    {
        var first = left.Cast<object?>().ToList();
        var second = right.Cast<object?>().ToList();
        if (first.Count != second.Count)
            return path;

        var before = IsUnordered(left.GetType()) ? new HashSet<(object, object)>(compared, compared.Comparer) : null;
        string? difference = null;
        for (var index = 0; index < first.Count && difference is null; index++)
            difference = Difference(first[index], second[index], $"{path}[{index}]", compared);
        if (difference is null || before is null)
            return difference;

        // A set or a dictionary may come back in another order. Elements that are the same are stored the same.
        var byText = second
            .GroupBy(element => JsonColdStoreEntityRecordStore.ToJson(element), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        foreach (var element in first)
        {
            if (!byText.TryGetValue(JsonColdStoreEntityRecordStore.ToJson(element), out var candidates))
                return path;

            var match = candidates.FindIndex(candidate =>
                Difference(element, candidate, path, new HashSet<(object, object)>(before, before.Comparer)) is null);
            if (match < 0)
                return path;

            candidates.RemoveAt(match);
        }

        return null;
    }

    private static bool IsUnordered(Type type) =>
        typeof(IDictionary).IsAssignableFrom(type)
        || type.GetInterfaces().Any(candidate => candidate.IsGenericType
            && candidate.GetGenericTypeDefinition() is var definition
            && (definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>)
                || definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)));

    private static string? FieldDifference(
        Type type,
        object left,
        object right,
        string path,
        HashSet<(object, object)> compared)
    {
        foreach (var field in ComparedFields.GetOrAdd(type, FindComparedFields))
        {
            var difference = Difference(
                field.GetValue(left),
                field.GetValue(right),
                path + "." + MemberName(field),
                compared);
            if (difference is not null)
                return difference;
        }

        return null;
    }

    // Every instance field, private and inherited ones too, except delegates and what the type marks as not stored.
    // Of a collection only the fields the app's own classes declare: the elements are compared by themselves.
    private static FieldInfo[] FindComparedFields(Type type)
    {
        const BindingFlags Declared =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var isCollection = typeof(IEnumerable).IsAssignableFrom(type);
        var fields = new List<FieldInfo>();
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (isCollection && IsFramework(current))
                break;

            var ignored = current.GetProperties(Declared)
                .Where(IsIgnored)
                .SelectMany(property => new[] { property.Name, "_" + property.Name, "m_" + property.Name })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            fields.AddRange(current.GetFields(Declared).Where(field =>
                !typeof(Delegate).IsAssignableFrom(field.FieldType)
                && !field.FieldType.IsPointer
                && !field.FieldType.IsFunctionPointer
                && !field.IsDefined(typeof(NonSerializedAttribute), inherit: false)
                && !IsIgnored(field)
                && !ignored.Contains(MemberName(field))));
        }

        return [.. fields];
    }

    private static bool IsIgnored(MemberInfo member) =>
        member.GetCustomAttribute<JsonIgnoreAttribute>(inherit: false) is { Condition: JsonIgnoreCondition.Always };

    // The property's name for the field the compiler makes for it ("<Name>k__BackingField").
    private static string MemberName(FieldInfo field) =>
        field.Name.StartsWith('<') && field.Name.IndexOf('>') is > 1 and var end ? field.Name[1..end] : field.Name;

    private static bool OverridesEquals(Type type) =>
        type.GetMethod(nameof(object.Equals), [typeof(object)])?.DeclaringType is { } declaring
        && declaring != typeof(object)
        && declaring != typeof(ValueType);

    // An array has the assembly of its elements, and the compiler puts the types it makes for a collection expression
    // or an iterator into the app's own assembly.
    private static bool IsFramework(Type type) =>
        type.IsArray
        || type.Name.StartsWith('<')
        || type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
        || (type.Assembly.GetName().Name is { } name
            && (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal)));

    private sealed class PairComparer : IEqualityComparer<(object, object)>
    {
        internal static readonly PairComparer Instance = new();

        public bool Equals((object, object) x, (object, object) y) =>
            ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((object, object) pair) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Item1), RuntimeHelpers.GetHashCode(pair.Item2));
    }
}
