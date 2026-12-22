using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

// EF Core answers null for `x.Part.Code` when the owned object `Part` is missing, where compiled C# throws.
// A member of an owned reference navigation is read as null (a lifted value for a value type) when the
// object is missing, so that a comparison with it is false, as in EF Core.
internal sealed class JsonColdStoreOwnedNullPropagation : ExpressionVisitor
{
    private readonly HashSet<(Type Owner, string Name)> _ownedReferences;

    private JsonColdStoreOwnedNullPropagation(HashSet<(Type Owner, string Name)> ownedReferences) =>
        _ownedReferences = ownedReferences;

    internal static Expression Rewrite(Expression body, IModel model)
    {
        var references = new HashSet<(Type, string)>();
        foreach (var entityType in model.GetEntityTypes())
        {
            foreach (var navigation in entityType.GetNavigations())
            {
                if (!navigation.IsCollection && !navigation.IsOnDependent && navigation.ForeignKey.IsOwnership)
                    references.Add((entityType.ClrType, navigation.Name));
            }
        }

        return references.Count == 0 ? body : new JsonColdStoreOwnedNullPropagation(references).Visit(body);
    }

    private bool IsOwnedReference(Expression? expression) =>
        expression is MemberExpression { Expression: { } owner } member
        && _ownedReferences.Contains((owner.Type, member.Member.Name));

    private static Type Lift(Type type) =>
        type.IsValueType && Nullable.GetUnderlyingType(type) is null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private static Expression Guard(Expression owner, Func<Expression, Expression> access)
    {
        var variable = Expression.Variable(owner.Type);
        var value = access(variable);
        var lifted = Lift(value.Type);
        if (value.Type != lifted)
            value = Expression.Convert(value, lifted);

        return Expression.Block(
            lifted,
            [variable],
            Expression.Assign(variable, owner),
            Expression.Condition(
                Expression.Equal(variable, Expression.Constant(null, owner.Type)),
                Expression.Default(lifted),
                value));
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (IsOwnedReference(node.Expression))
        {
            var owner = Visit(node.Expression)!;
            return Guard(owner, variable => Expression.MakeMemberAccess(variable, node.Member));
        }

        return base.VisitMember(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Object is MemberExpression { Expression: { } inner } && IsOwnedReference(inner) && !node.Object.Type.IsValueType)
        {
            var target = Visit(node.Object)!;
            var arguments = node.Arguments.Select(Visit).ToArray();
            return Guard(target, variable => Expression.Call(variable, node.Method, arguments!));
        }

        return base.VisitMethodCall(node);
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType == ExpressionType.Coalesce || node.NodeType == ExpressionType.Assign)
            return base.VisitBinary(node);

        var left = Visit(node.Left)!;
        var right = Visit(node.Right)!;
        if (left.Type != right.Type)
        {
            if (Nullable.GetUnderlyingType(left.Type) == right.Type)
                right = Expression.Convert(right, left.Type);
            else if (Nullable.GetUnderlyingType(right.Type) == left.Type)
                left = Expression.Convert(left, right.Type);
            else
                return node.Update(left, node.Conversion, right);

            return Expression.MakeBinary(node.NodeType, left, right, false, null);
        }

        return node.Update(left, node.Conversion, right);
    }
}
