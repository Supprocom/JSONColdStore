using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

// EF Core answers null for a member or a method of something that is not there (`x.Name.ToLower()` with no
// name, `x.Part.Code` with no part), where compiled C# throws. Such a value is read as null (a lifted value
// for a value type), so that a comparison with it is false, as in EF Core. This covers the record's own
// values, owned and related objects, a member of a derived type read through a cast of a record that is not
// of that type, and Max, Min and Average over an empty collection of the record.
internal sealed class JsonColdStoreOwnedNullPropagation : ExpressionVisitor
{
    private readonly HashSet<(Type Owner, string Name)> _ownedReferences;
    private readonly HashSet<Expression> _guarded = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<Type> _derivedTypes;

    // Collection navigations are never missing: a query loads them empty.
    private readonly HashSet<(Type Owner, string Name)> _collections;

    private JsonColdStoreOwnedNullPropagation(
        HashSet<(Type Owner, string Name)> ownedReferences,
        HashSet<(Type Owner, string Name)> collections,
        HashSet<Type> derivedTypes)
    {
        _ownedReferences = ownedReferences;
        _collections = collections;
        _derivedTypes = derivedTypes;
    }

    internal static Expression Rewrite(Expression body, IModel model)
    {
        var references = new HashSet<(Type, string)>();
        var collections = new HashSet<(Type, string)>();
        foreach (var entityType in model.GetEntityTypes())
        {
            foreach (var navigation in entityType.GetSkipNavigations())
                collections.Add((entityType.ClrType, navigation.Name));

            foreach (var navigation in entityType.GetNavigations())
            {
                // An owned object, or a related record (loaded for the filter): either may be missing.
                if (!navigation.IsCollection && (!navigation.IsOnDependent || !navigation.ForeignKey.IsOwnership))
                    references.Add((entityType.ClrType, navigation.Name));
                if (navigation.IsCollection)
                    collections.Add((entityType.ClrType, navigation.Name));
            }
        }

        var derived = model.GetEntityTypes()
            .Where(entityType => entityType.BaseType is not null && !entityType.IsOwned())
            .Select(entityType => entityType.ClrType)
            .ToHashSet();

        return new JsonColdStoreOwnedNullPropagation(references, collections, derived).Visit(body);
    }

    // A value read from the queried record (or from an element of one of its collections), not a captured one.
    private static bool FromRecord(Expression? expression) => expression switch
    {
        ParameterExpression => true,
        MemberExpression member => FromRecord(member.Expression),
        UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast => FromRecord(cast.Operand),
        MethodCallExpression { Object: null, Arguments.Count: > 0 } call
            when call.Method.DeclaringType == typeof(Enumerable) => FromRecord(call.Arguments[0]),
        _ => false,
    };

    private static bool CanBeNull(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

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

    protected override Expression VisitParameter(ParameterExpression node)
    {
        // An element of a primitive collection may itself be null.
        if (node.Type == typeof(string) || Nullable.GetUnderlyingType(node.Type) is not null)
            _guarded.Add(node);
        return node;
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        var result = ReadMember(node);
        if (FromRecord(node)
            && CanBeNull(node.Type)
            && !(node.Expression is { } owner && _collections.Contains((owner.Type, node.Member.Name))))
        {
            _guarded.Add(result);
        }

        return result;
    }

    private Expression ReadMember(MemberExpression node)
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

        if (node.Expression is null)
            return base.VisitMember(node);

        var visited = Visit(node.Expression)!;
        if (MayBeMissing(visited))
        {
            // A member of something that may be missing: a reference is read null-safe, and so is a nullable
            // value. Its Value is the nullable itself; HasValue answers for itself.
            if (!visited.Type.IsValueType)
                return Guard(visited, variable => Expression.MakeMemberAccess(variable, node.Member));

            if (node.Member.DeclaringType != visited.Type)
            {
                return Guard(
                    visited,
                    variable => Expression.MakeMemberAccess(Expression.Property(variable, "Value"), node.Member));
            }

            if (node.Member.Name == "Value")
                return visited;
        }

        return ReferenceEquals(visited, node.Expression) ? node : node.Update(visited);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var target = node.Object is null ? null : Visit(node.Object);
        var parameters = node.Method.GetParameters();
        var arguments = node.Arguments.Select(argument => Visit(argument)!).ToArray();
        var isEnumerable = target is null
            && node.Method.DeclaringType == typeof(Enumerable)
            && arguments.Length > 0;

        // Max, Min and Average of nothing have no value: EF Core answers null where .NET throws.
        if (isEnumerable
            && node.Method.Name is nameof(Enumerable.Max) or nameof(Enumerable.Min) or nameof(Enumerable.Average)
            && !CanBeNull(node.Type)
            && FromRecord(node.Arguments[0]))
        {
            return AggregateOrNull(node, arguments);
        }

        // Any, Count, Sum, ... over a collection that is missing.
        if (isEnumerable && !arguments[0].Type.IsValueType && MayBeMissing(arguments[0]))
        {
            return Guard(
                arguments[0],
                variable => Call(node, null, arguments.Skip(1).Prepend(variable).ToArray()));
        }

        // A method of something that may be missing answers null.
        if (target is not null
            && node.Method.Name != "GetValueOrDefault"
            && (MayBeMissing(target) || Nullable.GetUnderlyingType(target.Type) == node.Object!.Type))
        {
            var guarded = Guard(
                target,
                variable => Call(
                    node,
                    target.Type != node.Object!.Type && Nullable.GetUnderlyingType(target.Type) is not null
                        ? Expression.Property(variable, "Value")
                        : variable,
                    arguments));

            // EF Core: a missing value equals only a missing value.
            return node.Method.Name == nameof(Equals) && arguments.Length >= 1 && guarded.Type == typeof(bool?)
                ? Expression.Coalesce(
                    guarded,
                    Expression.Equal(
                        Expression.Convert(arguments[0], typeof(object)),
                        Expression.Constant(null, typeof(object))))
                : guarded;
        }

        if (target is not null)
            target = Restore(target, node.Object!.Type);

        var unchanged = ReferenceEquals(target, node.Object) && arguments.SequenceEqual(node.Arguments);
        return unchanged ? node : Call(node, target, arguments);
    }

    // The call, or null when a value it needs is missing.
    private Expression Call(MethodCallExpression node, Expression? target, Expression[] arguments)
    {
        var parameters = node.Method.GetParameters();
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index].Type != parameters[index].ParameterType
                && Nullable.GetUnderlyingType(arguments[index].Type) == parameters[index].ParameterType)
            {
                var missing = index;
                var guarded = Guard(
                    arguments[missing],
                    variable =>
                    {
                        var given = (Expression[])arguments.Clone();
                        given[missing] = Expression.Property(variable, "Value");
                        return Call(node, target, given);
                    });

                // EF Core: a missing value is in no list, which is "false" and not unknown, so that
                // `!list.Contains(...)` keeps the row.
                return node.Method.Name == nameof(Enumerable.Contains) && guarded.Type == typeof(bool?)
                    ? Expression.Coalesce(guarded, Expression.Constant(false))
                    : guarded;
            }
        }

        return Expression.Call(target, node.Method, arguments);
    }

    private Expression AggregateOrNull(MethodCallExpression node, Expression[] arguments)
    {
        var source = Expression.Variable(arguments[0].Type);
        var element = node.Method.GetParameters()[0].ParameterType.GetGenericArguments()[0];
        var lifted = Lift(node.Type);
        var value = Call(node, null, arguments.Skip(1).Prepend(source).ToArray());
        var block = Expression.Block(
            lifted,
            [source],
            Expression.Assign(source, arguments[0]),
            Expression.Condition(
                Expression.AndAlso(
                    Expression.NotEqual(source, Expression.Constant(null, source.Type)),
                    Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [element], source)),
                value.Type == lifted ? value : Expression.Convert(value, lifted),
                Expression.Default(lifted)));
        _guarded.Add(block);
        return block;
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

    protected override Expression VisitNewArray(NewArrayExpression node) =>
        node.Update(node.Expressions.Select(item => Restore(Visit(item)!, item.Type)).ToArray());

    protected override ElementInit VisitElementInit(ElementInit node) =>
        node.Update(node.Arguments.Select(argument => Restore(Visit(argument)!, argument.Type)).ToArray());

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

        // A conversion of a missing value is missing too.
        return node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
            ? Expression.MakeUnary(
                node.NodeType,
                operand,
                Nullable.GetUnderlyingType(operand.Type) == node.Operand.Type ? Lift(node.Type) : node.Type,
                node.Method)
            : Expression.MakeUnary(node.NodeType, operand, null!);
    }

    protected override Expression VisitConditional(ConditionalExpression node)
    {
        var test = Visit(node.Test)!;
        var ifTrue = Visit(node.IfTrue)!;
        var ifFalse = Visit(node.IfFalse)!;
        if (ReferenceEquals(test, node.Test)
            && ReferenceEquals(ifTrue, node.IfTrue)
            && ReferenceEquals(ifFalse, node.IfFalse))
        {
            return node;
        }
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
