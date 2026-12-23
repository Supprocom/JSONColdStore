#pragma warning disable CS8618, CS8600, CS8601, CS8602, CS8604, CS8625, CS8629, CS8603
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace JSONColdStore.Tests.FilterTable;

public sealed record Cell(string Type, string Mode, string Case, string Terminal, string Verdict, string Detail);

public sealed record Case<TE>(string Name, params Expression<Func<TE, bool>>[] Filters);

public sealed class TypeSpec<TE, T>
    where TE : Row<T>, new()
{
    public required string Name { get; init; }

    public required T[] Values { get; init; }

    public bool KeyCapable { get; init; } = true;

    public Action<ModelBuilder>? Configure { get; init; }

    public required List<Case<TE>> Cases { get; init; }

    public IEqualityComparer<T>? Comparer { get; init; }
}

public interface ITypeSpec
{
    string Name { get; }

    IEnumerable<Cell> Run(string root, IReadOnlyList<string> modes);
}

public sealed class TypeSpecRunner<TE, T>(TypeSpec<TE, T> spec) : ITypeSpec
    where TE : Row<T>, new()
{
    public string Name => spec.Name;

    public IEnumerable<Cell> Run(string root, IReadOnlyList<string> modes)
    {
        foreach (var mode in modes)
        {
            if (mode == "key" && !spec.KeyCapable)
                continue;

            List<Cell> cells;
            try
            {
                cells = RunMode(root, mode);
            }
            catch (Exception ex)
            {
                cells = [new Cell(spec.Name, mode, "(setup)", "-", "Error", Short(ex) + " :: " + (Environment.GetEnvironmentVariable("TABLE_STACK") == "1" ? ex.ToString().Replace("\n", " ") : ""))];
            }

            foreach (var cell in cells)
                yield return cell;
        }
    }

    private List<Cell> RunMode(string root, string mode)
    {
        var cells = new List<Cell>();
        var id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(root, $"{Sanitize(spec.Name)}-{mode}-{id}");
        var memory = $"mem-{id}";
        var rows = new List<(int Id, T V)>();
        for (var i = 0; i < spec.Values.Length; i++)
        {
            var value = spec.Values[i];
            // A key is one file named by its text, so two values with the same text are one record.
            if (mode == "key"
                && (value is null
                    || (value is string { Length: 0 })
                    || rows.Any(row => (spec.Comparer ?? EqualityComparer<T>.Default).Equals(row.V, value)
                        || KeyText(row.V) == KeyText(value))))
            {
                continue;
            }

            rows.Add((i + 1, value));
        }

        foreach (var provider in new[] { "mem", "jcs" })
        {
            using var context = Open(provider, provider == "mem" ? memory : dir, mode);
            if (provider == "jcs")
                context.Database.EnsureCreated();

            context.AddRange(rows.Select(row => new TE { Id = row.Id, V = row.V }));
            context.SaveChanges();
        }

        using var mem = Open("mem", memory, mode);
        using var jcs = Open("jcs", dir, mode);
        mem.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        jcs.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        foreach (var testCase in spec.Cases)
        {
            List<int>? expected = null;
            string? expectedError = null;
            var oracleKey = $"{spec.Name}|{mode}|{testCase.Name.Replace("#t", "").Replace("#u", "")}";
            if (Oracle.TryGet(oracleKey, out var cached))
            {
                if (cached.StartsWith("ERR:"))
                    expectedError = cached[4..];
                else
                    expected = cached.Length == 3 ? [] : cached[3..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
            }
            else
            {
                try
                {
                    expected = Where(mem, testCase).OrderBy(id => id).ToList();
                }
                catch (Exception ex)
                {
                    expectedError = Short(ex);
                }

                Oracle.Put(oracleKey, expectedError is not null ? "ERR:" + expectedError : "OK:" + string.Join(",", expected!));
            }

            CurrentCs = CsharpAnswer(testCase, rows);
            cells.Add(Terminal(testCase, "Where", mode, expected, expectedError, () =>
                Where(jcs, testCase).OrderBy(id => id).ToList()));
            if (testCase.Name.Contains("#t"))
            {
                var single = testCase.Filters.Length == 1 ? testCase.Filters[0] : null;
                cells.Add(Terminal(testCase, "Count", mode, expected, expectedError, () =>
                    single is null ? Chain(jcs, testCase).Count() : jcs.Rows.Count(single)));
                cells.Add(Terminal(testCase, "Any", mode, expected, expectedError, () =>
                    single is null ? Chain(jcs, testCase).Any() : jcs.Rows.Any(single)));
                cells.Add(Terminal(testCase, "First", mode, expected, expectedError, () =>
                    new[] { (single is null ? Chain(jcs, testCase).First() : jcs.Rows.First(single)).Id }));
            }

            if (testCase.Name.Contains("#u"))
            {
                cells.Add(Terminal(testCase, "ExecuteUpdate", mode, expected, expectedError, () =>
                    Update(jcs, testCase)));
            }
        }

        foreach (var descending in new[] { false, true })
        {
            List<int>? expected = null;
            string? expectedError = null;
            var oracleKey = $"{spec.Name}|{mode}|order{descending}";
            if (Oracle.TryGet(oracleKey, out var cached))
            {
                if (cached.StartsWith("ERR:"))
                    expectedError = cached[4..];
                else
                    expected = cached.Length == 3 ? [] : cached[3..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
            }
            else
            {
                try
                {
                    expected = Order(mem, descending).ToList();
                }
                catch (Exception ex)
                {
                    expectedError = Short(ex);
                }

                Oracle.Put(oracleKey, expectedError is not null ? "ERR:" + expectedError : "OK:" + string.Join(",", expected!));
            }

            CurrentCs = null;
            try
            {
                var objects = rows.Select(row => new TE { Id = row.Id, V = row.V }).ToList();
                CurrentCs = (descending ? objects.OrderByDescending(o => o.V).ThenBy(o => o.Id) : objects.OrderBy(o => o.V).ThenBy(o => o.Id)).Select(o => o.Id).ToList();
            }
            catch (Exception)
            {
            }

            var orderCase = new Case<TE>(descending ? "OrderByDescending(V).ThenBy(Id)" : "OrderBy(V).ThenBy(Id)", r => true);
            cells.Add(Terminal(orderCase, "Where", mode, expected, expectedError, () => Order(jcs, descending).ToList()));
        }

        TryDelete(dir);
        return cells;
    }

    private Cell Terminal(
        Case<TE> testCase,
        string terminal,
        string mode,
        List<int>? expected,
        string? expectedError,
        Func<object> run)
    {
        var csExpected = CurrentCs;
        object? actual = null;
        Exception? failure = null;
        try
        {
            actual = run();
        }
        catch (Exception ex)
        {
            failure = ex is System.Reflection.TargetInvocationException { InnerException: not null } wrapped
                ? wrapped.InnerException
                : ex;
        }

        string verdict;
        string detail = "";
        if (expected is null)
        {
            verdict = failure is null ? "OursOnly" : "BothFail";
            detail = failure is null ? $"InMemory: {expectedError}" : $"InMemory: {expectedError} | ours: {Short(failure)}";
        }
        else if (failure is NotSupportedException)
        {
            verdict = "Refused";
            detail = Short(failure);
        }
        else if (failure is not null)
        {
            verdict = terminal == "First" && expected.Count == 0 && failure is InvalidOperationException ? "Same" : "Error";
            detail = Short(failure);
        }
        else
        {
            var ok = Matches(terminal, actual!, expected);
            verdict = ok ? "Same" : csExpected is not null && Matches(terminal, actual!, csExpected) ? "CSharp" : "WRONG";
            if (!ok)
                detail = $"ours={Describe(actual)} inMemory={Describe(expected)} csharp={Describe(csExpected)}";
        }

        return new Cell(spec.Name, mode, testCase.Name.Replace("#t", "").Replace("#u", ""), terminal, verdict, detail);
    }

    private static bool Matches(string terminal, object actual, List<int> expected) =>
        terminal switch
        {
            "Where" => ((List<int>)actual).SequenceEqual(expected),
            "Count" => (int)actual == expected.Count,
            "Any" => (bool)actual == expected.Count > 0,
            "First" => expected.Count > 0 && expected.Contains(((int[])actual)[0]),
            "ExecuteUpdate" => ((List<int>)actual).SequenceEqual(expected),
            _ => false,
        };

    private List<int>? CurrentCs;

    // C# with the library's one decision: byte[] compares by content. This is what the filter means
    // when it is run over the objects themselves.
    private List<int>? CsharpAnswer(Case<TE> testCase, List<(int Id, T V)> rows)
    {
        try
        {
            var objects = rows.Select(row => new TE { Id = row.Id, V = row.V }).ToList();
            IEnumerable<TE> query = objects;
            foreach (var filter in testCase.Filters)
            {
                if (Environment.GetEnvironmentVariable("TABLE_DEBUG") == testCase.Name.Replace("#t", "").Replace("#u", ""))
                    Console.WriteLine("ORACLE " + filter + " => " + ByteContent.Rewrite(filter));
                query = query.Where(ByteContent.Rewrite(filter).Compile());
            }

            return query.Select(row => row.Id).OrderBy(id => id).ToList();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Describe(object? value) =>
        value switch
        {
            List<int> list => "[" + string.Join(",", list) + "]",
            int[] array => "[" + string.Join(",", array) + "]",
            _ => value?.ToString() ?? "null",
        };

    private static IQueryable<TE> Chain(TableContext<TE, T> context, Case<TE> testCase)
    {
        IQueryable<TE> query = context.Rows;
        foreach (var filter in testCase.Filters)
            query = query.Where(filter);

        return query;
    }

    private static List<int> Order(TableContext<TE, T> context, bool descending) =>
        (descending
            ? context.Rows.OrderByDescending(row => row.V).ThenBy(row => row.Id)
            : context.Rows.OrderBy(row => row.V).ThenBy(row => row.Id)).Select(row => row.Id).ToList();

    private static List<int> Where(TableContext<TE, T> context, Case<TE> testCase) =>
        Chain(context, testCase).Select(row => row.Id).ToList();

    // Sets Flag on the matching rows, reads back which rows have it, and clears it again.
    private List<int> Update(TableContext<TE, T> context, Case<TE> testCase)
    {
        var changed = Chain(context, testCase).ExecuteUpdate(update => update.SetProperty(row => row.Flag, true));
        var flagged = context.Rows.AsJsonColdStoreExplicitScan().Where(row => row.Flag).Select(row => row.Id).ToList();
        context.Rows.AsJsonColdStoreExplicitScan().Where(row => row.Flag).ExecuteUpdate(update => update.SetProperty(row => row.Flag, false));
        if (changed != flagged.Count)
            throw new InvalidOperationException($"ExecuteUpdate returned {changed} but {flagged.Count} rows are flagged");

        flagged.Sort();
        return flagged;
    }

    private TableContext<TE, T> Open(string provider, string location, string mode) =>
        new(provider, location, mode, spec.Name, spec.Configure);

    private static string? KeyText(T value) =>
        Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);

    private static string Sanitize(string name) =>
        new(name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        catch (IOException)
        {
        }
    }

    internal static string Short(Exception ex)
    {
        var inner = ex is System.Reflection.TargetInvocationException { InnerException: not null } t ? t.InnerException! : ex;
        var message = inner.Message.Split('\n')[0].Replace("JSONColdStore EF provider support is incomplete: ", "");
        return inner.GetType().Name + ": " + (message.Length > 160 ? message[..160] : message);
    }
}

public static class ByteContent
{
    public static Expression<Func<TE, bool>> Rewrite<TE>(Expression<Func<TE, bool>> filter) =>
        (Expression<Func<TE, bool>>)new Visitor().Visit(filter);

    private static bool Same(byte[]? a, byte[]? b) => ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    private static bool In(IEnumerable<byte[]?> values, byte[]? value) => values.Any(v => Same(v, value));

    private sealed class Visitor : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && node.Method is null && (node.Left.Type == typeof(byte[]) || node.Right.Type == typeof(byte[])))
            {
                Expression eq = Expression.Call(typeof(ByteContent).GetMethod(nameof(Same), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!, Visit(node.Left), Visit(node.Right));
                return node.NodeType == ExpressionType.Equal ? eq : Expression.Not(eq);
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var span = node.Object is null && node.Arguments.Count == 3 && node.Method.DeclaringType == typeof(MemoryExtensions);
            Expression? source = node.Object is null && (node.Arguments.Count == 2 || span) ? node.Arguments[0] : node.Object;
            Expression? item = node.Object is null && (node.Arguments.Count == 2 || span) ? node.Arguments[1] : node.Arguments.Count == 1 ? node.Arguments[0] : null;
            // The array behind the span that C# 14 binds array.Contains to.
            while (source is { Type.IsByRefLike: true })
            {
                source = source switch
                {
                    UnaryExpression { NodeType: ExpressionType.Convert } converted => converted.Operand,
                    MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } converted => converted.Arguments[0],
                    _ => null,
                };
            }

            if (node.Method.Name == "Contains" && source is not null && item is not null && item.Type == typeof(byte[])
                && typeof(IEnumerable<byte[]>).IsAssignableFrom(source.Type))
            {
                return Expression.Call(typeof(ByteContent).GetMethod(nameof(In), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!,
                    Expression.Convert(Visit(source), typeof(IEnumerable<byte[]?>)), Visit(item));
            }

            return base.VisitMethodCall(node);
        }
    }
}

public static class Oracle
{
    private static readonly Dictionary<string, string> Values = Load();
    private static readonly object Gate = new();

    private static string? Path => Environment.GetEnvironmentVariable("TABLE_ORACLE");

    private static Dictionary<string, string> Load()
    {
        var values = new Dictionary<string, string>();
        if (Path is not null && File.Exists(Path))
        {
            foreach (var line in File.ReadAllLines(Path))
            {
                var tab = line.IndexOf('\t');
                if (tab > 0)
                    values[line[..tab]] = line[(tab + 1)..];
            }
        }

        return values;
    }

    public static bool TryGet(string key, out string value)
    {
        lock (Gate)
            return Values.TryGetValue(key, out value!);
    }

    public static void Put(string key, string value)
    {
        lock (Gate)
        {
            Values[key] = value;
            if (Path is not null)
                File.AppendAllText(Path, key + "\t" + value.Replace("\n", " ") + "\n");
        }
    }
}

public interface ICacheName
{
    string CacheName { get; }
}

public sealed class TableContext<TE, T>(
    string provider,
    string location,
    string mode,
    string cacheName,
    Action<ModelBuilder>? configure) : DbContext, ICacheName
    where TE : Row<T>, new()
{
    public string CacheName { get; } = $"{cacheName}|{mode}";

    public DbSet<TE> Rows => Set<TE>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        options.ReplaceService<IModelCacheKeyFactory, TableModelCacheKeyFactory>();
        if (provider == "mem")
        {
            options.UseInMemoryDatabase(location);
            return;
        }

        options.UseJsonColdStoreDatabase(
            location,
            builder => builder.UseFsyncOnWrite(false).UseFullScanPolicy(
                mode == "plain" ? JsonColdStoreScanPolicy.AllowSilentScans : JsonColdStoreScanPolicy.AllowExplicitScans));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<TE>();
        entity.Property(row => row.Id).ValueGeneratedNever();
        if (mode == "key")
        {
            entity.HasKey(row => row.V);
            entity.Property(row => row.V).ValueGeneratedNever();
        }
        else
        {
            entity.HasKey(row => row.Id);
            if (mode == "index")
                entity.HasIndex(row => row.V);
        }

        configure?.Invoke(modelBuilder);
    }
}

public sealed class TableModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), ((ICacheName)context).CacheName, designTime);
}
