using System.Linq.Expressions;
using System.Reflection;

namespace JSONColdStore.Infrastructure;

// C# compares two byte[] by reference, and List<byte[]>.Contains does too. EF Core compares them by
// content, as does the InMemory provider, so a compiled filter, ordering or projection uses these.
internal static class JsonColdStoreByteArrayComparison
{
    private static readonly MethodInfo EqualsMethod =
        typeof(JsonColdStoreByteArrayComparison).GetMethod(nameof(ContentEquals), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo ContainsMethod =
        typeof(JsonColdStoreByteArrayComparison).GetMethod(nameof(ContainsContent), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ObjectEqualsMethod =
        typeof(object).GetMethod(nameof(object.Equals), BindingFlags.Public | BindingFlags.Static)!;

    private static readonly MethodInfo SequenceMethod =
        typeof(JsonColdStoreByteArrayComparison).GetMethod(nameof(SequenceEquals), BindingFlags.NonPublic | BindingFlags.Static)!;

    internal static bool SequenceEquals(byte[]? left, byte[]? right) =>
        left is not null && right is not null && left.AsSpan().SequenceEqual(right);

    internal static bool ContentEquals(byte[]? left, byte[]? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null && left.AsSpan().SequenceEqual(right));

    internal static bool ContainsContent(IEnumerable<byte[]?> values, byte[]? value)
    {
        foreach (var candidate in values)
        {
            if (ContentEquals(candidate, value))
                return true;
        }

        return false;
    }

    internal static Expression Rewrite(Expression expression) =>
        new Visitor().Visit(expression);

    private sealed class Visitor : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && node.Method is null
                && (node.Left.Type == typeof(byte[]) || node.Right.Type == typeof(byte[])))
            {
                Expression equal = Expression.Call(
                    EqualsMethod,
                    AsBytes(Visit(node.Left)),
                    AsBytes(Visit(node.Right)));
                return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
            }

            // A class with Equals of its own and no == (IPAddress, PhysicalAddress) would be compared by reference,
            // which no record read from the store ever matches. EF Core compares such values with Equals.
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && node.Method is null
                && node.Left.Type == node.Right.Type
                && !node.Left.Type.IsValueType
                && node.Left.Type.GetMethod(nameof(object.Equals), [typeof(object)]) is { } own
                && own.DeclaringType != typeof(object))
            {
                Expression equal = Expression.Call(ObjectEqualsMethod, Visit(node.Left), Visit(node.Right));
                return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(object.Equals) && node.Method.DeclaringType == typeof(object))
            {
                var left = UnwrapBytes(node.Object ?? node.Arguments[0]);
                var right = UnwrapBytes(node.Arguments[^1]);
                if (left is not null && right is not null)
                    return Expression.Call(EqualsMethod, Visit(left), Visit(right));
            }

            // SequenceEqual, also in the span form that C# 14 binds to: a missing value equals nothing.
            if (node.Method.Name == nameof(Enumerable.SequenceEqual)
                && (node.Method.DeclaringType == typeof(Enumerable) || node.Method.DeclaringType == typeof(MemoryExtensions))
                && (node.Arguments.Count == 2
                    || (node.Arguments.Count == 3 && node.Arguments[2] is ConstantExpression { Value: null }))
                && UnwrapBytes(node.Arguments[0]) is { } first
                && UnwrapBytes(node.Arguments[1]) is { } second)
            {
                return Expression.Call(SequenceMethod, Visit(first), Visit(second));
            }

            if (node.Method.Name == nameof(Enumerable.Contains))
            {
                Expression? source = null;
                Expression? item = null;
                if (node.Object is null && node.Arguments.Count == 2)
                {
                    source = node.Arguments[0];
                    item = node.Arguments[1];
                }
                else if (node.Object is not null && node.Arguments.Count == 1)
                {
                    source = node.Object;
                    item = node.Arguments[0];
                }
                else if (node.Object is null
                    && node.Arguments.Count == 3
                    && node.Method.DeclaringType == typeof(MemoryExtensions)
                    && node.Arguments[2] is ConstantExpression { Value: null })
                {
                    // C# 14 binds array.Contains(x) to the span overload with no comparer when nothing normalized it.
                    source = node.Arguments[0];
                    item = node.Arguments[1];
                    while (source is UnaryExpression { NodeType: ExpressionType.Convert } wrapped
                        && typeof(IEnumerable<byte[]>).IsAssignableFrom(wrapped.Operand.Type))
                    {
                        source = wrapped.Operand;
                    }
                }

                if (source is not null
                    && item is not null
                    && item.Type == typeof(byte[])
                    && typeof(IEnumerable<byte[]>).IsAssignableFrom(source.Type))
                {
                    return Expression.Call(
                        ContainsMethod,
                        Expression.Convert(Visit(source), typeof(IEnumerable<byte[]?>)),
                        AsBytes(Visit(item)));
                }
            }

            return base.VisitMethodCall(node);
        }

        // The array behind a conversion to object or to a span, or null when it isn't a byte[].
        private static Expression? UnwrapBytes(Expression expression)
        {
            while (expression.Type != typeof(byte[]))
            {
                var inner = expression switch
                {
                    UnaryExpression { NodeType: ExpressionType.Convert } converted => converted.Operand,
                    MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } converted => converted.Arguments[0],
                    _ => null,
                };
                if (inner is null)
                    return null;

                expression = inner;
            }

            return expression;
        }

        private static Expression AsBytes(Expression expression) =>
            expression.Type == typeof(byte[]) ? expression : Expression.Convert(expression, typeof(byte[]));
    }
}
