using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>
/// A find by a key type of one's own is decided the way EF Core's InMemory decides it (measured on 10.0.8):
/// the type's Equals finds the record; a type without value equality finds nothing there, and here it
/// stops with an error that names the type and says what is missing, never a silent null.
/// </summary>
public sealed class JsonColdStoreKeyComparerTests
{
    [Fact]
    public void AKeyTypeWithEqualsFindsItsRecordFreshAndTracked()
    {
        var root = NewDirectory();
        using (var context = new ComparerContext<ComparerEqKey>(root, v => new ComparerEqKey(v), k => k.V))
        {
            context.Add(new KeyComparerRow<ComparerEqKey> { Key = new ComparerEqKey(1), Val = "v" });
            context.SaveChanges();
        }

        using (var context = new ComparerContext<ComparerEqKey>(root, v => new ComparerEqKey(v), k => k.V))
            Assert.Equal("v", context.Find<KeyComparerRow<ComparerEqKey>>(new ComparerEqKey(1))!.Val);

        using (var context = new ComparerContext<ComparerEqKey>(root, v => new ComparerEqKey(v), k => k.V))
        {
            _ = context.Set<KeyComparerRow<ComparerEqKey>>().AsNoTracking().ToList();
            Assert.Equal("v", context.Find<KeyComparerRow<ComparerEqKey>>(new ComparerEqKey(1))!.Val);
        }
    }

    [Fact]
    public void AKeyTypeWithoutEqualsStopsWithAnErrorThatNamesTheTypeAndSaysEquals()
    {
        var root = NewDirectory();
        using (var context = new ComparerContext<ComparerNoEqKey>(root, v => new ComparerNoEqKey(v), k => k.V))
        {
            context.Add(new KeyComparerRow<ComparerNoEqKey> { Key = new ComparerNoEqKey(1), Val = "v" });
            context.SaveChanges();
        }

        using var find = new ComparerContext<ComparerNoEqKey>(root, v => new ComparerNoEqKey(v), k => k.V);
        var error = Assert.Throws<NotSupportedException>(() => find.Find<KeyComparerRow<ComparerNoEqKey>>(new ComparerNoEqKey(1)));
        Assert.Contains(nameof(ComparerNoEqKey), error.Message, StringComparison.Ordinal);
        Assert.Contains("Equals", error.Message, StringComparison.Ordinal);
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-keycomparer-tests", Guid.NewGuid().ToString("N"));

    private sealed class ComparerContext<K>(string root, Func<int, K> make, Func<K, int> toInt) : DbContext
        where K : class
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(root, store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<KeyComparerRow<K>>().HasKey(x => x.Key);
            modelBuilder.Entity<KeyComparerRow<K>>().Property(x => x.Key).ValueGeneratedNever()
                .HasConversion(k => toInt(k), i => make(i))
                // A converter isn't applied yet, and has to be allowed on the property.
                .HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
        }
    }
}

public sealed class ComparerEqKey(int v) : IEquatable<ComparerEqKey>
{
    public int V { get; } = v;

    public bool Equals(ComparerEqKey? other) => other is not null && V == other.V;

    public override bool Equals(object? obj) => Equals(obj as ComparerEqKey);

    public override int GetHashCode() => V;
}

public sealed class ComparerNoEqKey(int v)
{
    public int V { get; } = v;
}

public sealed class KeyComparerRow<K>
{
    public K Key { get; set; } = default!;

    public string Val { get; set; } = "";
}
