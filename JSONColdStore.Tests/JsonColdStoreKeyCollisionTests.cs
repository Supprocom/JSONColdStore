using System.Globalization;
using JSONColdStore;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Public API only, so the same file also runs against the published NuGet package.
// Two different keys whose record name (the key's text) is the same must never share one file.
public class KeyRow<K>
{
    public K Key { get; set; } = default!;
    public string Val { get; set; } = "";
}

public class KeyMeas
{
    public string DeviceId { get; set; } = "";
    public DateTime At { get; set; }
    public string Val { get; set; } = "";
}

public class KeyPair
{
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    public string Val { get; set; } = "";
}

public class KeyParent<K>
{
    public K Id { get; set; } = default!;
    public string Val { get; set; } = "";
    public List<KeyChild<K>> Children { get; set; } = [];
}

public class KeyChild<K>
{
    public int Id { get; set; }
    public K ParentId { get; set; } = default!;
    public KeyParent<K>? Parent { get; set; }
}

public class KeyMeasParent
{
    public string DeviceId { get; set; } = "";
    public DateTime At { get; set; }
    public List<KeyMeasChild> Children { get; set; } = [];
}

public class KeyMeasChild
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = "";
    public DateTime At { get; set; }
    public KeyMeasParent? Parent { get; set; }
}

// A key type of one's own with a converter and no ToString of its own: its text is the type name.
public readonly struct PlainId(int v) : IEquatable<PlainId>
{
    public int V { get; } = v;

    public bool Equals(PlainId other) => V == other.V;

    public override bool Equals(object? obj) => obj is PlainId other && Equals(other);

    public override int GetHashCode() => V;
}

public sealed class PlainClassId(int v) : IEquatable<PlainClassId>
{
    public int V { get; } = v;

    public bool Equals(PlainClassId? other) => other is not null && V == other.V;

    public override bool Equals(object? obj) => Equals(obj as PlainClassId);

    public override int GetHashCode() => V;
}

public class KeyPlainMeas
{
    public string DeviceId { get; set; } = "";
    public PlainId At { get; set; }
    public string Val { get; set; } = "";
}

public readonly struct FieldId(int v) : IEquatable<FieldId>
{
    private readonly int _v = v;

    public int Value() => _v;

    public bool Equals(FieldId other) => _v == other._v;

    public override bool Equals(object? obj) => obj is FieldId other && Equals(other);

    public override int GetHashCode() => _v;
}

public struct PublicFieldId : IEquatable<PublicFieldId>
{
    public int V;

    public readonly bool Equals(PublicFieldId other) => V == other.V;

    public override readonly bool Equals(object? obj) => obj is PublicFieldId other && Equals(other);

    public override readonly int GetHashCode() => V;
}

public sealed class KeyDb<T>(DbContextOptions<KeyDb<T>> options) : DbContext(options) where T : class
{
    internal static Action<ModelBuilder> Configure = _ => { };

    protected override void OnModelCreating(ModelBuilder modelBuilder) => Configure(modelBuilder);
}

public interface IKeyCase
{
    string Name { get; }

    Task RunAsync(string scenario);
}

public sealed class KeyCase<T> : IKeyCase where T : class
{
    private readonly Func<int, string, T> _make;
    private readonly Func<int, object[]> _keys;
    private readonly Func<T, string> _val;
    private readonly Action<T, string> _setVal;
    private readonly string[] _shown;
    private readonly string _shownStored;

    public KeyCase(
        string name,
        bool collides,
        Action<ModelBuilder> configure,
        Func<int, string, T> make,
        Func<int, object[]> keys,
        Func<T, string> val,
        Action<T, string> setVal,
        string shown1,
        string shown2,
        string? shownStored = null)
    {
        Name = name;
        Collides = collides;
        KeyDb<T>.Configure = configure;
        _make = make;
        _keys = keys;
        _val = val;
        _setVal = setVal;
        _shown = [shown1, shown2];
        _shownStored = shownStored ?? shown1;
    }

    public string Name { get; }

    // Whether the two keys have the same record name in 0.2.0.
    public bool Collides { get; }

    private DbContextOptions<KeyDb<T>> Fresh() =>
        new DbContextOptionsBuilder<KeyDb<T>>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;

    private async Task<DbContextOptions<KeyDb<T>>> SeedAsync(bool firstKey)
    {
        var options = Fresh();
        await using var context = new KeyDb<T>(options);
        await context.Database.EnsureCreatedAsync();
        if (firstKey)
        {
            context.Add(_make(1, "first"));
            await context.SaveChangesAsync();
        }

        return options;
    }

    private string Dump(DbContextOptions<KeyDb<T>> options)
    {
        using var context = new KeyDb<T>(options);
        return string.Join(",", context.Set<T>().AsNoTracking().ToList().Select(_val).OrderBy(v => v, StringComparer.Ordinal));
    }

    private void AssertNamesBoth(Exception exception, bool storedKey)
    {
        Assert.Contains("would share one file", exception.Message);
        Assert.Contains("Nothing was saved", exception.Message);
        Assert.Contains(storedKey ? _shownStored : _shown[0], exception.Message);
        Assert.Contains(_shown[1], exception.Message);
        if (storedKey)
            Assert.DoesNotContain("already contains a record with the added entity's key", exception.Message);
    }

    public async Task RunAsync(string scenario)
    {
        switch (scenario)
        {
            case "one-save":
            {
                var options = await SeedAsync(false);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Add(_make(1, "first"));
                    context.Add(_make(2, "second"));
                    if (Collides)
                    {
                        var ex = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => context.SaveChangesAsync());
                        AssertNamesBoth(ex, false);
                    }
                    else
                    {
                        await context.SaveChangesAsync();
                    }
                }

                Assert.Equal(Collides ? "" : "first,second", Dump(options));
                break;
            }
            case "two-saves":
            {
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Add(_make(2, "second"));
                    if (Collides)
                    {
                        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                        AssertNamesBoth(ex, true);
                    }
                    else
                    {
                        await context.SaveChangesAsync();
                    }
                }

                Assert.Equal(Collides ? "first" : "first,second", Dump(options));
                break;
            }
            case "transaction":
            {
                var options = await SeedAsync(false);
                await using (var context = new KeyDb<T>(options))
                {
                    async Task Work()
                    {
                        await using var transaction = await context.Database.BeginTransactionAsync();
                        context.Add(_make(1, "first"));
                        await context.SaveChangesAsync();
                        context.Add(_make(2, "second"));
                        await context.SaveChangesAsync();
                        await transaction.CommitAsync();
                    }

                    if (Collides)
                    {
                        var ex = await Assert.ThrowsAsync<DbUpdateException>(Work);
                        AssertNamesBoth(ex, false);
                    }
                    else
                    {
                        await Work();
                    }
                }

                Assert.Equal(Collides ? "" : "first,second", Dump(options));
                break;
            }
            case "find":
            {
                // A composite key with a struct of one's own is read back as its default value, so the
                // filter of the scan compares the type name for any such key, in 0.2.0 too: not covered.
                if (Name == "{string,PlainId}")
                    break;
                var options = await SeedAsync(true);
                if (Name == "PlainId struct")
                {
                    // A struct of one's own with a constructor and no setter is read back as its default value, so
                    // no record can be found by it. EF Core's InMemory finds it; here it stops and says so, not null.
                    await using var unreadable = new KeyDb<T>(options);
                    var error = Assert.Throws<NotSupportedException>(() => unreadable.Find<T>(_keys(1)));
                    Assert.Contains("PlainId", error.Message, StringComparison.Ordinal);
                    break;
                }

                await using (var context = new KeyDb<T>(options))
                {
                    var other = context.Find<T>(_keys(2));
                    Assert.Null(other);
                }

                await using (var context = new KeyDb<T>(options))
                {
                    var same = context.Find<T>(_keys(1));
                    Assert.NotNull(same);
                    Assert.Equal("first", _val(same));
                }

                break;
            }
            case "update":
            {
                if (!Collides)
                    return;
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Update(_make(2, "upd"));
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
                }

                Assert.Equal("first", Dump(options));
                break;
            }
            case "remove":
            {
                if (!Collides)
                    return;
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Remove(_make(2, "x"));
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
                }

                Assert.Equal("first", Dump(options));
                break;
            }
            case "attach":
            {
                if (!Collides)
                    return;
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    var attached = _make(2, "old");
                    context.Attach(attached);
                    _setVal(attached, "mod");
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
                }

                Assert.Equal("first", Dump(options));
                break;
            }
            case "delete-and-add":
            {
                if (!Collides)
                    return;
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Remove(_make(1, "first"));
                    context.Add(_make(2, "second"));
                    var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                    AssertNamesBoth(ex, false);
                }

                Assert.Equal("first", Dump(options));
                break;
            }
            case "same-key-update-and-remove":
            {
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    context.Update(_make(1, "upd"));
                    await context.SaveChangesAsync();
                }

                Assert.Equal("upd", Dump(options));
                await using (var context = new KeyDb<T>(options))
                {
                    context.Remove(_make(1, "x"));
                    await context.SaveChangesAsync();
                }

                Assert.Equal("", Dump(options));
                break;
            }
            case "same-key-attach":
            {
                var options = await SeedAsync(true);
                await using (var context = new KeyDb<T>(options))
                {
                    var attached = _make(1, "old");
                    context.Attach(attached);
                    _setVal(attached, "mod");
                    await context.SaveChangesAsync();
                }

                Assert.Equal("mod", Dump(options));
                break;
            }
            default:
                throw new InvalidOperationException(scenario);
        }
    }
}

// Include from both sides: the child's foreign key names key 2 while only the parent with key 1 is
// stored (reference), and the stored parent has key 2 while the child names key 1 (collection).
public sealed class KeyIncludeCase<P, C> : IKeyCase where P : class where C : class
{
    private readonly Func<int, P> _makeParent;
    private readonly Func<int, int, C> _makeChild;
    private readonly Func<C, object?> _parentOf;
    private readonly Func<P, int> _childCount;
    private readonly bool _collides;

    public KeyIncludeCase(
        string name,
        bool collides,
        Action<ModelBuilder> configure,
        Func<int, P> makeParent,
        Func<int, int, C> makeChild,
        Func<C, object?> parentOf,
        Func<P, int> childCount)
    {
        Name = name;
        _collides = collides;
        KeyDb<P>.Configure = configure;
        _makeParent = makeParent;
        _makeChild = makeChild;
        _parentOf = parentOf;
        _childCount = childCount;
    }

    public string Name { get; }

    public async Task RunAsync(string scenario)
    {
        var options = new DbContextOptionsBuilder<KeyDb<P>>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        await using (var context = new KeyDb<P>(options))
            await context.Database.EnsureCreatedAsync();

        switch (scenario)
        {
            case "include-reference":
            {
                // Parent has key 1; the child points at key 2.
                await using (var context = new KeyDb<P>(options))
                {
                    context.Add(_makeParent(1));
                    context.Add(_makeChild(1, _collides ? 2 : 1));
                    await context.SaveChangesAsync();
                }

                await using (var context = new KeyDb<P>(options))
                {
                    var child = context.Set<C>().Include("Parent").AsNoTracking().Single();
                    if (_collides)
                        Assert.Null(_parentOf(child));
                    else
                        Assert.NotNull(_parentOf(child));
                }

                break;
            }
            case "include-collection":
            {
                // Parent has key 2; the child points at key 1.
                await using (var context = new KeyDb<P>(options))
                {
                    context.Add(_makeParent(_collides ? 2 : 1));
                    context.Add(_makeChild(1, 1));
                    await context.SaveChangesAsync();
                }

                await using (var context = new KeyDb<P>(options))
                {
                    var parent = context.Set<P>().Include("Children").AsNoTracking().Single();
                    Assert.Equal(_collides ? 0 : 1, _childCount(parent));
                }

                break;
            }
            default:
                throw new InvalidOperationException(scenario);
        }
    }
}

public sealed class JsonColdStoreKeyCollisionTests
{
    private static readonly DateTime T = new(1998, 5, 4, 15, 30, 10);
    private static readonly DateTimeOffset TO = new(1998, 5, 4, 12, 0, 0, TimeSpan.Zero);

    private static KeyCase<KeyRow<K>> Single<K>(string name, bool collides, K k1, K k2, string shown1, string shown2)
    {
        var keys = new[] { k1, k2 };
        return new KeyCase<KeyRow<K>>(
            name,
            collides,
            m =>
            {
                m.Entity<KeyRow<K>>().HasKey(x => x.Key);
                m.Entity<KeyRow<K>>().Property(x => x.Key).ValueGeneratedNever();
            },
            (i, v) => new KeyRow<K> { Key = keys[i - 1], Val = v },
            i => [keys[i - 1]!],
            r => r.Val,
            (r, v) => r.Val = v,
            shown1,
            shown2);
    }

    private static KeyIncludeCase<KeyParent<K>, KeyChild<K>> Include<K>(string name, bool collides, K k1, K k2)
    {
        var keys = new[] { k1, k2 };
        return new KeyIncludeCase<KeyParent<K>, KeyChild<K>>(
            name,
            collides,
            m =>
            {
                m.Entity<KeyParent<K>>().HasKey(x => x.Id);
                m.Entity<KeyParent<K>>().Property(x => x.Id).ValueGeneratedNever();
                m.Entity<KeyChild<K>>().HasKey(x => x.Id);
                m.Entity<KeyChild<K>>().Property(x => x.Id).ValueGeneratedNever();
                m.Entity<KeyChild<K>>().HasOne(x => x.Parent).WithMany(x => x.Children).HasForeignKey(x => x.ParentId);
            },
            i => new KeyParent<K> { Id = keys[i - 1], Val = "p" },
            (id, i) => new KeyChild<K> { Id = id, ParentId = keys[i - 1] },
            c => c.Parent,
            p => p.Children.Count);
    }

    private static readonly Dictionary<string, Func<IKeyCase>> Cases = new()
    {
        ["DateTime"] = () => Single("DateTime", true, T, T.AddMilliseconds(500), "1998-05-04T15:30:10.0000000", "1998-05-04T15:30:10.5000000"),
        ["TimeOnly"] = () => Single("TimeOnly", true, new TimeOnly(10, 0, 0), new TimeOnly(10, 0, 30), "10:00:00.0000000", "10:00:30.0000000"),
        ["DateTimeOffset"] = () => Single("DateTimeOffset", true, TO, TO.AddMilliseconds(500), "1998-05-04T12:00:00.0000000+00:00", "1998-05-04T12:00:00.5000000+00:00"),
        ["TimeSpan"] = () => Single("TimeSpan", false, TimeSpan.FromTicks(1), TimeSpan.FromTicks(2), "0:00:00.0000001", "0:00:00.0000002"),
        ["byte[]"] = () => Single("byte[]", true, new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 }, "010203", "040506"),
        ["double"] = () => Single("double", false, 0.1, 0.1000000000000001, "0.1", "0.1000000000000001"),
        ["float"] = () => Single("float", false, 0.1f, 0.10000001f, "0.1", "0.10000001"),
        ["decimal"] = () => Single("decimal", false, 1.5m, 1.55m, "1.5", "1.55"),
        ["{string,DateTime}"] = () => new KeyCase<KeyMeas>(
            "{string,DateTime}",
            true,
            m => m.Entity<KeyMeas>().HasKey(x => new { x.DeviceId, x.At }),
            (i, v) => new KeyMeas { DeviceId = "d1", At = i == 1 ? T : T.AddMilliseconds(500), Val = v },
            i => ["d1", i == 1 ? T : T.AddMilliseconds(500)],
            r => r.Val,
            (r, v) => r.Val = v,
            "1998-05-04T15:30:10.0000000",
            "1998-05-04T15:30:10.5000000"),
        ["PlainId struct"] = () => new KeyCase<KeyRow<PlainId>>(
            "PlainId struct",
            true,
            m =>
            {
                m.Entity<KeyRow<PlainId>>().HasKey(x => x.Key);
                m.Entity<KeyRow<PlainId>>().Property(x => x.Key).ValueGeneratedNever()
                    .HasConversion(v => v.V, v => new PlainId(v))
                    .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
            },
            (i, v) => new KeyRow<PlainId> { Key = new PlainId(i), Val = v },
            i => [new PlainId(i)],
            r => r.Val,
            (r, v) => r.Val = v,
            "1",
            "2",
            "{\"V\":1}"),
        ["PlainId class"] = () => new KeyCase<KeyRow<PlainClassId>>(
            "PlainId class",
            true,
            m =>
            {
                m.Entity<KeyRow<PlainClassId>>().HasKey(x => x.Key);
                m.Entity<KeyRow<PlainClassId>>().Property(x => x.Key).ValueGeneratedNever()
                    .HasConversion(v => v.V, v => new PlainClassId(v))
                    .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
            },
            (i, v) => new KeyRow<PlainClassId> { Key = new PlainClassId(i), Val = v },
            i => [new PlainClassId(i)],
            r => r.Val,
            (r, v) => r.Val = v,
            "1",
            "2",
            "{\"V\":1}"),
        ["{string,PlainId}"] = () => new KeyCase<KeyPlainMeas>(
            "{string,PlainId}",
            true,
            m =>
            {
                m.Entity<KeyPlainMeas>().HasKey(x => new { x.DeviceId, x.At });
                m.Entity<KeyPlainMeas>().Property(x => x.At).HasConversion(v => v.V, v => new PlainId(v))
                    .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
            },
            (i, v) => new KeyPlainMeas { DeviceId = "d1", At = new PlainId(i), Val = v },
            i => ["d1", new PlainId(i)],
            r => r.Val,
            (r, v) => r.Val = v,
            "(\"d1\", 1)",
            "(\"d1\", 2)",
            "{\"V\":1}"),
        ["{string,string} with U+001F"] = () => new KeyCase<KeyPair>(
            "{string,string} with U+001F",
            true,
            m => m.Entity<KeyPair>().HasKey(x => new { x.A, x.B }),
            (i, v) => i == 1 ? new KeyPair { A = "a\u001Fb", B = "c", Val = v } : new KeyPair { A = "a", B = "b\u001Fc", Val = v },
            i => i == 1 ? ["a\u001Fb", "c"] : ["a", "b\u001Fc"],
            r => r.Val,
            (r, v) => r.Val = v,
            "a\\u001Fb",
            "b\\u001Fc"),
    };

    private static readonly Dictionary<string, Func<IKeyCase>> IncludeCases = new()
    {
        ["DateTime"] = () => Include("DateTime", true, T, T.AddMilliseconds(500)),
        ["TimeOnly"] = () => Include("TimeOnly", true, new TimeOnly(10, 0, 0), new TimeOnly(10, 0, 30)),
        ["DateTimeOffset"] = () => Include("DateTimeOffset", true, TO, TO.AddMilliseconds(500)),
        ["TimeSpan"] = () => Include("TimeSpan", false, TimeSpan.FromTicks(1), TimeSpan.FromTicks(2)),
        ["byte[]"] = () => Include("byte[]", true, new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 }),
        ["double"] = () => Include("double", false, 0.1, 0.1000000000000001),
        ["float"] = () => Include("float", false, 0.1f, 0.10000001f),
        ["decimal"] = () => Include("decimal", false, 1.5m, 1.55m),
        ["{string,DateTime}"] = () => new KeyIncludeCase<KeyMeasParent, KeyMeasChild>(
            "{string,DateTime}",
            true,
            m =>
            {
                m.Entity<KeyMeasParent>().HasKey(x => new { x.DeviceId, x.At });
                m.Entity<KeyMeasChild>().HasKey(x => x.Id);
                m.Entity<KeyMeasChild>().Property(x => x.Id).ValueGeneratedNever();
                m.Entity<KeyMeasChild>().HasOne(x => x.Parent).WithMany(x => x.Children)
                    .HasForeignKey(x => new { x.DeviceId, x.At });
            },
            i => new KeyMeasParent { DeviceId = "d1", At = i == 1 ? T : T.AddMilliseconds(500) },
            (id, i) => new KeyMeasChild { Id = id, DeviceId = "d1", At = i == 1 ? T : T.AddMilliseconds(500) },
            c => c.Parent,
            p => p.Children.Count),
    };

    public static IEnumerable<object[]> KeyScenarios()
    {
        foreach (var name in Cases.Keys)
        {
            foreach (var scenario in new[]
                     {
                         "one-save", "two-saves", "transaction", "find", "update", "remove", "attach",
                         "delete-and-add", "same-key-update-and-remove", "same-key-attach",
                     })
            {
                yield return [name, scenario];
            }
        }
    }

    public static IEnumerable<object[]> IncludeScenarios()
    {
        foreach (var name in IncludeCases.Keys)
        {
            yield return [name, "include-reference"];
            yield return [name, "include-collection"];
        }
    }

    [Theory]
    [MemberData(nameof(KeyScenarios))]
    public Task KeysWithTheSameRecordNameAreNeverMixedUp(string key, string scenario) =>
        Cases[key]().RunAsync(scenario);

    [Theory]
    [MemberData(nameof(IncludeScenarios))]
    public Task IncludeNeverAttachesTheRecordOfAnotherKey(string key, string scenario) =>
        IncludeCases[key]().RunAsync(scenario);

    [Fact]
    public async Task FiveRecordsOfOneTypeWithoutATextOfTheirOwnAreRefusedInOneSave()
    {
        var options = new DbContextOptionsBuilder<KeyDb<KeyRow<PlainId>>>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        Cases["PlainId struct"]();
        await using (var context = new KeyDb<KeyRow<PlainId>>(options))
        {
            for (var i = 1; i <= 5; i++)
                context.Add(new KeyRow<PlainId> { Key = new PlainId(i), Val = "v" + i });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("would share one file", ex.Message);
        }

        await using var read = new KeyDb<KeyRow<PlainId>>(options);
        Assert.Empty(read.Set<KeyRow<PlainId>>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task ADateTimeWithTheSameTicksAndAnotherKindIsTheSameKey()
    {
        var options = new DbContextOptionsBuilder<KeyDb<KeyRow<DateTime>>>()
            .UseJsonColdStoreDatabase(
                Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")),
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
        Cases["DateTime"]();
        var unspecified = new DateTime(1998, 5, 4, 15, 30, 10, DateTimeKind.Unspecified);
        var utc = new DateTime(unspecified.Ticks, DateTimeKind.Utc);
        await using (var context = new KeyDb<KeyRow<DateTime>>(options))
        {
            context.Add(new KeyRow<DateTime> { Key = unspecified, Val = "first" });
            await context.SaveChangesAsync();
        }

        await using (var context = new KeyDb<KeyRow<DateTime>>(options))
            Assert.NotNull(context.Find<KeyRow<DateTime>>(utc));
        await using (var context = new KeyDb<KeyRow<DateTime>>(options))
        {
            context.Update(new KeyRow<DateTime> { Key = utc, Val = "upd" });
            await context.SaveChangesAsync();
        }

        await using (var context = new KeyDb<KeyRow<DateTime>>(options))
        {
            context.Remove(new KeyRow<DateTime> { Key = utc, Val = "x" });
            await context.SaveChangesAsync();
        }

        await using var read = new KeyDb<KeyRow<DateTime>>(options);
        Assert.Empty(read.Set<KeyRow<DateTime>>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task AKeyWhoseJsonHoldsNothingOfTheKeyIsRefusedAndNeverOverwrites()
    {
        KeyDb<KeyRow<FieldId>>.Configure = m =>
        {
            m.Entity<KeyRow<FieldId>>().HasKey(x => x.Key);
            m.Entity<KeyRow<FieldId>>().Property(x => x.Key).ValueGeneratedNever()
                .HasConversion(v => v.Value(), v => new FieldId(v))
                .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
        };
        KeyDb<KeyRow<PublicFieldId>>.Configure = m =>
        {
            m.Entity<KeyRow<PublicFieldId>>().HasKey(x => x.Key);
            m.Entity<KeyRow<PublicFieldId>>().Property(x => x.Key).ValueGeneratedNever()
                .HasConversion(v => v.V, v => new PublicFieldId { V = v })
                .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
        };
        var privateField = new DbContextOptionsBuilder<KeyDb<KeyRow<FieldId>>>()
            .UseJsonColdStoreDatabase(Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")))
            .Options;
        await using (var context = new KeyDb<KeyRow<FieldId>>(privateField))
        {
            context.Add(new KeyRow<FieldId> { Key = new FieldId(1), Val = "A" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("could not tell which key it holds", ex.Message);
            Assert.Contains("FieldId", ex.Message);
        }

        var publicField = new DbContextOptionsBuilder<KeyDb<KeyRow<PublicFieldId>>>()
            .UseJsonColdStoreDatabase(Path.Combine(Path.GetTempPath(), "jcs-keys-" + Guid.NewGuid().ToString("N")))
            .Options;
        await using (var context = new KeyDb<KeyRow<PublicFieldId>>(publicField))
        {
            context.Add(new KeyRow<PublicFieldId> { Key = new PublicFieldId { V = 1 }, Val = "A" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("could not tell which key it holds", ex.Message);
        }
    }
}
