#pragma warning disable EF1001
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Linq.Expressions;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JSONColdStore.Tests;

/// <summary>
/// Every converter EF's own selector gives, in every place, against EF's InMemory provider: the app must get
/// the same values and the same rows with this provider, which applies the converter.
/// </summary>
public sealed class JsonColdStoreConverterMatrixTests
{
    private static readonly Type[] ClrTypes =
    [
        typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
        typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(char), typeof(string),
        typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(DateOnly),
        typeof(TimeOnly), typeof(byte[]), typeof(Hue), typeof(TinyHue), typeof(Uri), typeof(IPAddress),
        typeof(PhysicalAddress),
    ];

    private static IEnumerable<object[]> Pairs()
    {
        var selector = new ValueConverterSelector(new ValueConverterSelectorDependencies());
        var seen = new HashSet<string>();
        foreach (var model in ClrTypes)
        {
            foreach (var provider in ClrTypes)
            {
                foreach (var info in selector.Select(model, provider))
                {
                    var converter = info.Create();
                    if (converter.ModelClrType != model || converter.ProviderClrType != provider)
                        continue;

                    var name = Name(model) + " to " + Name(provider) + " with " + Name(converter.GetType());
                    if (seen.Add(name))
                        yield return [name];
                }
            }
        }
    }

    // xunit runs the tests of one class one after another, so the pairs are shared out among four classes.
    public static IEnumerable<object[]> PairsOf(int part) => Pairs().Where((_, index) => index % 4 == part);

    [Theory]
    [MemberData(nameof(PairsOf), 0)]
    public Task ABuiltInConverterGivesWhatInMemoryGives(string pair) => CheckPair(pair);

    public sealed class Part2
    {
        [Theory]
        [MemberData(nameof(PairsOf), 1, MemberType = typeof(JsonColdStoreConverterMatrixTests))]
        public Task ABuiltInConverterGivesWhatInMemoryGives(string pair) => CheckPair(pair);
    }

    public sealed class Part3
    {
        [Theory]
        [MemberData(nameof(PairsOf), 2, MemberType = typeof(JsonColdStoreConverterMatrixTests))]
        public Task ABuiltInConverterGivesWhatInMemoryGives(string pair) => CheckPair(pair);
    }

    public sealed class Part4
    {
        [Theory]
        [MemberData(nameof(PairsOf), 3, MemberType = typeof(JsonColdStoreConverterMatrixTests))]
        public Task ABuiltInConverterGivesWhatInMemoryGives(string pair) => CheckPair(pair);
    }

    private static async Task CheckPair(string pair)
    {
        var selector = new ValueConverterSelector(new ValueConverterSelectorDependencies());
        var (model, provider, _) = Find(selector, pair);
        var results = new List<string>();
        var inconclusive = new List<string>();
        foreach (var place in new[] { "ordinary", "indexed", "key", "foreign-key", "nullable", "owned" })
        {
            if (place == "nullable" && !model.IsValueType)
                continue;

            var samples = Samples(model, provider);
            var type = model;
            if (place == "nullable")
            {
                type = typeof(Nullable<>).MakeGenericType(model);
                var nullable = Array.CreateInstance(type, samples.Length + 1);
                for (var i = 0; i < samples.Length; i++)
                    nullable.SetValue(samples.GetValue(i), i);
                samples = nullable;
            }

            var run = (Task<(string Memory, string Store)>)typeof(JsonColdStoreConverterMatrixTests)
                .GetMethod(nameof(RunPlace), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type)
                .Invoke(null, [place, provider, samples])!;
            var (memory, store) = await run;
            if (memory.StartsWith("EXCEPTION", StringComparison.Ordinal))
                inconclusive.Add(place + ": InMemory itself fails: " + memory);
            else if (memory != store)
                results.Add(place + ": InMemory " + memory + " / store " + store);
        }

        Assert.True(inconclusive.Count == 0, pair + "\n" + string.Join("\n", inconclusive));
        Assert.True(results.Count == 0, pair + "\n" + string.Join("\n", results));
    }

    private static async Task<(string Memory, string Store)> RunPlace<T>(
        string place,
        Type provider,
        T[] values)
    {
        var memory = await Exercise(place, values, provider, memory: true);
        var store = await Exercise(place, values, provider, memory: false);
        return (memory, store);
    }

    private static async Task<string> Exercise<T>(
        string place,
        T[] values,
        Type provider,
        bool memory)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "jsoncoldstore-tests", "matrix-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var builder = new DbContextOptionsBuilder<MatrixContext<T>>();
            if (memory)
                builder.UseInMemoryDatabase("matrix-" + Guid.NewGuid().ToString("N"));
            else
                builder.UseJsonColdStoreDatabase(directory, store => store
                    .UseFsyncOnWrite(false)
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
            builder.ReplaceService<IModelCacheKeyFactory, MatrixKeyFactory>();
            builder.EnableServiceProviderCaching(true);
            // The classes of one run have more than twenty providers between them.
            builder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            var key = place + "|" + typeof(T).FullName + "|" + provider.FullName;
            var text = new StringBuilder();

            await using (var context = new MatrixContext<T>(builder.Options, place, key, provider))
            {
                await context.Database.EnsureCreatedAsync();
                Add(context, place, values);
                await context.SaveChangesAsync();
            }

            await using (var context = new MatrixContext<T>(builder.Options, place, key, provider))
                text.Append(await Read(context, place, values, memory));

            return text.ToString();
        }
        catch (Exception exception)
        {
            return "EXCEPTION " + exception.GetType().Name + ": " + exception.Message.Split('\n')[0];
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static void Add<T>(MatrixContext<T> context, string place, T[] values)
    {
        // A bool has two values: each key is added once, also where the samples repeat one.
        var keys = new HashSet<T>();
        for (var i = 0; i < values.Length; i++)
        {
            switch (place)
            {
                case "ordinary":
                    context.Add(new Ordinary<T> { Id = i + 1, P = values[i] });
                    break;
                case "indexed":
                    context.Add(new Indexed<T> { Id = i + 1, P = values[i] });
                    break;
                case "key":
                    if (keys.Add(values[i]))
                        context.Add(new Keyed<T> { Id = values[i], Name = "n" + i });
                    break;
                case "foreign-key":
                    if (keys.Add(values[i]))
                        context.Add(new Principal<T> { Id = values[i] });
                    context.Add(new Dependent<T> { Id = i + 1, ParentId = values[i] });
                    break;
                case "nullable":
                    context.Add(new Ordinary<T> { Id = i + 1, P = values[i] });
                    break;
                case "owned":
                    context.Add(new Owner<T> { Id = i + 1, In = new Inner<T> { P = values[i] } });
                    break;
            }
        }
    }

    private static async Task<string> Read<T>(MatrixContext<T> context, string place, T[] values, bool memory)
    {
        // InMemory compares byte[] by reference in Contains and in a join; this provider compares the content, as a
        // database does (and as both do for ==). There the answer is worked out from InMemory's rows.
        var byContent = memory && typeof(T) == typeof(byte[]);
        var a = values[0];
        var b = values[1];
        var list = new List<T> { values[0], values[2] };
        var text = new StringBuilder();
        // InMemory can't order values without an order of their own (byte[], Uri, IPAddress, PhysicalAddress), so
        // there is nothing to compare an OrderBy on them with.
        var ordered = typeof(IComparable).IsAssignableFrom(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
        switch (place)
        {
            case "ordinary":
                text.Append(Show((await context.Set<Ordinary<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.P)));
                if (ordered)
                    text.Append(Show((await context.Set<Ordinary<T>>().OrderBy(e => e.P).ToListAsync()).Select(e => e.Id)));
                if (ordered)
                    text.Append(Show((await context.Set<Ordinary<T>>().OrderByDescending(e => e.P).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((await context.Set<Ordinary<T>>().Where(Eq<Ordinary<T>, T>("P", b)).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((byContent
                    ? (await context.Set<Ordinary<T>>().ToListAsync()).Where(e => Has(list, e.P)).OrderBy(e => e.Id).ToList()
                    : await context.Set<Ordinary<T>>().Where(e => list.Contains(e.P)).OrderBy(e => e.Id).ToListAsync())
                    .Select(e => e.Id)));
                break;
            case "indexed":
                text.Append(Show((await context.Set<Indexed<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.P)));
                if (ordered)
                    text.Append(Show((await context.Set<Indexed<T>>().OrderBy(e => e.P).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((await context.Set<Indexed<T>>().Where(Eq<Indexed<T>, T>("P", b)).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((byContent
                    ? (await context.Set<Indexed<T>>().ToListAsync()).Where(e => Has(list, e.P)).OrderBy(e => e.Id).ToList()
                    : await context.Set<Indexed<T>>().Where(e => list.Contains(e.P)).OrderBy(e => e.Id).ToListAsync())
                    .Select(e => e.Id)));
                break;
            case "key":
                text.Append(Show((await context.Set<Keyed<T>>().OrderBy(e => e.Name).ToListAsync()).Select(e => e.Id)));
                if (ordered)
                    text.Append(Show((await context.Set<Keyed<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.Name)));
                text.Append(Show((await context.Set<Keyed<T>>().Where(Eq<Keyed<T>, T>("Id", b)).ToListAsync()).Select(e => e.Name)));
                text.Append(Show((byContent
                    ? (await context.Set<Keyed<T>>().ToListAsync()).Where(e => Has(list, e.Id)).OrderBy(e => e.Name).ToList()
                    : await context.Set<Keyed<T>>().Where(e => list.Contains(e.Id)).OrderBy(e => e.Name).ToListAsync())
                    .Select(e => e.Name)));
                text.Append(Show(new[] { (await context.Set<Keyed<T>>().FindAsync(a))?.Name }));
                break;
            case "foreign-key":
                text.Append(Show((await context.Set<Dependent<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.ParentId)));
                if (ordered)
                    text.Append(Show((await context.Set<Dependent<T>>().OrderBy(e => e.ParentId).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((await context.Set<Dependent<T>>().Where(Eq<Dependent<T>, T>("ParentId", b)).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((byContent
                    ? (await context.Set<Dependent<T>>().ToListAsync()).Where(e => Has(list, e.ParentId)).OrderBy(e => e.Id).ToList()
                    : await context.Set<Dependent<T>>().Where(e => list.Contains(e.ParentId)).OrderBy(e => e.Id).ToListAsync())
                    .Select(e => e.Id)));
                // Every dependent here has its principal.
                text.Append(Show(byContent
                    ? (await context.Set<Dependent<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.ParentId)
                    : (await context.Set<Dependent<T>>().Include(e => e.Parent).OrderBy(e => e.Id).ToListAsync()).Select(e => e.Parent != null ? e.Parent.Id : default!)));
                break;
            case "nullable":
                text.Append(Show((await context.Set<Ordinary<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.P)));
                if (ordered)
                    text.Append(Show((await context.Set<Ordinary<T>>().OrderBy(e => e.P).ToListAsync()).Select(e => e.Id)));
                break;
            case "owned":
                text.Append(Show((await context.Set<Owner<T>>().OrderBy(e => e.Id).ToListAsync()).Select(e => e.In.P)));
                if (ordered)
                    text.Append(Show((await context.Set<Owner<T>>().OrderBy(e => e.In.P).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((await context.Set<Owner<T>>().Where(Eq<Owner<T>, T>("In.P", b)).ToListAsync()).Select(e => e.Id)));
                text.Append(Show((byContent
                    ? (await context.Set<Owner<T>>().ToListAsync()).Where(e => Has(list, e.In.P)).OrderBy(e => e.Id).ToList()
                    : await context.Set<Owner<T>>().Where(e => list.Contains(e.In.P)).OrderBy(e => e.Id).ToListAsync())
                    .Select(e => e.Id)));
                break;
        }

        return text.ToString();
    }

    private static bool Has<T>(List<T> list, T value) =>
        list.Any(item => System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(item, value));

    private static Expression<Func<TE, bool>> Eq<TE, T>(string path, T value)
    {
        var parameter = Expression.Parameter(typeof(TE), "e");
        Expression member = parameter;
        foreach (var name in path.Split('.'))
            member = Expression.Property(member, name);

        return Expression.Lambda<Func<TE, bool>>(
            Expression.Equal(member, Expression.Constant(value, typeof(T))),
            parameter);
    }

    private static string Show<T>(IEnumerable<T> values) =>
        "[" + string.Join(",", values.Select(v => v switch
        {
            null => "null",
            byte[] bytes => Convert.ToHexString(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString(),
        })) + "]";

    private static (Type Model, Type Provider, Type Converter) Find(ValueConverterSelector selector, string pair)
    {
        foreach (var model in ClrTypes)
        {
            foreach (var provider in ClrTypes)
            {
                foreach (var info in selector.Select(model, provider))
                {
                    var converter = info.Create();
                    if (converter.ModelClrType == model
                        && converter.ProviderClrType == provider
                        && Name(model) + " to " + Name(provider) + " with " + Name(converter.GetType()) == pair)
                        return (model, provider, converter.GetType());
                }
            }
        }

        throw new InvalidOperationException(pair);
    }

    private static string Name(Type type) =>
        type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(",", type.GetGenericArguments().Select(Name)) + ">"
            : type.IsArray ? Name(type.GetElementType()!) + "[]" : type.Name;

    private static Array Samples(Type model, Type provider)
    {
        object[] values;
        if (model == typeof(string))
        {
            values = provider switch
            {
                var p when p == typeof(bool) => ["False", "True", "False"],
                var p when p == typeof(char) => ["a", "b", "c"],
                var p when p == typeof(Guid) => [Guid.Parse("00000000-0000-0000-0000-000000000001").ToString(), Guid.Parse("00000000-0000-0000-0000-000000000002").ToString(), Guid.Parse("00000000-0000-0000-0000-000000000003").ToString()],
                var p when p == typeof(DateTime) => ["2020-01-01T00:00:00.0000000", "2021-01-01T00:00:00.0000000", "2022-01-01T00:00:00.0000000"],
                var p when p == typeof(DateTimeOffset) => ["2020-01-01T00:00:00.0000000+00:00", "2021-01-01T00:00:00.0000000+00:00", "2022-01-01T00:00:00.0000000+00:00"],
                var p when p == typeof(TimeSpan) => ["01:00:00", "02:00:00", "03:00:00"],
                var p when p == typeof(DateOnly) => ["2020-01-01", "2021-01-01", "2022-01-01"],
                var p when p == typeof(TimeOnly) => ["01:00:00", "02:00:00", "03:00:00"],
                var p when p == typeof(Uri) => ["http://a/", "http://b/", "http://c/"],
                var p when p == typeof(IPAddress) => ["10.0.0.1", "10.0.0.2", "10.0.0.3"],
                var p when p == typeof(PhysicalAddress) => ["000000000001", "000000000002", "000000000003"],
                var p when p == typeof(Hue) || p == typeof(TinyHue) => ["Red", "Green", "Blue"],
                var p when p == typeof(byte[]) => ["a", "b", "c"],
                var p when p == typeof(string) => ["a", "b", "c"],
                _ => ["1", "2", "3"],
            };
        }
        else if (model == typeof(bool))
            values = [false, true, false];
        else if (model == typeof(byte)) values = [(byte)1, (byte)2, (byte)3];
        else if (model == typeof(sbyte)) values = [(sbyte)1, (sbyte)2, (sbyte)3];
        else if (model == typeof(short)) values = [(short)1, (short)2, (short)3];
        else if (model == typeof(ushort)) values = [(ushort)1, (ushort)2, (ushort)3];
        else if (model == typeof(int)) values = [1, 2, 3];
        else if (model == typeof(uint)) values = [1u, 2u, 3u];
        else if (model == typeof(long)) values = [1L, 2L, 3L];
        else if (model == typeof(ulong)) values = [1UL, 2UL, 3UL];
        else if (model == typeof(float)) values = [1.5f, 2.5f, 3.5f];
        else if (model == typeof(double)) values = [1.5, 2.5, 3.5];
        else if (model == typeof(decimal)) values = [1.5m, 2.5m, 3.5m];
        else if (model == typeof(char)) values = ['a', 'b', 'c'];
        else if (model == typeof(Guid)) values = [Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002"), Guid.Parse("00000000-0000-0000-0000-000000000003")];
        else if (model == typeof(DateTime)) values = [new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc)];
        else if (model == typeof(DateTimeOffset)) values = [new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero)];
        else if (model == typeof(TimeSpan)) values = [TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3)];
        else if (model == typeof(DateOnly)) values = [new DateOnly(2020, 1, 1), new DateOnly(2021, 1, 1), new DateOnly(2022, 1, 1)];
        else if (model == typeof(TimeOnly)) values = [new TimeOnly(1, 0), new TimeOnly(2, 0), new TimeOnly(3, 0)];
        else if (model == typeof(byte[])) values = [new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }];
        else if (model == typeof(Hue)) values = [Hue.Red, Hue.Green, Hue.Blue];
        else if (model == typeof(TinyHue)) values = [TinyHue.Red, TinyHue.Green, TinyHue.Blue];
        else if (model == typeof(Uri)) values = [new Uri("http://a/"), new Uri("http://b/"), new Uri("http://c/")];
        else if (model == typeof(IPAddress)) values = [IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"), IPAddress.Parse("10.0.0.3")];
        else if (model == typeof(PhysicalAddress)) values = [PhysicalAddress.Parse("000000000001"), PhysicalAddress.Parse("000000000002"), PhysicalAddress.Parse("000000000003")];
        else throw new InvalidOperationException(model.Name);

        var array = Array.CreateInstance(model, values.Length);
        for (var i = 0; i < values.Length; i++)
            array.SetValue(values[i], i);
        return array;
    }

    private sealed class MatrixKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((IMatrixKey)context).Key, designTime);
    }

    private interface IMatrixKey
    {
        string Key { get; }
    }

    private sealed class MatrixContext<T>(
        DbContextOptions<MatrixContext<T>> options,
        string place,
        string key,
        Type provider) : DbContext(options), IMatrixKey
    {
        private void Configure(PropertyBuilder<T> property) => property.HasConversion(provider);

        public string Key { get; } = key;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            switch (place)
            {
                case "ordinary":
                case "nullable":
                    modelBuilder.Entity<Ordinary<T>>().Property(e => e.Id).ValueGeneratedNever();
                    Configure(modelBuilder.Entity<Ordinary<T>>().Property(e => e.P));
                    break;
                case "indexed":
                    modelBuilder.Entity<Indexed<T>>().Property(e => e.Id).ValueGeneratedNever();
                    Configure(modelBuilder.Entity<Indexed<T>>().Property(e => e.P));
                    modelBuilder.Entity<Indexed<T>>().HasIndex(e => e.P);
                    break;
                case "key":
                    modelBuilder.Entity<Keyed<T>>().HasKey(e => e.Id);
                    Configure(modelBuilder.Entity<Keyed<T>>().Property(e => e.Id).ValueGeneratedNever());
                    break;
                case "foreign-key":
                    Configure(modelBuilder.Entity<Principal<T>>().Property(e => e.Id).ValueGeneratedNever());
                    modelBuilder.Entity<Dependent<T>>().Property(e => e.Id).ValueGeneratedNever();
                    modelBuilder.Entity<Dependent<T>>()
                        .HasOne(e => e.Parent)
                        .WithMany()
                        .HasForeignKey(e => e.ParentId);
                    break;
                case "owned":
                    modelBuilder.Entity<Owner<T>>().Property(e => e.Id).ValueGeneratedNever();
                    modelBuilder.Entity<Owner<T>>().OwnsOne(e => e.In, b => Configure(b.Property(i => i.P)));
                    break;
            }
        }
    }

    public enum Hue { Red, Green, Blue }

    public enum TinyHue : byte { Red, Green, Blue }

    public sealed class Ordinary<T> { public int Id { get; set; } public T P { get; set; } = default!; }
    public sealed class Indexed<T> { public int Id { get; set; } public T P { get; set; } = default!; }
    public sealed class Keyed<T> { public T Id { get; set; } = default!; public string Name { get; set; } = string.Empty; }
    public sealed class Principal<T> { public T Id { get; set; } = default!; }
    public sealed class Dependent<T> { public int Id { get; set; } public T ParentId { get; set; } = default!; public Principal<T>? Parent { get; set; } }
    public sealed class Owner<T> { public int Id { get; set; } public Inner<T> In { get; set; } = new(); }
    public sealed class Inner<T> { public T P { get; set; } = default!; }
}
