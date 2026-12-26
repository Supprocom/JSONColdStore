using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace JSONColdStore.Infrastructure;

// The one place that decides which expressions a query may contain. Every filter, ordering,
// projection and ExecuteUpdate value runs as compiled .NET code over a record that was just read,
// so only what such a record really holds can be asked of it: the entity's mapped scalar
// properties (and those of its owned and complex types), and whatever .NET code does with those
// values. Anything else (a navigation whose related records are not loaded, an unmapped member,
// the entity itself, a subquery over another set) would run against an empty or missing value and
// answer "no rows" or "every row" without an error. Those stop here and name the expression.
// Nothing is allowed unless it is listed here.
internal static class JsonColdStoreQueryGuard
{
    private const int MaxExpressionText = 160;

    // THE TWO SWITCHES for complex and owned types. While false, a member of such an object, the
    // object itself (`x.Part == null`) and an owned collection (`x.Items.Any(...)`) are refused: on
    // 0.2.0 they throw NullReferenceException where EF answers null, or answer wrongly
    // (`Address == null` was true for no row). Complex types are stored and read since b9ab2ed;
    // owned types are loaded with their owner. The rules in Walker treat them like loaded records
    // (the uses of the two switches in this file).
    internal static bool ComplexTypesAreLoaded => true;

    internal static bool OwnedTypesAreLoaded => true;

    private static bool IsLoadedKind(ITypeBase type) =>
        type is IComplexType ? ComplexTypesAreLoaded : type is IEntityType entity && entity.IsOwned() && OwnedTypesAreLoaded;

    private static bool IsEmbedded(ITypeBase type) =>
        type is IComplexType || type is IEntityType owned && owned.IsOwned();

    // `what` names the part of the query ("The filter", "The ordering", ...). `root` is the node
    // that stands for the entity in `body`; it is null for an expression that may not use the entity
    // at all (an ExecuteUpdate constant). `related` collects the navigation paths ("Orders",
    // "Orders.Lines") that the expression reads and that the caller loads before running it; when it
    // is null, navigations are refused.
    internal static void Check(
        IModel model,
        string what,
        Expression body,
        Expression? root,
        ICollection<string>? related = null,
        WalkMode mode = WalkMode.Strict)
    {
        var walker = new Walker(model, what, root, body, related, mode);
        walker.Visit(body);
    }

    internal static void CheckLambda(
        IModel model,
        string what,
        LambdaExpression lambda,
        ICollection<string>? related = null,
        WalkMode mode = WalkMode.Strict) =>
        Check(model, what, lambda.Body, lambda.Parameters.Count == 1 ? lambda.Parameters[0] : null, related, mode);

    // A projection that reads related records runs on the instances they were loaded into, which are
    // neither tracked nor what was asked for: it may return values, not records.
    internal static void CheckProjection(IModel model, LambdaExpression projection, ICollection<string>? related)
    {
        CheckLambda(model, "The projection", projection, related, WalkMode.Projection);
        if (related is { Count: > 0 } && ReturnsRecords(model, projection.Body))
        {
            throw Refuse(
                "The projection",
                "returns records together with values of related records, which is not supported. "
                + "Return values, or load the records with Include and project in memory.",
                projection.Body);
        }
    }

    private static bool ReturnsRecords(IModel model, Expression result) => result switch
    {
        NewExpression create => create.Arguments.Any(argument => ReturnsRecords(model, argument)),
        MemberInitExpression init => ReturnsRecords(model, init.NewExpression)
            || init.Bindings.Any(binding => binding is not MemberAssignment assignment
                || ReturnsRecords(model, assignment.Expression)),
        NewArrayExpression array => array.Expressions.Any(item => ReturnsRecords(model, item)),
        ConditionalExpression choice => ReturnsRecords(model, choice.IfTrue) || ReturnsRecords(model, choice.IfFalse),
        UnaryExpression unary => ReturnsRecords(model, unary.Operand) || IsRecords(model, unary.Type),
        _ => IsRecords(model, result.Type),
    };

    private static bool IsRecords(IModel model, Type type)
    {
        bool IsRecord(Type candidate) => model.FindEntityType(candidate) is { } entity && !entity.IsOwned();
        return IsRecord(type)
            || type != typeof(string)
            && type.GetInterfaces().Append(type).Any(face =>
                face.IsGenericType
                && face.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && IsRecord(face.GetGenericArguments()[0]));
    }

    // Strict: only mapped scalars and loaded navigations are read from the record.
    // Lenient (filters and orderings on an entity type WITHOUT navigations): everything the record
    // holds is there, so the whole record and computed members may be used; a [NotMapped]
    // property with its own field is never stored and stays refused.
    // Projection: runs on the read record like EF's last Select, so the whole record and unmapped
    // members may be used; navigations are still refused.
    internal enum WalkMode { Strict, Lenient, Projection }

    // The mode for a filter or ordering over this entity type.
    internal static WalkMode ModeFor(IModel model, Type entityClrType) =>
        ModeFor(model.FindEntityType(entityClrType));

    internal static WalkMode ModeFor(IEntityType? entity) =>
        entity is not null
        && !entity.GetDerivedTypesInclusive().Any(type => type.GetNavigations().Any() || type.GetSkipNavigations().Any())
            ? WalkMode.Lenient
            : WalkMode.Strict;

    private static NotSupportedException Refuse(string what, string reason, Expression whole) =>
        new(
            "JSONColdStore EF provider support is incomplete: "
            + what + " " + reason
            + " Expression: " + ExpressionText(whole));

    private sealed record Ref(ITypeBase Type, string Path, bool ViaNavigation);

    private sealed class Walker(
        IModel model,
        string what,
        Expression? root,
        Expression whole,
        ICollection<string>? related,
        WalkMode mode)
        : ExpressionVisitor
    {
        private readonly HashSet<ParameterExpression> nestedParameters = [];
        private readonly Dictionary<ParameterExpression, Ref> bound = [];

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node)
        {
            if (node is null)
                return null;

            if (ReferenceEquals(node, root))
            {
                if (mode != WalkMode.Strict)
                    return node;

                throw Refuse(
                    what,
                    $"uses the whole '{node.Type.Name}' record itself (passed to a method, compared, "
                    + "converted or returned), which is not supported. Use its mapped properties.",
                    whole);
            }

            if (!IsAllowedKind(node.NodeType) && !IsBagProperty(node))
            {
                throw Refuse(
                    what,
                    $"uses an expression of kind '{node.NodeType}', which is not supported.",
                    whole);
            }

            if (node.Type is { } type && IsQueryable(type))
            {
                throw Refuse(
                    what,
                    "uses a query over a set (a subquery, or a DbSet captured from outside). "
                    + "Query the other set first and pass the result in as a list.",
                    whole);
            }

            return base.Visit(node);
        }

        // `bag["Name"]` of a shared type that is a dictionary: a mapped property of the record.
        private bool IsBagProperty(Expression node) =>
            node is IndexExpression
            {
                Object: { } target,
                Arguments: [ConstantExpression { Value: string name }],
            }
            && Resolve(target) is { Type: IEntityType { IsPropertyBag: true } bag }
            && bag.FindProperty(name) is not null;

        protected override Expression VisitIndex(IndexExpression node) =>
            IsBagProperty(node) ? node : base.VisitIndex(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (nestedParameters.Contains(node))
                return node;

            if (bound.ContainsKey(node))
            {
                throw Refuse(
                    what,
                    $"uses a related '{node.Type.Name}' record itself (passed to a method, compared, "
                    + "converted or returned), which is not supported. Use its mapped properties.",
                    whole);
            }

            throw Refuse(what, "uses a parameter that is not part of the query.", whole);
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            foreach (var parameter in node.Parameters)
            {
                if (bound.ContainsKey(parameter))
                    continue;

                if (IsEntityType(parameter.Type))
                {
                    throw Refuse(
                        what,
                        $"uses a lambda over '{parameter.Type.Name}' records, which is not supported "
                        + "(a subquery, or a collection of records that this query does not load).",
                        whole);
                }

                nestedParameters.Add(parameter);
            }

            Visit(node.Body);
            return node;
        }

        // `Expression.Invoke(lambda, entity)`, as a predicate combined by the caller builds it: the
        // lambda's parameter stands for whatever the argument is.
        protected override Expression VisitInvocation(InvocationExpression node)
        {
            if (node.Expression is LambdaExpression lambda && lambda.Parameters.Count == node.Arguments.Count)
            {
                for (var i = 0; i < node.Arguments.Count; i++)
                {
                    if (Resolve(node.Arguments[i]) is { } reference)
                        bound[lambda.Parameters[i]] = reference with { ViaNavigation = false };
                    else
                        Visit(node.Arguments[i]);
                }

                Visit(lambda);
                return node;
            }

            return base.VisitInvocation(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            // `related == null` and `related != null` on a loaded reference navigation.
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && node.Method is null)
            {
                if (IsNullConstant(node.Right) && IsNullComparable(Resolve(node.Left)))
                    return node;
                if (IsNullConstant(node.Left) && IsNullComparable(Resolve(node.Right)))
                    return node;

                // `(record as Derived) != null` is a type test.
                if (IsNullConstant(node.Right) && IsSafeCast(node.Left)
                    || IsNullConstant(node.Left) && IsSafeCast(node.Right))
                {
                    return node;
                }
            }

            if (mode != WalkMode.Strict
                && node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && (IsRoot(node.Left) || IsRoot(node.Right)))
            {
                throw Refuse(
                    what,
                    "compares the whole record with another one, which is not supported "
                    + "(EF Core compares by key, a record read here would be compared by reference). "
                    + "Compare their keys.",
                    whole);
            }

            return base.VisitBinary(node);
        }

        // `record is Derived`: a record is read as the type it was saved as.
        protected override Expression VisitTypeBinary(TypeBinaryExpression node) =>
            node.NodeType is ExpressionType.TypeIs
            && Resolve(node.Expression) is { Type: IEntityType from }
            && InSameHierarchy(from, node.TypeOperand) is not null
                ? node
                : base.VisitTypeBinary(node);

        // The model type of `type` when it belongs to the hierarchy of `from`.
        private IEntityType? InSameHierarchy(IEntityType from, Type type) =>
            model.FindEntityType(type) is { } to && to.GetRootType() == from.GetRootType() ? to : null;

        // The record that a cast within its hierarchy (`(Derived)record`, `record as Derived`) stands for.
        private Ref? ResolveCast(UnaryExpression cast) =>
            Resolve(cast.Operand) is { Type: IEntityType from } reference && InSameHierarchy(from, cast.Type) is { } to
                ? reference with { Type = to }
                : null;

        private bool IsSafeCast(Expression expression) =>
            expression is UnaryExpression { NodeType: ExpressionType.TypeAs } cast && ResolveCast(cast) is not null;

        private bool IsRoot(Expression? expression) =>
            root is not null
            && (ReferenceEquals(expression, root)
                || expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast
                && ResolveCast(cast) is not null
                && IsRoot(cast.Operand));

        private static bool IsNullComparable(Ref? reference) =>
            reference is { } found
            && (found.ViaNavigation
                || IsEmbedded(found.Type) && IsLoadedKind(found.Type));

        private static bool IsNullConstant(Expression node) =>
            node is ConstantExpression { Value: null }
            || node is UnaryExpression { NodeType: ExpressionType.Convert, Operand: ConstantExpression { Value: null } };

        protected override Expression VisitMember(MemberExpression node)
        {
            var owner = Resolve(node.Expression);
            if (owner is null)
            {
                // A member of something this check cannot follow back to the entity. A captured
                // value is plain .NET; a record that came from a navigation or a method is not.
                if (node.Expression is { } target && IsEntityType(target.Type))
                {
                    Visit(target);
                    if (!IsParameterFree(target))
                    {
                        throw Refuse(
                            what,
                            $"uses '{node.Member.Name}' of a '{target.Type.Name}' record that this check "
                            + "cannot follow back to the queried record, which is not supported.",
                            whole);
                    }

                    return node;
                }

                return base.VisitMember(node);
            }

            var name = node.Member.Name;
            if (IsEmbedded(owner.Type) && !IsLoadedKind(owner.Type))
            {
                // Run on 0.2.0 against InMemory: a member of an owned object throws
                // NullReferenceException where EF answers null, and `owned == null` is never true.
                throw Refuse(
                    what,
                    $"uses '{name}' of the owned object '{owner.Type.DisplayName()}', which is not "
                    + "supported yet: it throws NullReferenceException when the owned object is missing "
                    + "where EF Core answers null.",
                    whole);
            }

            if (owner.Type.FindProperty(name) is { } property && !property.IsShadowProperty())
                return node;

            // A complex collection is read with its record.
            if (ComplexTypesAreLoaded && owner.Type.FindComplexProperty(name) is { IsCollection: true })
                return node;

            if (mode != WalkMode.Strict && IsRoot(node.Expression)
                && node.Member is PropertyInfo or FieldInfo
                && owner.Type is IEntityType { } rootType
                && rootType.FindNavigation(name) is null
                && rootType.FindSkipNavigation(name) is null
                && (mode == WalkMode.Projection || !IsStoredUnmapped(node.Member)))
            {
                return node;
            }

            // A projection may return an owned object itself: it is loaded with its owner.
            if (mode == WalkMode.Projection
                && OwnedTarget(owner.Type, name) is IEntityType ownedRecord
                && IsLoadedKind(ownedRecord))
            {
                return node;
            }

            if (OwnedTarget(owner.Type, name) is not null || Resolve(node) is { ViaNavigation: true })
            {
                // A record part or a related record is not a value: only its members are asked.
                throw Refuse(
                    what,
                    $"uses '{owner.Type.DisplayName()}.{name}' itself, which is not supported. "
                    + "Use its mapped properties.",
                    whole);
            }

            if (owner.Type is IEntityType entity)
            {
                var navigation = entity.FindNavigation(name);
                if (navigation is { IsCollection: true } && navigation.TargetEntityType.IsOwned())
                {
                    if (IsLoadedKind(navigation.TargetEntityType))
                        return node;
                }
                else if (RelatedCollection(entity, name) is not null && Use(owner, name))
                {
                    return node;
                }

                if (navigation is not null || entity.FindSkipNavigation(name) is not null)
                {
                    var many = navigation?.IsCollection ?? entity.FindSkipNavigation(name)!.IsCollection;
                    throw Refuse(
                        what,
                        $"uses the navigation '{entity.DisplayName()}.{name}' "
                        + (many ? "(a collection of related records)" : "(a related record)")
                        + ", which is not loaded here: related records can be read in filters, orderings, "
                        + "projections and query filters, not in ExecuteUpdate values or through an owned "
                        + "object. Load the entities with Include and work on them in memory.",
                        whole);
                }
            }

            throw Refuse(
                what,
                $"uses '{owner.Type.DisplayName()}.{name}', which is not a mapped property of the model "
                + "(ignored, [NotMapped], computed, or a shadow or indexer property). A property that is "
                + "computed from mapped properties works after AsEnumerable() or ToList(): filter there.",
                whole);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var method = node.Method;
            var declaring = method.DeclaringType;

            if (declaring is not null && IsEfCoreAssembly(declaring.Assembly))
            {
                // EF.Property is rewritten to the member before the check when the member exists.
                // What is left (a shadow property, a missing name) and everything else of EF Core
                // (EF.Functions.Like, EF.Constant, ...) has no in-memory meaning.
                throw Refuse(
                    what,
                    $"calls '{declaring.Name}.{method.Name}', which only has a meaning when EF Core "
                    + "translates it, and JSONColdStore runs the query as .NET code.",
                    whole);
            }

            if (method.Name is nameof(Enumerable.Contains)
                && (node.Object is { } contained && CollectionOf(contained) is { }
                    || node.Object is null && node.Arguments.Count > 0 && CollectionOf(node.Arguments[0]) is { }))
            {
                throw Refuse(
                    what,
                    "asks whether the related records contain a record (records are compared by "
                    + "reference, not by key), which is not supported.",
                    whole);
            }

            if (method.Name is nameof(Enumerable.Contains)
                && (node.Object is { } list && IsComplexCollection(list)
                    || node.Object is null && node.Arguments.Count > 0 && IsComplexCollection(node.Arguments[0])))
            {
                throw Refuse(
                    what,
                    "asks whether a complex collection contains an object (it would be compared by the "
                    + "class's own equality, not value by value). Use Any over its members.",
                    whole);
            }

            // A record handed back by a method (First(), a conversion, ...) is not followed.
            if (mode == WalkMode.Strict && !node.Type.IsValueType && IsEntityType(node.Type) && !IsParameterFree(node))
            {
                throw Refuse(
                    what,
                    $"uses a '{node.Type.Name}' record returned by '{method.Name}', which is not supported.",
                    whole);
            }

            if (declaring == typeof(Enumerable) && node.Arguments.Count > 0
                && CollectionOf(node.Arguments[0]) is { } source)
            {
                if (method.Name is nameof(Enumerable.Contains))
                {
                    throw Refuse(
                        what,
                        $"asks whether the related '{source.Type.DisplayName()}' records contain a record "
                        + "(records are compared by reference, not by key), which is not supported.",
                        whole);
                }

                Visit(node.Arguments[0]);
                foreach (var argument in node.Arguments.Skip(1))
                {
                    if (argument is LambdaExpression lambda
                        && lambda.Parameters.Count >= 1
                        && lambda.Parameters[0].Type == source.Type.ClrType)
                    {
                        bound[lambda.Parameters[0]] = new Ref(source.Type, source.Path, false);
                    }

                    Visit(argument);
                }

                return node;
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable)
            {
                throw Refuse(
                    what,
                    "uses a query over a set (a subquery, or a DbSet captured from outside). "
                    + "Query the other set first and pass the result in as a list.",
                    whole);
            }

            return node;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is QueryParameterExpression)
                return node;

            throw Refuse(
                what,
                $"uses an EF Core expression of kind '{node.GetType().Name}', which is not supported.",
                whole);
        }

        // A property with its own field (an auto property) that the model does not map: it is never
        // stored, so a filter on it would read the default value of every record.
        private static bool IsStoredUnmapped(MemberInfo member) =>
            member is FieldInfo
            || member is PropertyInfo property
            && property.DeclaringType?.GetField(
                    "<" + property.Name + ">k__BackingField",
                    BindingFlags.Instance | BindingFlags.NonPublic) is not null;

        // The model part that an expression denotes when it is the entity, an owned or complex member
        // chain from it, a related record of a reference navigation that is loaded for it, or a lambda
        // parameter bound to the elements of a loaded collection navigation; null when it is anything else.
        private Ref? Resolve(Expression? expression)
        {
            if (expression is null)
                return null;

            if (root is not null && ReferenceEquals(expression, root))
                return FindEntityType(expression.Type) is { } entity ? new Ref(entity, "", false) : null;

            if (expression is ParameterExpression parameter)
                return bound.GetValueOrDefault(parameter);

            if (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast)
                return ResolveCast(cast);

            if (expression is MemberExpression { Expression: { } inner } member
                && Resolve(inner) is { } owner)
            {
                var name = member.Member.Name;
                if (OwnedTarget(owner.Type, name) is { } owned)
                    return new Ref(owned, owner.Path, false);

                if (owner.Type is IEntityType entityType
                    && entityType.FindNavigation(name) is { IsCollection: false } navigation
                    && !navigation.TargetEntityType.IsOwned()
                    && Use(owner, name))
                {
                    return new Ref(
                        navigation.TargetEntityType,
                        owner.Path.Length == 0 ? name : owner.Path + "." + name,
                        true);
                }
            }

            return null;
        }

        private bool IsComplexCollection(Expression expression) =>
            expression is MemberExpression { Expression: { } inner } member
            && Resolve(inner) is { } owner
            && owner.Type.FindComplexProperty(member.Member.Name) is { IsCollection: true };

        // The loaded collection navigation (and its element type) that an expression denotes.
        private (IEntityType Type, string Path)? CollectionOf(Expression expression)
        {
            if (expression is not MemberExpression { Expression: { } inner } member
                || Resolve(inner) is not { Type: IEntityType entityType } owner)
            {
                return null;
            }

            var name = member.Member.Name;
            var path = owner.Path.Length == 0 ? name : owner.Path + "." + name;
            if (entityType.FindNavigation(name) is { IsCollection: true } owned && owned.TargetEntityType.IsOwned())
                return IsLoadedKind(owned.TargetEntityType) ? (owned.TargetEntityType, path) : null;

            return RelatedCollection(entityType, name) is { } target && Use(owner, name) ? (target, path) : null;
        }

        // The element type of a collection navigation to related records (skip navigations included).
        private static IEntityType? RelatedCollection(IEntityType entity, string name)
        {
            if (entity.FindNavigation(name) is { } navigation)
            {
                return navigation.IsCollection && !navigation.TargetEntityType.IsOwned()
                    ? navigation.TargetEntityType
                    : null;
            }

            return entity.FindSkipNavigation(name) is { IsCollection: true } skip ? skip.TargetEntityType : null;
        }

        // Notes a navigation for loading. An owned object's own navigations are not loaded.
        private bool Use(Ref owner, string name)
        {
            if (related is null || IsEmbedded(owner.Type))
                return false;

            related.Add(owner.Path.Length == 0 ? name : owner.Path + "." + name);
            return true;
        }

        private static ITypeBase? OwnedTarget(ITypeBase owner, string name)
        {
            if (owner.FindComplexProperty(name) is { IsCollection: false } complex)
                return complex.ComplexType;

            if (owner is IEntityType entity
                && entity.FindNavigation(name) is { IsCollection: false } navigation
                && navigation.TargetEntityType.IsOwned())
            {
                return navigation.TargetEntityType;
            }

            return null;
        }

        private IEntityType? FindEntityType(Type type) =>
            model.FindEntityType(type)
            ?? model.GetEntityTypes().FirstOrDefault(entity => entity.ClrType == type && !entity.IsOwned());

        private bool IsEntityType(Type type) => model.FindEntityType(type) is not null;

        private static bool IsParameterFree(Expression expression)
        {
            var finder = new ParameterFinder();
            finder.Visit(expression);
            return !finder.Found;
        }
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        internal bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found = true;
            return node;
        }
    }

    private static bool IsEfCoreAssembly(Assembly assembly) =>
        assembly == typeof(EF).Assembly
        || assembly.GetName().Name == "Microsoft.EntityFrameworkCore.Relational";

    private static bool IsQueryable(Type type) => typeof(IQueryable).IsAssignableFrom(type);

    private static bool IsAllowedKind(ExpressionType kind) => kind switch
    {
        ExpressionType.Add or ExpressionType.AddChecked or ExpressionType.And
            or ExpressionType.AndAlso or ExpressionType.ArrayIndex or ExpressionType.ArrayLength
            or ExpressionType.Call or ExpressionType.Coalesce or ExpressionType.Conditional
            or ExpressionType.Constant or ExpressionType.Convert or ExpressionType.ConvertChecked
            or ExpressionType.Divide or ExpressionType.Equal or ExpressionType.ExclusiveOr
            or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
            or ExpressionType.Invoke or ExpressionType.Lambda or ExpressionType.LeftShift
            or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
            or ExpressionType.ListInit or ExpressionType.MemberAccess or ExpressionType.MemberInit
            or ExpressionType.Modulo or ExpressionType.Multiply or ExpressionType.MultiplyChecked
            or ExpressionType.Negate or ExpressionType.NegateChecked or ExpressionType.New
            or ExpressionType.NewArrayBounds or ExpressionType.NewArrayInit or ExpressionType.Not
            or ExpressionType.NotEqual or ExpressionType.OnesComplement or ExpressionType.Or
            or ExpressionType.OrElse or ExpressionType.Parameter or ExpressionType.Power
            or ExpressionType.Quote or ExpressionType.RightShift or ExpressionType.Subtract
            or ExpressionType.SubtractChecked or ExpressionType.TypeAs or ExpressionType.TypeIs
            or ExpressionType.UnaryPlus or ExpressionType.Default or ExpressionType.Extension => true,
        _ => false,
    };

    // A short, readable text of the expression. Literals and captured values are not shown: they
    // may be personal data.
    internal static string ExpressionText(Expression expression)
    {
        var text = Print(expression);
        return text.Length <= MaxExpressionText ? text : text[..(MaxExpressionText - 3)] + "...";
    }

    private static string Print(Expression? node)
    {
        switch (node)
        {
            case null:
                return "";
            case ParameterExpression parameter:
                return parameter.Name ?? parameter.Type.Name;
            case ConstantExpression constant:
                return constant.Value is null ? "null"
                    : IsClosure(constant.Type) ? "$" : "?";
            case MemberExpression member:
                if (member.Expression is null)
                    return member.Member.DeclaringType?.Name + "." + member.Member.Name;
                return RootIsClosure(member) ? "$" + member.Member.Name : Print(member.Expression) + "." + member.Member.Name;
            case MethodCallExpression call:
            {
                var args = call.Arguments.AsEnumerable();
                var target = call.Object;
                if (target is null && call.Method.IsDefined(typeof(ExtensionAttribute), false) && call.Arguments.Count > 0)
                {
                    target = call.Arguments[0];
                    args = call.Arguments.Skip(1);
                }

                var prefix = target is null ? call.Method.DeclaringType?.Name + "." : Print(target) + ".";
                return prefix + call.Method.Name + "(" + string.Join(", ", args.Select(Print)) + ")";
            }
            case BinaryExpression binary:
                return "(" + Print(binary.Left) + " " + Operator(binary.NodeType) + " " + Print(binary.Right) + ")";
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.Quote } unary:
                return Print(unary.Operand);
            case UnaryExpression unary:
                return Operator(unary.NodeType) + "(" + Print(unary.Operand) + ")";
            case ConditionalExpression conditional:
                return "(" + Print(conditional.Test) + " ? " + Print(conditional.IfTrue) + " : " + Print(conditional.IfFalse) + ")";
            case LambdaExpression lambda:
                return "(" + string.Join(", ", lambda.Parameters.Select(Print)) + ") => " + Print(lambda.Body);
            case NewExpression create:
                return "new " + create.Type.Name + "(" + string.Join(", ", create.Arguments.Select(Print)) + ")";
            case MemberInitExpression init:
                return Print(init.NewExpression) + " { ... }";
            case QueryParameterExpression queryParameter:
                return "$" + queryParameter.Name;
            default:
                return "<" + node.NodeType + ">";
        }
    }

    private static bool IsClosure(Type type) =>
        type.IsDefined(typeof(CompilerGeneratedAttribute), false);

    private static bool RootIsClosure(MemberExpression member)
    {
        Expression? current = member;
        while (current is MemberExpression { Expression: { } inner })
            current = inner;

        return current is ConstantExpression constant && constant.Value is not null
            && (IsClosure(constant.Type) || constant.Value is DbContext);
    }

    private static string Operator(ExpressionType kind) => kind switch
    {
        ExpressionType.Equal => "==",
        ExpressionType.NotEqual => "!=",
        ExpressionType.GreaterThan => ">",
        ExpressionType.GreaterThanOrEqual => ">=",
        ExpressionType.LessThan => "<",
        ExpressionType.LessThanOrEqual => "<=",
        ExpressionType.AndAlso => "&&",
        ExpressionType.OrElse => "||",
        ExpressionType.Add or ExpressionType.AddChecked => "+",
        ExpressionType.Subtract or ExpressionType.SubtractChecked => "-",
        ExpressionType.Multiply or ExpressionType.MultiplyChecked => "*",
        ExpressionType.Divide => "/",
        ExpressionType.Modulo => "%",
        ExpressionType.Coalesce => "??",
        ExpressionType.Not => "!",
        ExpressionType.Negate or ExpressionType.NegateChecked => "-",
        _ => kind.ToString(),
    };
}
