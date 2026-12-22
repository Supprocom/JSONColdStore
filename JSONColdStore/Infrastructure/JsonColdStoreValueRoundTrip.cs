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
/// computed property, a derived value in a base-typed property, a type without a public form. Such a value stops the
/// save when something is lost that can be seen from outside: a public property or field, an element, the type itself,
/// or everything (its JSON is empty). It is written and read here exactly as a record writes and reads it, and then
/// compared. When only members that nobody outside sees differ, the value is saved and those members are reported.
/// </summary>
internal static class JsonColdStoreValueRoundTrip
{
    private static readonly ConcurrentDictionary<Type, bool> ExactScalars = new();
    private static readonly ConcurrentDictionary<Type, ComparedField[]> ComparedFields = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ComputedProperties = new();

    /// <summary>Whether the payload has a value whose stored JSON may say more than the value read from it.</summary>
    internal static bool HasInexactValue(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload) =>
        Values(descriptor, payload).Any(value => !IsSurelyExact(value.Type, value.Value));

    /// <summary>
    /// For an update: a value that the stored JSON reads back to is left as that JSON, whatever the type makes of it.
    /// A file may hold more than its value shows, and writing the value anew would lose that. Returns the paths of the
    /// values that were left.
    /// </summary>
    internal static IReadOnlySet<string> KeepStored(
        JsonColdStoreEntityDescriptor descriptor,
        IDictionary<string, object?> payload,
        JsonElement stored)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (stored.ValueKind != JsonValueKind.Object)
            return kept;

        foreach (var property in descriptor.Properties.Where(property => !IsFoundByItsText(property)))
            Keep(payload, property.Name, property.StoredType, property.Name, stored);
        foreach (var complexProperty in descriptor.EntityType?.GetComplexProperties() ?? [])
            KeepComplex(complexProperty, payload, complexProperty.Name, stored);

        return kept;

        void Keep(IDictionary<string, object?> members, string name, Type type, string path, JsonElement parent)
        {
            if (members.TryGetValue(name, out var value)
                && !IsSurelyExact(type, value)
                && JsonColdStoreEntityRecordStore.TryGetJsonProperty(parent, name, out var json)
                && ReadsBackAs(value, json, type, descriptor.EntityName, path))
            {
                members[name] = json;
                kept.Add(path);
            }
        }

        void KeepComplex(IComplexProperty complexProperty, IDictionary<string, object?> members, string path, JsonElement parent)
        {
            if (!members.TryGetValue(complexProperty.Name, out var value)
                || !JsonColdStoreEntityRecordStore.TryGetJsonProperty(parent, complexProperty.Name, out var json))
            {
                return;
            }

            if (value is Dictionary<string, object?> nested)
                KeepMembers(complexProperty.ComplexType, nested, path, json);
            else if (value is List<object?> items && json.ValueKind == JsonValueKind.Array)
            {
                var storedItems = json.EnumerateArray().ToArray();
                var places = StoredPlaces(complexProperty.ComplexType, items, storedItems, descriptor.EntityName, path);
                for (var index = 0; index < items.Count; index++)
                {
                    if (places[index] is { } place && items[index] is Dictionary<string, object?> item)
                        KeepMembers(complexProperty.ComplexType, item, $"{path}[{index}]", storedItems[place]);
                }
            }
        }

        void KeepMembers(IComplexType type, Dictionary<string, object?> members, string path, JsonElement json)
        {
            if (json.ValueKind != JsonValueKind.Object)
                return;

            foreach (var property in type.GetProperties())
                Keep(members, property.Name, property.ClrType, path + "." + property.Name, json);
            foreach (var nested in type.GetComplexProperties())
                KeepComplex(nested, members, path + "." + nested.Name, json);
        }
    }

    // Which stored item each item is: the one that has all its values, at the same place or another. What is left over
    // was changed at its place, provided that none was added or removed.
    private static int?[] StoredPlaces(
        IComplexType type,
        List<object?> items,
        JsonElement[] stored,
        string entityName,
        string path)
    {
        var places = new int?[items.Count];
        var free = Enumerable.Range(0, stored.Length).ToList();
        for (var index = 0; index < items.Count && index < stored.Length; index++)
        {
            if (IsSameItem(type, items[index], stored[index], entityName, path))
            {
                places[index] = index;
                free.Remove(index);
            }
        }

        for (var index = 0; index < items.Count && free.Count > 0; index++)
        {
            if (places[index] is not null)
                continue;

            var found = free.FindIndex(place => IsSameItem(type, items[index], stored[place], entityName, path));
            if (found < 0)
                continue;

            places[index] = free[found];
            free.RemoveAt(found);
        }

        if (items.Count == stored.Length)
        {
            foreach (var place in free)
                places[place] ??= place;
        }

        return places;
    }

    private static bool IsSameItem(IComplexType type, object? item, JsonElement json, string entityName, string path)
    {
        if (item is not Dictionary<string, object?> members)
            return json.ValueKind == JsonValueKind.Null;
        if (json.ValueKind != JsonValueKind.Object)
            return false;

        return type.GetProperties().All(property =>
                JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, property.Name, out var value)
                && ReadsBackAs(members[property.Name], value, property.ClrType, entityName, path + "." + property.Name))
            && type.GetComplexProperties().All(nested =>
                JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, nested.Name, out var value)
                && (members[nested.Name] is List<object?> items
                    ? value.ValueKind == JsonValueKind.Array
                        && value.GetArrayLength() == items.Count
                        && value.EnumerateArray().Zip(items).All(pair =>
                            IsSameItem(nested.ComplexType, pair.Second, pair.First, entityName, path))
                    : IsSameItem(nested.ComplexType, members[nested.Name], value, entityName, path)));
    }

    // A value that differs only in what nobody outside sees is another one when it is written differently.
    private static bool ReadsBackAs(object? value, JsonElement json, Type type, string entityName, string path)
    {
        try
        {
            var read = JsonColdStoreEntityRecordStore.ConvertJsonValue(json, type, entityName, path);
            var result = new Comparison().Compare(value, read);
            return result.Lost is null && (result.Hidden.Count == 0 || HaveOneText(value, read));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // JSON that the type can't read is not this value.
            return false;
        }
    }

    private static bool HaveOneText(object? left, object? right) =>
        TextOf(left) is { } text && string.Equals(text, TextOf(right), StringComparison.Ordinal);

    // The JSON of a value, or null when it has none: a private field may hold anything.
    private static string? TextOf(object? value)
    {
        try
        {
            return JsonColdStoreEntityRecordStore.ToJson(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks every value of the payload except the kept ones. Returns the members that nobody outside sees and that do
    /// not come back.
    /// </summary>
    internal static IReadOnlyCollection<JsonColdStoreHiddenMember> ThrowIfLost(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload,
        IReadOnlySet<string> kept,
        object entity,
        IUpdateEntry? entry)
    {
        var hidden = new HashSet<JsonColdStoreHiddenMember>();
        foreach (var (path, type, shownType, value) in Values(descriptor, payload))
        {
            if (value is not null && !kept.Contains(path) && !IsSurelyExact(type, value))
                Check(path, type, shownType, value);
        }

        return hidden;

        void Check(string path, Type type, Type shownType, object value)
        {
            string reason;
            Exception? cause = null;
            try
            {
                var back = JsonColdStoreEntityRecordStore.ReadBack(value, type, descriptor.EntityName, path);
                var result = new Comparison().Compare(value, back);
                if (result.Lost is null)
                {
                    hidden.UnionWith(result.Hidden);
                    return;
                }

                reason = result.Lost.Length == 0
                    ? "It comes back as another value."
                    : $"Its '{result.Lost.TrimStart('.')}' comes back as another value.";
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                // Whatever the type's own code throws here, it would throw at every read of the record.
                cause = exception;
                // The type's own message can quote the value: it stays in the inner exception.
                var thrown = exception.InnerException ?? exception;
                reason = descriptor.Key.ShowsValues ? thrown.Message : $"Reading it back fails with {thrown.GetType().Name}.";
            }

            var held = value.GetType();
            var shown = Nullable.GetUnderlyingType(shownType) ?? shownType;
            IReadOnlyList<IUpdateEntry> entries = entry is null ? [] : [entry];
            throw new DbUpdateException(
                $"The JSONColdStore entity '{descriptor.EntityName}' property '{path}' of type '{shown}'"
                + (held == shown ? string.Empty : type == shownType ? $", which holds a '{held}'," : $", converted to a '{held}',")
                + $" would not come back from the store as it is, in the record with the key "
                + $"{descriptor.Key.ShowKey(descriptor.Key.GetKeyValues(entity, entry))}. {reason} Nothing was saved. "
                + "Give the type public properties with setters or a [JsonConstructor], use a built-in type for the property, "
                + "or put [JsonIgnore] on a member that need not be stored.",
                cause,
                entries);
        }
    }

    // Every value of the payload with its path, those inside complex properties too. The type is the one the files hold;
    // for a converted property it is the provider's, and the shown type is the property's own.
    private static IEnumerable<(string Path, Type Type, Type ShownType, object? Value)> Values(
        JsonColdStoreEntityDescriptor descriptor,
        IReadOnlyDictionary<string, object?> payload)
    {
        foreach (var property in descriptor.Properties)
        {
            if (!IsFoundByItsText(property) && payload.TryGetValue(property.Name, out var value))
                yield return (property.Name, property.StoredType, property.ClrType, value);
        }

        foreach (var complexProperty in descriptor.EntityType?.GetComplexProperties() ?? [])
        {
            if (!payload.TryGetValue(complexProperty.Name, out var value))
                continue;

            foreach (var inner in ComplexValues(complexProperty, value, complexProperty.Name))
                yield return inner;
        }
    }

    private static IEnumerable<(string Path, Type Type, Type ShownType, object? Value)> ComplexValues(
        IComplexProperty complexProperty,
        object? value,
        string path)
    {
        if (value is List<object?> items)
        {
            for (var index = 0; index < items.Count; index++)
            {
                foreach (var inner in ComplexValues(complexProperty, items[index], $"{path}[{index}]"))
                    yield return inner;
            }
        }
        else if (value is Dictionary<string, object?> members)
        {
            foreach (var property in complexProperty.ComplexType.GetProperties())
                yield return (path + "." + property.Name, property.ClrType, property.ClrType, members[property.Name]);
            foreach (var nested in complexProperty.ComplexType.GetComplexProperties())
            {
                foreach (var inner in ComplexValues(nested, members[nested.Name], path + "." + nested.Name))
                    yield return inner;
            }
        }
    }

    // The app has allowed this key to be stored without its converter. Such a key is found by its stored text and never
    // by the value read back (JsonColdStoreKeyCheck), so it is not compared. A converted key is a value like any other.
    private static bool IsFoundByItsText(JsonColdStorePropertyDescriptor property) =>
        !property.IsConverted
        && property.Metadata is { } metadata
        && (metadata.IsKey() || metadata.IsForeignKey())
        && metadata.GetValueConverter() is not null;

    // The values nearly every property has: they come back exactly, so they are not written twice.
    private static bool IsSurelyExact(Type propertyType, object? value)
    {
        if (value is null)
            return IsReadAsNullOnlyFromNull(Nullable.GetUnderlyingType(propertyType) ?? propertyType);

        var type = value.GetType();
        if (IsExactScalar(type))
            return type == (Nullable.GetUnderlyingType(propertyType) ?? propertyType) && IsPlainNumberOrDate(value);

        var element = ElementOfExactCollection(type);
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

    // The element of a collection that comes back in its order, with everything it holds.
    private static Type? ElementOfExactCollection(Type type)
    {
        if (type.IsSZArray)
            return type.GetElementType();
        if (!type.IsGenericType)
            return null;

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if (definition == typeof(List<>) || definition == typeof(HashSet<>))
            return arguments[0];

        return definition == typeof(Dictionary<,>) && arguments[0] == typeof(string) ? arguments[1] : null;
    }

    // Another type may read JSON that is not null as null.
    private static bool IsReadAsNullOnlyFromNull(Type type) =>
        IsExactScalar(type)
        || (ElementOfExactCollection(type) is { } element && IsExactScalar(Nullable.GetUnderlyingType(element) ?? element));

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
            case Thrown thrown:
                return thrown.Equals(right);
        }

        var type = left.GetType();
        if (type.IsPrimitive || type.IsEnum
            || left is decimal or Guid or DateOnly or TimeOnly or TimeSpan or Half or Int128 or UInt128 or Version or Type)
        {
            return left.Equals(right);
        }

        return null;
    }

    private static bool IsUnordered(Type type) =>
        typeof(IDictionary).IsAssignableFrom(type)
        || type.GetInterfaces().Any(candidate => candidate.IsGenericType
            && candidate.GetGenericTypeDefinition() is var definition
            && (definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>)
                || definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)));

    // What a comparison found: the path of the first thing lost that can be seen from outside (empty for the value
    // itself), or else the members that nobody outside sees and that differ.
    private sealed record Result(string? Lost, IReadOnlyCollection<JsonColdStoreHiddenMember> Hidden)
    {
        internal static readonly Result Same = new(null, []);

        internal static readonly Result Another = new(string.Empty, []);

        internal static Result LostAt(string path) => new(path, []);

        internal Result With(Result other) =>
            other.Hidden.Count == 0 ? this
            : Hidden.Count == 0 ? other
            : new Result(Lost, Hidden.Concat(other.Hidden).ToHashSet());
    }

    // What a property threw instead of giving a value.
    private sealed record Thrown(Type Exception);

    /// <summary>Compares a value with the one its JSON gives back.</summary>
    private sealed class Comparison
    {
        // The result of every pair of objects met so far. While a pair is being compared it counts as the same, so that
        // objects which refer to each other end.
        private readonly Dictionary<(object, object), Result> _known = new(PairComparer.Instance);

        // The same for objects met below a private field. There only the fields are compared: whether such an object
        // shows its difference does not matter, and its properties may do anything, such as wait for a task.
        private readonly Dictionary<(object, object), Result> _knownBelowPrivate = new(PairComparer.Instance);
        private bool _belowPrivate;

        // The types whose computed properties are being read.
        private readonly HashSet<Type> _computing = [];

        internal Result Compare(object? left, object? right)
        {
            if (ReferenceEquals(left, right))
                return Result.Same;
            if (left is null || right is null)
                return Result.Another;
            if (SameSimpleValue(left, right) is { } same)
                return same ? Result.Same : Result.Another;
            if (left.GetType().IsValueType)
                return CompareContent(left, right);

            var results = _belowPrivate ? _knownBelowPrivate : _known;
            if (results.TryGetValue((left, right), out var known))
                return known;

            results[(left, right)] = Result.Same;
            return results[(left, right)] = CompareContent(left, right);
        }

        private Result CompareField(ComparedField field, object left, object right)
        {
            var outer = _belowPrivate;
            _belowPrivate |= !field.IsVisible;
            var inner = Compare(field.Field.GetValue(left), field.Field.GetValue(right));
            _belowPrivate = outer;
            if (inner.Lost is null)
                return inner;

            return field.IsVisible
                ? Result.LostAt("." + field.Name + inner.Lost)
                : new Result(null, [new JsonColdStoreHiddenMember(field.Field.DeclaringType!, field.Name)]);
        }

        private Result CompareContent(object left, object right)
        {
            var type = left.GetType();
            var result = Result.Same;
            if (left is IEnumerable sequence)
            {
                // A sequence that is worked out while it is read may never end.
                if (_belowPrivate && left is not ICollection && IsWorkedOut(type))
                    return Result.Another;

                // Another collection of the framework with the same elements is accepted: a property typed as an interface
                // comes back as a List or a Dictionary. A collection class of the app's own may hold more than elements.
                if (right is not IEnumerable other || (!IsFramework(type) && type != right.GetType()))
                    return Result.Another;

                result = CompareElements(sequence, other);
                if (result.Lost is not null || IsFramework(type))
                    return result;
            }
            else if (type != right.GetType())
            {
                return Result.Another;
            }

            foreach (var field in ComparedFields.GetOrAdd(type, FindComparedFields))
            {
                var inner = CompareField(field, left, right);
                if (inner.Lost is not null)
                    return inner;

                result = result.With(inner);
            }

            // With the same fields, whatever the type computes from them is the same.
            if (result.Hidden.Count == 0 || _belowPrivate)
                return result;

            var computed = CompareComputed(type, left, right);
            if (computed.Lost is not null)
                return computed;

            // A type whose JSON says nothing at all of what it holds.
            if (left is not IEnumerable && TextOf(left) == "{}")
                return Result.Another;

            // The type itself says that both are equal, for example with a cached value in it.
            return OverridesEquals(type) && left.Equals(right) && HaveOneText(left, right)
                ? Result.Same
                : result.With(computed);
        }

        // The public properties without a field of their own show what the hidden fields hold.
        private Result CompareComputed(Type type, object left, object right)
        {
            var result = Result.Same;
            var isFirst = _computing.Add(type);
            foreach (var property in ComputedProperties.GetOrAdd(type, FindComputedProperties))
            {
                var value = Read(property, left);
                var again = Read(property, left);

                // A new object at each call, of a type that is being computed already: it would never end, and what it
                // shows is shown there.
                if (value is not null && !ReferenceEquals(value, again) && _computing.Contains(value.GetType()))
                    continue;

                var inner = Compare(value, Read(property, right));
                if (inner.Lost is null)
                {
                    result = result.With(inner);
                    continue;
                }

                // A property that gives another value at each call, like the current time, loses nothing.
                if (Compare(value, Read(property, left)).Lost is null)
                {
                    result = Result.LostAt("." + property.Name + inner.Lost);
                    break;
                }
            }

            if (isFirst)
                _computing.Remove(type);

            return result;
        }

        private static object? Read(PropertyInfo property, object target)
        {
            try
            {
                return property.GetValue(target);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is { } thrown and not OutOfMemoryException)
            {
                return new Thrown(thrown.GetType());
            }
        }

        private Result CompareElements(IEnumerable left, IEnumerable right)
        {
            var first = left.Cast<object?>().ToList();
            var second = right.Cast<object?>().ToList();
            if (first.Count != second.Count)
                return Result.Another;

            var result = Result.Same;
            for (var index = 0; index < first.Count; index++)
            {
                var inner = Compare(first[index], second[index]);
                if (inner.Lost is not null)
                {
                    return IsUnordered(left.GetType())
                        ? CompareInAnyOrder(first, second)
                        : Result.LostAt($"[{index}]" + inner.Lost);
                }

                result = result.With(inner);
            }

            return result;
        }

        // A set or a dictionary may come back in another order. Elements that are the same are stored the same.
        private Result CompareInAnyOrder(List<object?> first, List<object?> second)
        {
            var byText = second
                .GroupBy(element => TextOf(element) ?? string.Empty, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            var result = Result.Same;
            foreach (var element in first)
            {
                if (!byText.TryGetValue(TextOf(element) ?? string.Empty, out var candidates))
                    return Result.Another;

                var match = candidates.FindIndex(candidate => Compare(element, candidate).Lost is null);
                if (match < 0)
                    return Result.Another;

                result = result.With(Compare(element, candidates[match]));
                candidates.RemoveAt(match);
            }

            return result;
        }
    }

    // A field, the name of its member, and whether that member can be seen from outside.
    private sealed record ComparedField(FieldInfo Field, string Name, bool IsVisible);

    private const BindingFlags Declared =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // Every instance field, private and inherited ones too, except delegates and what the type marks as not stored.
    private static ComparedField[] FindComparedFields(Type type)
    {
        var fields = new List<ComparedField>();
        foreach (var current in ComparedTypes(type))
        {
            var ignored = current.GetProperties(Declared)
                .Where(IsIgnored)
                .SelectMany(property => new[] { property.Name, "_" + property.Name, "m_" + property.Name })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            fields.AddRange(current.GetFields(Declared)
                .Where(field =>
                    !typeof(Delegate).IsAssignableFrom(field.FieldType)
                    && !field.FieldType.IsPointer
                    && !field.FieldType.IsFunctionPointer
                    && !field.IsDefined(typeof(NonSerializedAttribute), inherit: false)
                    && !IsIgnored(field)
                    && !ignored.Contains(MemberName(field)))
                .Select(field => new ComparedField(
                    field,
                    MemberName(field),
                    field.IsPublic
                        || current.GetProperties(Declared).Any(property =>
                            BackingFieldName(property) == field.Name && property.GetMethod?.IsPublic == true))));
        }

        return [.. fields];
    }

    // The public properties that no field of the compiler's stands for.
    private static PropertyInfo[] FindComputedProperties(Type type) =>
        ComparedTypes(type)
            .SelectMany(current => current.GetProperties(Declared).Where(property =>
                property.GetMethod?.IsPublic == true
                && property.GetIndexParameters().Length == 0
                && !property.PropertyType.IsByRef
                && !property.PropertyType.IsByRefLike
                && !property.PropertyType.IsPointer
                && !property.PropertyType.IsFunctionPointer
                && !typeof(Delegate).IsAssignableFrom(property.PropertyType)
                && !IsIgnored(property)
                && current.GetField(BackingFieldName(property), Declared) is null))
            .ToArray();

    // The type and its base types. Of a collection only the app's own classes: the elements are compared by themselves.
    private static IEnumerable<Type> ComparedTypes(Type type)
    {
        var isCollection = typeof(IEnumerable).IsAssignableFrom(type);
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (isCollection && IsFramework(current))
                yield break;

            yield return current;
        }
    }

    private static bool IsIgnored(MemberInfo member) =>
        member.GetCustomAttribute<JsonIgnoreAttribute>(inherit: false) is { Condition: JsonIgnoreCondition.Always };

    private static string BackingFieldName(PropertyInfo property) => $"<{property.Name}>k__BackingField";

    // The property's name for the field the compiler makes for it ("<Name>k__BackingField").
    private static string MemberName(FieldInfo field) =>
        field.Name.StartsWith('<') && field.Name.IndexOf('>') is > 1 and var end ? field.Name[1..end] : field.Name;

    // An iterator of the compiler's or of LINQ.
    private static bool IsWorkedOut(Type type) =>
        type.Name.StartsWith('<')
        || type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
        || type.Namespace == "System.Linq";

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

/// <summary>A member that nobody outside its type sees, and that a record does not give back.</summary>
internal sealed record JsonColdStoreHiddenMember(Type Type, string Name);
