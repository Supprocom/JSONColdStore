using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Complex properties are written as a nested JSON object under the complex property's name, with the complex
/// type's own properties written like ordinary ones, and are read back through EF's metadata. A record that
/// has no such object (written before the complex property existed) leaves the value as the class gives it.
/// A shape this provider does not store yet is refused with a message that names the entity and the property.
/// </summary>
internal static class JsonColdStoreComplexValues
{
    internal static void ThrowIfUnsupported(IEntityType entityType)
    {
        var complexProperties = entityType.GetComplexProperties().ToArray();
        if (complexProperties.Length == 0)
            return;

        if (entityType.ConstructorBinding?.ParameterBindings.Count > 0)
        {
            throw Refuse(
                entityType.DisplayName(),
                complexProperties[0].Name,
                "the entity is created through a constructor with parameters, and complex properties are not stored for such entities yet");
        }

        foreach (var complexProperty in complexProperties)
            ThrowIfUnsupported(entityType.DisplayName(), complexProperty.Name, complexProperty);
    }

    private static void ThrowIfUnsupported(string entityName, string path, IComplexProperty complexProperty)
    {
        if (complexProperty.IsCollection)
            throw Refuse(entityName, path, "complex collections are not stored yet");

        if (complexProperty.IsShadowProperty() || complexProperty.IsIndexerProperty())
            throw Refuse(entityName, path, "a complex property needs a CLR property or field");

        var complexType = complexProperty.ComplexType;
        if (complexType.ConstructorBinding?.ParameterBindings.Count > 0)
            throw Refuse(entityName, path, "the complex type is created through a constructor with parameters, which is not stored yet");

        if (!complexType.ClrType.IsValueType
            && complexType.ClrType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                Type.EmptyTypes,
                modifiers: null) is null)
        {
            throw Refuse(entityName, path, "the complex type has no parameterless constructor");
        }

        foreach (var property in complexType.GetProperties())
        {
            if (property.IsShadowProperty() || property.IsIndexerProperty())
                throw Refuse(entityName, path + "." + property.Name, "a property of a complex type needs a CLR property or field");
        }

        foreach (var nested in complexType.GetComplexProperties())
            ThrowIfUnsupported(entityName, path + "." + nested.Name, nested);
    }

    private static NotSupportedException Refuse(string entityName, string path, string reason) =>
        new($"JSONColdStore does not store the complex property '{path}' of entity '{entityName}': {reason}.");

    internal static void AddTo(IEntityType entityType, object entity, Dictionary<string, object?> payload)
    {
        foreach (var complexProperty in entityType.GetComplexProperties())
            payload[complexProperty.Name] = ToPayload(complexProperty, GetMember(complexProperty).GetValue(entity));
    }

    private static object? ToPayload(IComplexProperty complexProperty, object? value)
    {
        if (value is null)
            return null;

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in complexProperty.ComplexType.GetProperties())
            result[property.Name] = GetMember(property).GetValue(value);

        foreach (var nested in complexProperty.ComplexType.GetComplexProperties())
            result[nested.Name] = ToPayload(nested, GetMember(nested).GetValue(value));

        return result;
    }

    internal static void ReadInto(IEntityType entityType, JsonElement root, object entity, string entityName)
    {
        foreach (var complexProperty in entityType.GetComplexProperties())
        {
            if (!JsonColdStoreEntityRecordStore.TryGetJsonProperty(root, complexProperty.Name, out var json))
                continue;

            var value = FromJson(complexProperty, json, entityName, complexProperty.Name);
            if (value is null && complexProperty.ClrType.IsValueType)
                continue;

            SetMember(complexProperty, entity, value);
        }
    }

    private static object? FromJson(IComplexProperty complexProperty, JsonElement json, string entityName, string path)
    {
        if (json.ValueKind == JsonValueKind.Null)
            return null;

        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The JSONColdStore record for '{entityName}' holds {json.ValueKind} for the complex property '{path}', not an object.");
        }

        var complexType = complexProperty.ComplexType;
        var instance = complexType.ClrType.IsValueType
            ? Activator.CreateInstance(complexType.ClrType)!
            : Activator.CreateInstance(complexType.ClrType, nonPublic: true)!;
        foreach (var property in complexType.GetProperties())
        {
            if (!JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, property.Name, out var inner))
                continue;

            SetMember(property, instance, JsonColdStoreEntityRecordStore.ConvertJsonValue(inner, property.ClrType, entityName, path + "." + property.Name));
        }

        foreach (var nested in complexType.GetComplexProperties())
        {
            if (!JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, nested.Name, out var inner))
                continue;

            var nestedValue = FromJson(nested, inner, entityName, path + "." + nested.Name);
            if (nestedValue is null && nested.ClrType.IsValueType)
                continue;

            SetMember(nested, instance, nestedValue);
        }

        return instance;
    }

    private static MemberInfo GetMember(IPropertyBase property) =>
        property.GetMemberInfo(forMaterialization: false, forSet: false);

    private static void SetMember(IPropertyBase property, object target, object? value)
    {
        switch (property.GetMemberInfo(forMaterialization: true, forSet: true))
        {
            case FieldInfo field:
                field.SetValue(target, value);
                break;
            case PropertyInfo clrProperty:
                clrProperty.SetValue(target, value);
                break;
        }
    }

    private static object? GetValue(this MemberInfo member, object target) => member switch
    {
        FieldInfo field => field.GetValue(target),
        PropertyInfo property => property.GetValue(target),
        _ => throw new InvalidOperationException($"The member '{member.Name}' cannot be read."),
    };
}
