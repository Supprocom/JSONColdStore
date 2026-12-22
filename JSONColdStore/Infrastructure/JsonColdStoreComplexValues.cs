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
    // Every shape EF accepts for a complex property is stored, except an entity whose constructor takes
    // anything but mapped properties (a service, the context): such an entity cannot be made from the record here.
    internal static void ThrowIfUnsupported(IEntityType entityType)
    {
        var first = entityType.GetComplexProperties().FirstOrDefault();
        if (first is null || entityType.ConstructorBinding is not { ParameterBindings.Count: > 0 } binding)
            return;

        foreach (var parameter in binding.ParameterBindings)
        {
            if (parameter.ConsumedProperties.Count != 1 || parameter.ConsumedProperties[0] is not IProperty)
            {
                throw Refuse(
                    entityType.DisplayName(),
                    first.Name,
                    "the entity is made through a constructor that takes more than mapped properties, and its complex properties are not stored for such entities");
            }
        }
    }

    internal static object ConstructEntity(IEntityType entityType, IProperty[] properties, object?[] values, bool[] consumed)
    {
        var binding = (ConstructorBinding)entityType.ConstructorBinding!;
        var arguments = new object?[binding.ParameterBindings.Count];
        for (var index = 0; index < arguments.Length; index++)
        {
            var property = (IProperty)binding.ParameterBindings[index].ConsumedProperties[0];
            var position = Array.IndexOf(properties, property);
            arguments[index] = values[position];
            consumed[position] = true;
        }

        return binding.Constructor.Invoke(arguments);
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

        if (complexProperty.IsCollection)
        {
            var items = new List<object?>();
            foreach (var item in (System.Collections.IEnumerable)value)
                items.Add(item is null ? null : ToPayloadItem(complexProperty, item));

            return items;
        }

        return ToPayloadItem(complexProperty, value);
    }

    private static object ToPayloadItem(IComplexProperty complexProperty, object value)
    {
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
            if (value is null && !HoldsNull(complexProperty.ClrType))
                continue;

            SetMember(complexProperty, entity, value);
        }
    }

    private static object? FromJson(IComplexProperty complexProperty, JsonElement json, string entityName, string path)
    {
        if (json.ValueKind == JsonValueKind.Null)
            return null;

        if (complexProperty.IsCollection)
        {
            if (json.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(
                    $"The JSONColdStore record for '{entityName}' holds {json.ValueKind} for the complex collection '{path}', not an array.");
            }

            var items = new List<object?>();
            var index = 0;
            foreach (var element in json.EnumerateArray())
                items.Add(FromJsonItem(complexProperty, element, entityName, path + "[" + index++ + "]"));

            return BuildCollection(complexProperty.ClrType, complexProperty.ComplexType.ClrType, items, entityName, path);
        }

        return FromJsonItem(complexProperty, json, entityName, path);
    }

    private static object? BuildCollection(Type collectionType, Type elementType, List<object?> items, string entityName, string path)
    {
        if (collectionType.IsArray)
        {
            var array = Array.CreateInstance(elementType, items.Count);
            for (var index = 0; index < items.Count; index++)
                array.SetValue(items[index], index);

            return array;
        }

        var listType = typeof(List<>).MakeGenericType(elementType);
        if (collectionType.IsAssignableFrom(listType))
        {
            var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
            foreach (var item in items)
                list.Add(item);

            return list;
        }

        if (!collectionType.IsInterface && !collectionType.IsAbstract
            && Activator.CreateInstance(collectionType, nonPublic: true) is System.Collections.IList custom)
        {
            foreach (var item in items)
                custom.Add(item);

            return custom;
        }

        throw new InvalidDataException(
            $"The JSONColdStore complex collection '{path}' of '{entityName}' has the type '{collectionType}', which cannot be filled.");
    }

    private static object? FromJsonItem(IComplexProperty complexProperty, JsonElement json, string entityName, string path)
    {
        if (json.ValueKind == JsonValueKind.Null)
            return null;

        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The JSONColdStore record for '{entityName}' holds {json.ValueKind} for the complex property '{path}', not an object.");
        }

        var complexType = complexProperty.ComplexType;
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        object instance;
        if (complexType.ConstructorBinding is ConstructorBinding binding && binding.ParameterBindings.Count > 0)
        {
            var arguments = new object?[binding.ParameterBindings.Count];
            for (var index = 0; index < arguments.Length; index++)
            {
                var property = (IProperty)binding.ParameterBindings[index].ConsumedProperties[0];
                consumed.Add(property.Name);
                arguments[index] = JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, property.Name, out var inner)
                    ? JsonColdStoreEntityRecordStore.ConvertJsonValue(inner, property.ClrType, entityName, path + "." + property.Name)
                    : property.ClrType.IsValueType ? Activator.CreateInstance(property.ClrType) : null;
            }

            instance = binding.Constructor.Invoke(arguments);
        }
        else
        {
            instance = complexType.ClrType.IsValueType
                ? Activator.CreateInstance(complexType.ClrType)!
                : Activator.CreateInstance(complexType.ClrType, nonPublic: true)!;
        }

        foreach (var property in complexType.GetProperties())
        {
            if (consumed.Contains(property.Name)
                || !JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, property.Name, out var inner))
            {
                continue;
            }

            SetMember(property, instance, JsonColdStoreEntityRecordStore.ConvertJsonValue(inner, property.ClrType, entityName, path + "." + property.Name));
        }

        foreach (var nested in complexType.GetComplexProperties())
        {
            if (!JsonColdStoreEntityRecordStore.TryGetJsonProperty(json, nested.Name, out var inner))
                continue;

            var nestedValue = FromJson(nested, inner, entityName, path + "." + nested.Name);
            if (nestedValue is null && !HoldsNull(nested.ClrType))
                continue;

            SetMember(nested, instance, nestedValue);
        }

        return instance;
    }

    private static bool HoldsNull(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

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
