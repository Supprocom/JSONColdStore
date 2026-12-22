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
                        && parameters[index].DefaultValue is not DBNull)
                    {
                        defaults[bound.GetIndex()] = parameters[index].DefaultValue;
                    }
                }
            }
        }

        ConstructorDefaults = defaults;
        ConstructorKeys = keys;
        UsesConstructor = entityType.ConstructorBinding?.ParameterBindings.Count > 0;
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
