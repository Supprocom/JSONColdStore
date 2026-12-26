using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Infrastructure;

// A class of the app's own is plain when its JSON can be read back: every member that reading sets is built-in or
// plain, or a collection of those, and there is no converter of its own. Decided once per type from the serializer's
// type information. Whether what is read back holds all of the value is checked on every copy.
internal static class JsonColdStorePlainTypes
{
    private static readonly ConcurrentDictionary<Type, bool> Plain = new();
    private static readonly ConcurrentDictionary<Type, bool> Unchanging = new();

    private static readonly JsonSerializerOptions InfoOptions = new() { TypeInfoResolver = JsonColdStoreMembers.Resolver };

    // As a record is written, without the computed members.
    private static readonly JsonSerializerOptions CompareOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { LeaveOutComputed } },
    };

    internal static bool IsPlain(Type type) => Plain.GetOrAdd(type, static candidate => IsPlain(candidate, []));

    /// <summary>
    /// Whether a value of the type stays as it is once made: every field, inherited ones too, is read-only and of
    /// such a type. An instance of it needs no copy.
    /// </summary>
    internal static bool CannotChange(Type type) =>
        Unchanging.GetOrAdd(type, static candidate => CannotChange(candidate, []));

    private static bool CannotChange(Type type, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (JsonColdStoreCollections.IsBuiltIn(type))
            return true;
        if (type.IsArray || type.IsInterface || type.IsAbstract || type == typeof(object))
            return false;

        // a type that holds itself is decided by its other fields
        if (!seen.Add(type))
            return true;

        for (var current = type; current is not null && current != typeof(object) && current != typeof(ValueType); current = current.BaseType)
        {
            var fields = current.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (!fields.All(field => field.IsInitOnly && CannotChange(field.FieldType, seen)))
                return false;
        }

        return true;
    }

    private static bool IsPlain(Type type, HashSet<Type> seen)
    {
        if (!type.IsClass || type.IsAbstract || type.IsArray || type == typeof(string) || type == typeof(object)
            || JsonColdStoreCollections.IsBuiltIn(type))
        {
            return false;
        }

        // a type that holds itself is decided by its other members
        if (!seen.Add(type))
            return true;

        try
        {
            var info = InfoOptions.GetTypeInfo(type);
            if (info.Kind != JsonTypeInfoKind.Object || info.PolymorphismOptions is not null)
                return false;

            // A member that nothing sets (a computed one) says nothing about whether the value can be read back.
            return info.Properties.All(property =>
                property.Get is null
                || (property.Set is null && property.AssociatedParameter is null)
                || (!property.IsExtensionData
                    && property.CustomConverter is null
                    && IsMember(property.PropertyType, seen)));
        }
        catch (Exception)
        {
            // the serializer cannot describe the type: it is not plain, and is compared as without a comparer
            return false;
        }
    }

    private static bool IsMember(Type type, HashSet<Type> seen) =>
        JsonColdStoreCollections.IsBuiltIn(type)
        || JsonColdStoreCollections.FindElementType(type, member => IsMember(member, seen)) is not null
        || IsPlain(type, seen);

    /// <summary>
    /// A copy of the value as a record reads it back, also one that is written differently, or the value itself when it
    /// needs none or has none: it cannot change, or cannot be read back.
    /// </summary>
    internal static object CopyOf(object value)
    {
        if (CannotChange(value.GetType()))
            return value;

        try
        {
            return JsonColdStoreEntityRecordStore.ReadBack(value)!;
        }
        catch (Exception)
        {
            // cannot be read back: the instance is the snapshot, as without a comparer
            return value;
        }
    }

    // A member that reading does not set may give another text each time it is asked, such as the time of day: then
    // every save would see a change and write the record again. What a record is read back from is compared.
    private static void LeaveOutComputed(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || JsonColdStoreMembers.IsFrameworkType(info.Type))
            return;

        var known = InfoOptions.GetTypeInfo(info.Type);
        var computed = known.Properties
            .Where(property => property.Set is null
                && property.AssociatedParameter is null
                && !property.IsExtensionData
                && (property.ObjectCreationHandling ?? known.PreferredPropertyObjectCreationHandling)
                    != JsonObjectCreationHandling.Populate)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        for (var index = info.Properties.Count - 1; index >= 0; index--)
        {
            if (computed.Contains(info.Properties[index].Name))
                info.Properties.RemoveAt(index);
        }
    }

    /// <summary>Whether two values are stored the same, computed members aside.</summary>
    internal static bool Same(object? left, object? right) =>
        ReferenceEquals(left, right) || (left is not null && right is not null && SameText(left, right));

    private static bool SameText(object left, object right)
    {
        try
        {
            return left.GetType() == right.GetType()
                && string.Equals(
                    JsonSerializer.Serialize(left, left.GetType(), CompareOptions),
                    JsonSerializer.Serialize(right, right.GetType(), CompareOptions),
                    StringComparison.Ordinal);
        }
        catch (Exception)
        {
            // cannot be written: counted as changed, so the save runs and reports it
            return false;
        }
    }
}

// A plain class as the value of a property: equal to its snapshot when both are stored the same.
internal sealed class JsonColdStorePlainComparer<T>() : ValueComparer<T>(
    (left, right) => JsonColdStorePlainTypes.Same(left, right),
    value => typeof(T).GetHashCode(),
    value => value == null ? value! : (T)JsonColdStorePlainTypes.CopyOf(value)),
    IJsonColdStoreChangeComparer
    where T : class
{
}
