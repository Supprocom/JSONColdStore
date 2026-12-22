using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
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
    /// A copy of the value as a record reads it back, or the value itself when it needs none or has none: it cannot
    /// change, or what is read back is not written the same.
    /// </summary>
    internal static object CopyOf(object value)
    {
        if (CannotChange(value.GetType()))
            return value;

        try
        {
            var copy = JsonColdStoreEntityRecordStore.ReadBack(value)!;
            return SameText(value, copy) ? copy : value;
        }
        catch (Exception)
        {
            // cannot be read back: the instance is the snapshot, as without a comparer
            return value;
        }
    }

    /// <summary>Whether two values are stored the same.</summary>
    internal static bool Same(object? left, object? right) =>
        ReferenceEquals(left, right) || (left is not null && right is not null && SameText(left, right));

    private static bool SameText(object left, object right)
    {
        try
        {
            return left.GetType() == right.GetType()
                && string.Equals(
                    JsonColdStoreEntityRecordStore.ToJson(left),
                    JsonColdStoreEntityRecordStore.ToJson(right),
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
