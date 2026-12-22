using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

// Brings the forms EF Core and the compiler give a filter back to plain ones that can be compiled and looked up:
// EF.Property over a mapped property, and Contains bound to the span overload.
internal sealed class JsonColdStoreQueryNormalizer(IModel model) : ExpressionVisitor
{
    private static readonly MethodInfo EfPropertyMethod =
        typeof(EF).GetMethod(nameof(EF.Property))
        ?? throw new InvalidOperationException("The JSONColdStore query planner is misconfigured.");
    private static readonly MethodInfo ReadShadowMethod =
        typeof(JsonColdStoreQueryNormalizer)
            .GetMethod(nameof(ReadShadow), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The JSONColdStore query planner is misconfigured.");
    private static readonly MethodInfo EnumerableContainsMethod =
        typeof(Enumerable).GetMethods()
            .Single(method => method.Name == nameof(Enumerable.Contains) && method.GetParameters().Length == 2);

    internal static Expression Normalize(Expression expression, IModel model) =>
        new JsonColdStoreQueryNormalizer(model).Visit(expression);

    internal static bool IsEfProperty(MethodCallExpression node) =>
        node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == EfPropertyMethod;

    // The name of the shadow property that a normalized expression reads from the given entity.
    internal static string? TryGetShadowPropertyName(Expression expression, ParameterExpression entity) =>
        expression is MethodCallExpression { Method.IsGenericMethod: true } call
        && call.Method.GetGenericMethodDefinition() == ReadShadowMethod
        && call.Arguments[0] == entity
        && call.Arguments[1] is ConstantExpression { Value: string name }
            ? name
            : null;

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (IsEfProperty(node) && node.Arguments[1] is ConstantExpression { Value: string name })
            return RewriteEfProperty(node, name);

        if (node.Method.DeclaringType == typeof(MemoryExtensions)
            && node.Method.Name == nameof(MemoryExtensions.Contains)
            && (node.Arguments.Count == 2
                || (node.Arguments.Count == 3 && node.Arguments[2] is ConstantExpression { Value: null })))
        {
            var source = UnwrapSpan(node.Arguments[0]);
            var item = node.Arguments[1];
            if (typeof(IEnumerable<>).MakeGenericType(item.Type).IsAssignableFrom(source.Type))
            {
                return Expression.Call(
                    EnumerableContainsMethod.MakeGenericMethod(item.Type),
                    Visit(source),
                    Visit(item));
            }
        }

        return base.VisitMethodCall(node);
    }

    // DbSet.Find builds its key predicate with EF.Property<T>(entity, "Key"). A mapped CLR property
    // is read directly so the access-path chooser sees a plain member comparison.
    private Expression RewriteEfProperty(MethodCallExpression node, string name)
    {
        var instance = Visit(node.Arguments[0]);
        var entityType = model.FindEntityType(instance.Type);
        var mapped = entityType is null ? null : FindMappedProperty(entityType, name);

        // A name of the entity that isn't a stored property, such as a navigation, would be read as empty.
        if (entityType is not null && mapped is null)
            throw NotReadable(entityType, name);

        var property = instance.Type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (property is not null)
        {
            Expression member = Expression.Property(instance, property);
            return member.Type == node.Type ? member : Expression.Convert(member, node.Type);
        }

        if (entityType is null)
            return node.Update(node.Object, [instance, node.Arguments[1]]);
        if (!mapped!.IsShadowProperty())
            throw NotReadable(entityType, name);

        return Expression.Call(ReadShadowMethod.MakeGenericMethod(node.Type), instance, Expression.Constant(name));
    }

    private static NotSupportedException NotReadable(IEntityType entityType, string name) =>
        new("JSONColdStore EF provider support is incomplete: "
            + $"EF.Property can't read '{name}' of '{entityType.DisplayName()}', because it is not a stored property.");

    internal static IProperty? FindMappedProperty(IEntityType entityType, string name) =>
        entityType.GetDerivedTypesInclusive()
            .Select(type => type.FindProperty(name))
            .FirstOrDefault(property => property is not null);

    // The array or list that the compiler converted to a span, or the expression itself.
    internal static Expression UnwrapSpan(Expression expression)
    {
        while (expression.Type.IsByRefLike)
        {
            var inner = expression switch
            {
                UnaryExpression { NodeType: ExpressionType.Convert } converted => converted.Operand,
                MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } converted => converted.Arguments[0],
                _ => null,
            };
            if (inner is null)
                break;

            expression = inner;
        }

        return expression;
    }

    private static T? ReadShadow<T>(object entity, string name) =>
        // A stored value of another type than the one asked for is an error, never the default.
        JsonColdStoreShadowPropertyStore.TryGet(entity, name, out var value) && value is not null
            ? (T)value
            : default;
}
