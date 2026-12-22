using System.Reflection;
using System.Text.Json.Serialization.Metadata;

namespace JSONColdStore.Infrastructure;

// Reading a class or struct of the app's own sets every member that was written: also one whose setter is private,
// protected or internal, and a get-only auto-property, through its backing field. A member that a constructor
// parameter fills stays with the constructor, which the serializer sees to. A property with neither a setter nor a
// backing field is computed: its value in a record is not read. What is written does not change.
internal static class JsonColdStoreMembers
{
    private const BindingFlags Declared =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    internal static IJsonTypeInfoResolver Resolver { get; } = new DefaultJsonTypeInfoResolver { Modifiers = { AddSetters } };

    private static void AddSetters(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || IsFrameworkType(info.Type))
            return;

        foreach (var property in info.Properties)
        {
            if (property.Get is null || property.Set is not null || property.IsExtensionData
                || property.AttributeProvider is not PropertyInfo member || !CanBeMade(property.PropertyType))
            {
                continue;
            }

            // Asked where it is declared: through a derived class, a private accessor of a base class is not seen.
            var declaring = member.DeclaringType!;
            if (declaring.GetField($"<{member.Name}>k__BackingField", Declared) is { } field)
                property.Set = field.SetValue;
            else if (declaring.GetProperty(member.Name, Declared, null, member.PropertyType, Type.EmptyTypes, null)?.SetMethod is { } setter)
                property.Set = (target, value) => setter.Invoke(target, [value]);
        }
    }

    internal static bool IsFrameworkType(Type type) =>
        type.Namespace is { } space
        && (space == "System" || space.StartsWith("System.", StringComparison.Ordinal)
            || space.StartsWith("Microsoft.", StringComparison.Ordinal));

    // object, an interface and an abstract class can't be made from a record, unless it is a collection the serializer
    // knows. Such a member is left as it was: reading it would fail the whole record.
    private static bool CanBeMade(Type type) =>
        type != typeof(object)
        && (!(type.IsInterface || type.IsAbstract)
            || JsonColdStoreCollections.FindElementType(type, static _ => true) is not null);
}
