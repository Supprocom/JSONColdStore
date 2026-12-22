using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

// EF Core answers null for `x.Part.Code` when the owned object `Part` is missing, where compiled C# throws.
// A member of an owned reference navigation is read as null (a lifted value for a value type) when the
// object is missing, so that a comparison with it is false, as in EF Core. The same holds for a member of a
// derived type read through a cast of a record that is not of that type.
internal sealed class JsonColdStoreOwnedNullPropagation : ExpressionVisitor
{
    private readonly HashSet<(Type Owner, string Name)> _ownedReferences;
    private readonly HashSet<Expression> _guarded = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<Type> _derivedTypes;

    private JsonColdStoreOwnedNullPropagation(
        HashSet<(Type Owner, string Name)> ownedReferences,
        HashSet<Type> derivedTypes)
    {
        _ownedReferences = ownedReferences;
        _derivedTypes = derivedTypes;
    }

    internal static Expression Rewrite(Expression body, IModel model)
    {
        var references = new HashSet<(Type, string)>();
        foreach (var entityType in model.GetEntityTypes())
        {
            foreach (var navigation in entityType.GetNavigations())
            {
                // An owned object, or a related record (loaded for the filter): either may be missing.
                if (!navigation.IsCollection && (!navigation.IsOnDependent || !navigation.ForeignKey.IsOwnership))
                    references.Add((entityType.ClrType, navigation.Name));
            }
        }

        var derived = model.GetEntityTypes()
            .Where(entityType => entityType.BaseType is not null && !entityType.IsOwned())
            .Select(entityType => entityType.ClrType)
            .ToHashSet();

        return references.Count == 0 && derived.Count == 0
            ? body
            : new JsonColdStoreOwnedNullPropagation(references, derived).Visit(body);
    }

    private bool IsDowncast(UnaryExpression cast) =>
        cast.NodeType is ExpressionType.Convert or ExpressionType.TypeAs
        && _derivedTypes.Contains(cast.Type)
        && cast.Type.IsSubclassOf(cast.Operand.Type);

    // A value that may be missing, handed to something that needs a value: as in EF Core, that stops the query.
    private static Expression Restore(Expression value, Type type) =>
        value.Type != type && Nullable.GetUnderlyingType(value.Type) == type ? Expression.Convert(value, type) : value;

    private bool IsOwnedReference(Expression? expression) =>
        expression is MemberExpression { Expression: { } owner } member
        && _ownedReferences.Contains((owner.Type, member.Member.Name));

    private static Type Lift(Type type) =>
        type.IsValueType && Nullable.GetUnderlyingType(type) is null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private Expression Guard(Expression owner, Func<Expression, Expression> access)
    {
        var variable = Expression.Variable(owner.Type);
        var value = access(variable);
        var lifted = Lift(value.Type);
        if (value.Type != lifted)
            value = Expression.Convert(value, lifted);

        var block = Expression.Block(
            lifted,
            [variable],
            Expression.Assign(variable, owner),
            Expression.Condition(
                Expression.Equal(variable, Expression.Constant(null, owner.Type)),
                Expression.Default(lifted),
                value));
        _guarded.Add(block);
        return block;
    }

    // A value that came out of a guarded member and may be missing: a reference, or a nullable value type.
    private bool MayBeMissing(Expression expression) =>
        _guarded.Contains(expression) && (!expression.Type.IsValueType || Nullable.GetUnderlyingType(expression.Type) is not null);

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Expression is UnaryExpression cast && IsDowncast(cast))
        {
            // A member the uncast type has too is the record's own value, whatever the record's type.
            if (node.Member.DeclaringType!.IsAssignableFrom(cast.Operand.Type))
                return Visit(Expression.MakeMemberAccess(cast.Operand, node.Member));

            var operand = Visit(cast.Operand)!;
            var typed = Expression.TypeAs(operand, cast.Type);
            _guarded.Add(typed);
            return Guard(typed, variable => Expression.MakeMemberAccess(variable, node.Member));
        }

        if (IsOwnedReference(node.Expression))
        {
            var owner = Visit(node.Expression)!;
            return Guard(owner, variable => Expression.MakeMemberAccess(variable, node.Member));
        }

        if (node.Expression is not null)
        {
            var visited = Visit(node.Expression)!;
            if (!ReferenceEquals(visited, node.Expression) && MayBeMissing(visited))
            {
                // A member of something that may be missing: a reference is read null-safe, and so is a
                // nullable value (except its own HasValue, Value and GetValueOrDefault, which are the answer).
                if (!visited.Type.IsValueType)
                    return Guard(visited, variable => Expression.MakeMemberAccess(variable, node.Member));

                if (node.Member.DeclaringType != visited.Type)
                {
                    return Guard(
                        visited,
                        variable => Expression.MakeMemberAccess(Expression.Property(variable, "Value"), node.Member));
                }
            }

            return ReferenceEquals(visited, node.Expression) ? node : node.Update(visited);
        }

        return base.VisitMember(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var target = node.Object is null ? null : Visit(node.Object);
        var parameters = node.Method.GetParameters();
        var arguments = node.Arguments.Select(Visit).ToArray();
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index]!.Type != parameters[index].ParameterType
                && Nullable.GetUnderlyingType(arguments[index]!.Type) == parameters[index].ParameterType)
            {
                // The value is missing: as in EF Core, that stops the query (a nullable value has no value).
                arguments[index] = Expression.Convert(arguments[index]!, parameters[index].ParameterType);
            }
        }

        if (target is not null)
            target = Restore(target, node.Object!.Type);

        // Any, Count, Sum, ... over the collection of a record that is missing.
        if (target is null
            && node.Method.DeclaringType == typeof(Enumerable)
            && arguments.Length > 0
            && !arguments[0]!.Type.IsValueType
            && MayBeMissing(arguments[0]!))
        {
            return Guard(
                arguments[0]!,
                variable => Expression.Call(node.Method, arguments.Skip(1).Select(a => a!).Prepend(variable).ToArray()));
        }

        if (target is not null && !target.Type.IsValueType && MayBeMissing(target))
            return Guard(target, variable => Expression.Call(variable, node.Method, arguments!));

        return target is null && arguments.SequenceEqual(node.Arguments)
            ? node
            : Expression.Call(target, node.Method, arguments!);
    }

    // A lambda inside the filter (Any, Sum, ...) keeps the type its method expects.
    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        var body = Visit(node.Body)!;
        if (ReferenceEquals(body, node.Body))
            return node;

        if (body.Type != node.ReturnType)
        {
            body = body.Type == typeof(bool?) && node.ReturnType == typeof(bool)
                ? Expression.Coalesce(body, Expression.Constant(false))
                : Expression.Convert(body, node.ReturnType);
        }

        return Expression.Lambda<T>(body, node.Parameters);
    }

    protected override Expression VisitNew(NewExpression node) =>
        node.Update(node.Arguments.Select(argument => Restore(Visit(argument)!, argument.Type)).ToArray());

    protected override MemberAssignment VisitMemberAssignment(MemberAssignment node) =>
        node.Update(Restore(Visit(node.Expression)!, node.Expression.Type));

    protected override Expression VisitUnary(UnaryExpression node)
    {
        var operand = Visit(node.Operand)!;
        if (node.NodeType == ExpressionType.TypeAs && IsDowncast(node))
        {
            var typed = Expression.TypeAs(operand, node.Type);
            _guarded.Add(typed);
            return typed;
        }

        if (operand.Type == node.Operand.Type)
            return node.Update(operand);

        return node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
            ? Expression.MakeUnary(node.NodeType, operand, node.Type, node.Method)
            : Expression.MakeUnary(node.NodeType, operand, null!);
    }

    protected override Expression VisitConditional(ConditionalExpression node)
    {
        var test = Visit(node.Test)!;
        var ifTrue = Visit(node.IfTrue)!;
        var ifFalse = Visit(node.IfFalse)!;
        if (test.Type == typeof(bool?))
            test = Expression.Coalesce(test, Expression.Constant(false));

        if (ifTrue.Type != ifFalse.Type)
        {
            if (Nullable.GetUnderlyingType(ifTrue.Type) == ifFalse.Type)
                ifFalse = Expression.Convert(ifFalse, ifTrue.Type);
            else if (Nullable.GetUnderlyingType(ifFalse.Type) == ifTrue.Type)
                ifTrue = Expression.Convert(ifTrue, ifFalse.Type);
        }

        return Expression.Condition(test, ifTrue, ifFalse, ifTrue.Type);
    }

    // EF Core's answer for a condition that is unknown (null) is the same as for false: the row is not chosen.
    private static bool? And3(bool? left, bool? right) =>
        left == false || right == false ? false : left is null || right is null ? null : true;

    private static bool? Or3(bool? left, bool? right) =>
        left == true || right == true ? true : left is null || right is null ? null : false;

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType == ExpressionType.Coalesce || node.NodeType == ExpressionType.Assign)
            return base.VisitBinary(node);

        var left = Visit(node.Left)!;
        var right = Visit(node.Right)!;
        if (node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse
            && (left.Type == typeof(bool?) || right.Type == typeof(bool?)))
        {
            // Three-valued, and the right side is only evaluated when the left one does not decide: a false
            // left side of && (a true one of ||) never reaches an expression that would throw for a missing object.
            var isAnd = node.NodeType == ExpressionType.AndAlso;
            var decisive = Expression.Constant(!isAnd, typeof(bool?));
            var variable = Expression.Variable(typeof(bool?));
            var rest = Expression.Call(
                typeof(JsonColdStoreOwnedNullPropagation).GetMethod(
                    isAnd ? nameof(And3) : nameof(Or3),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!,
                variable,
                Expression.Convert(right, typeof(bool?)));
            return Expression.Block(
                typeof(bool?),
                [variable],
                Expression.Assign(variable, Expression.Convert(left, typeof(bool?))),
                Expression.Condition(Expression.Equal(variable, decisive), decisive, rest));
        }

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
