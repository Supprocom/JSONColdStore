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
        var needed = new HashSet<int>();
        if (entityType.ConstructorBinding is { } binding)
        {
            foreach (var parameter in binding.ParameterBindings)
            {
                foreach (var consumed in parameter.ConsumedProperties)
                {
                    if (consumed is IProperty bound
                        && !bound.IsShadowProperty()
                        && bound.ClrType.IsValueType
                        && Nullable.GetUnderlyingType(bound.ClrType) is null)
                    {
                        needed.Add(bound.GetIndex());
                    }
                }
            }
        }

        ConstructorNeedsValueFor = needed;
        UsesConstructor = entityType.ConstructorBinding?.ParameterBindings.Count > 0;
    }

    internal IProperty[] Properties { get; }

    internal Action<object, object?>?[] Setters { get; }

    internal IReadOnlySet<int> ConstructorNeedsValueFor { get; }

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
