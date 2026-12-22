using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

// C# compares two objects of a class without its own == by reference, and a value read from a file is never the
// same object. EF Core compares them with the property's value comparer, so a compiled filter does too.
internal static class JsonColdStoreOwnTypeComparison
{
    private static readonly MethodInfo EqualsMethod =
        typeof(JsonColdStoreOwnTypeComparison).GetMethod(nameof(AreEqual), BindingFlags.NonPublic | BindingFlags.Static)!;

    internal static Expression Rewrite(Expression expression, IModel model) =>
        new Visitor(model).Visit(expression);

    private static bool AreEqual(object? left, object? right, ValueComparer comparer)
    {
        var type = Nullable.GetUnderlyingType(comparer.Type) ?? comparer.Type;
        return (left is null || type.IsInstanceOfType(left)) && (right is null || type.IsInstanceOfType(right))
            ? comparer.Equals(left, right)
            : Equals(left, right);
    }

    private sealed class Visitor(IModel model) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && node.Method is null
                && !node.Left.Type.IsValueType
                && !node.Right.Type.IsValueType
                && (FindComparer(node.Left) ?? FindComparer(node.Right)) is { } comparer)
            {
                Expression equal = Expression.Call(
                    EqualsMethod,
                    Expression.Convert(Visit(node.Left), typeof(object)),
                    Expression.Convert(Visit(node.Right), typeof(object)),
                    Expression.Constant(comparer, typeof(ValueComparer)));
                return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
            }

            return base.VisitBinary(node);
        }

        private ValueComparer? FindComparer(Expression expression)
        {
            expression = Unwrap(expression);
            return expression is MemberExpression { Member: PropertyInfo property, Expression: { } owner }
                && model.FindEntityType(Unwrap(owner).Type) is { } entityType
                    ? JsonColdStoreQueryNormalizer.FindMappedProperty(entityType, property.Name)?.GetValueComparer()
                    : null;
        }

        private static Expression Unwrap(Expression expression)
        {
            while (expression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
                expression = ((UnaryExpression)expression).Operand;

            return expression;
        }
    }
}
