using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// What reading a record needs from the model, worked out once per entity type: the properties in the order of EF's
/// value buffer, the member EF writes each one through (as a delegate), and the values a constructor needs.
/// </summary>
internal sealed class JsonColdStoreReadPlan
{
    private static readonly ConditionalWeakTable<IEntityType, JsonColdStoreReadPlan> Plans = new();

    private JsonColdStoreReadPlan(IEntityType entityType)
    {
        Properties = entityType.GetProperties().OrderBy(property => property.GetIndex()).ToArray();
        Setters = Properties
            .Select(property => property.IsShadowProperty() ? null : CreateSetter(property))
            .ToArray();
        var defaults = new Dictionary<int, object?>();
        var keys = new HashSet<int>();
        if (entityType.ConstructorBinding is { } binding)
        {
            var parameters = (binding as ConstructorBinding)?.Constructor.GetParameters();
            for (var index = 0; index < binding.ParameterBindings.Count; index++)
            {
                foreach (var consumed in binding.ParameterBindings[index].ConsumedProperties)
                {
                    if (consumed is not IProperty bound || bound.IsShadowProperty())
                        continue;

                    if (bound.IsPrimaryKey())
                        keys.Add(bound.GetIndex());
                    if (parameters is not null
                        && index < parameters.Length
                        && parameters[index].HasDefaultValue
                        && ParameterDefault(parameters[index].DefaultValue, bound.ClrType) is { } parameterDefault)
                    {
                        defaults[bound.GetIndex()] = parameterDefault.Value;
                    }
                }
            }
        }

        ConstructorDefaults = defaults;
        ConstructorKeys = keys;
        UsesConstructor = entityType.ConstructorBinding?.ParameterBindings.Count > 0;
    }

    // The default of a constructor parameter as a value of the property's type; null when there is none to take
    // (a "default" struct or Guid has no DefaultValue, and then the type's default is what the buffer gets).
    private static (object? Value, bool Taken)? ParameterDefault(object? raw, Type propertyType)
    {
        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (raw is null)
            return type.IsValueType && Nullable.GetUnderlyingType(propertyType) is null ? null : (null, true);

        if (raw is DBNull or Type)
            return null;

        if (type.IsInstanceOfType(raw))
            return (raw, true);

        try
        {
            return type.IsEnum
                ? (Enum.ToObject(type, raw), true)
                : (Convert.ChangeType(raw, type, System.Globalization.CultureInfo.InvariantCulture), true);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    internal IProperty[] Properties { get; }

    internal Action<object, object?>?[] Setters { get; }

    // The default value of a constructor parameter, by the index of the property it takes, and the key properties the constructor takes.
    internal IReadOnlyDictionary<int, object?> ConstructorDefaults { get; }

    internal IReadOnlySet<int> ConstructorKeys { get; }

    internal bool UsesConstructor { get; }

    internal static JsonColdStoreReadPlan For(IEntityType entityType) =>
        Plans.GetValue(entityType, type => new JsonColdStoreReadPlan(type));

    private static Action<object, object?>? CreateSetter(IProperty property)
    {
        var member = property.GetMemberInfo(forMaterialization: true, forSet: true);
        if (member is FieldInfo { IsInitOnly: true } initOnly)
            return (entity, value) => initOnly.SetValue(entity, value);
        if (member is PropertyInfo { SetMethod: null } or FieldInfo { IsLiteral: true })
            return null;

        var entityParameter = Expression.Parameter(typeof(object), "entity");
        var valueParameter = Expression.Parameter(typeof(object), "value");
        var target = Expression.Convert(entityParameter, member.DeclaringType!);
        var memberType = member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;
        var converted = Expression.Convert(valueParameter, memberType);
        try
        {
            var assign = Expression.Assign(Expression.MakeMemberAccess(target, member), converted);
            return Expression.Lambda<Action<object, object?>>(assign, entityParameter, valueParameter).Compile();
        }
        catch (ArgumentException)
        {
            return member switch
            {
                FieldInfo f => (entity, value) => f.SetValue(entity, value),
                PropertyInfo p => (entity, value) => p.SetValue(entity, value),
                _ => null,
            };
        }
    }
}
