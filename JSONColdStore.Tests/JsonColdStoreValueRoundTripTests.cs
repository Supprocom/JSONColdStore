using System.Numerics;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public readonly struct RtGetOnly
{
    public RtGetOnly(int v) { V = v; }

    public int V { get; }
}

public struct RtFields
{
    public int V;
}

public struct RtReadable
{
    public int V { get; set; }
}

public class RtBase
{
    public int X { get; set; }
}

public class RtDerived : RtBase
{
    public int Y { get; set; }
}

public class RtHolder<T>
{
    public int Id { get; set; }

    public T P { get; set; } = default!;

    public string Other { get; set; } = "o";
}

public class RtText
{
    public string Id { get; set; } = "";

    public string Text { get; set; } = "";
}

public sealed class RtDb<T>(DbContextOptions options) : DbContext(options) where T : class
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<T>();
        if (typeof(T).GetProperty("Id")?.PropertyType == typeof(int))
            modelBuilder.Entity<T>().Property("Id").ValueGeneratedNever();
    }
}

public sealed class JsonColdStoreValueRoundTripTests
{
    private static (DbContextOptions Options, string Directory) Store()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-rt-" + Guid.NewGuid().ToString("N"));
        return (
            new DbContextOptionsBuilder()
                .UseJsonColdStoreDatabase(directory, s => s.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
                .Options,
            directory);
    }

    private static async Task AssertRefused<T>(T value, string propertyName) where T : notnull
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<T>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<T> { Id = 1, P = value });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
            Assert.Contains("'P'", ex.Message);
            Assert.Contains(typeof(T).FullName!, ex.Message);
        }

        await using var read = new RtDb<RtHolder<T>>(options);
        Assert.Empty(read.Set<RtHolder<T>>().AsNoTracking().ToList());
        Assert.Empty(Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories));
        _ = propertyName;
    }

    [Fact(Skip = "The comparison of values is step 2")] public Task ABigIntegerIsRefusedAtSave() => AssertRefused(new BigInteger(12345678901234567L) * 1000, "P");

    [Fact(Skip = "The comparison of values is step 2")] public Task AStructWithOnlyAGetOnlyPropertyIsRefusedAtSave() => AssertRefused(new RtGetOnly(7), "P");

    [Fact(Skip = "The comparison of values is step 2")] public Task AStructWithFieldsIsRefusedAtSave() => AssertRefused(new RtFields { V = 7 }, "P");

    [Fact(Skip = "The comparison of values is step 2")] public Task ADerivedValueInABaseTypedPropertyIsRefusedAtSave() => AssertRefused<RtBase>(new RtDerived { X = 1, Y = 2 }, "P");

    [Fact]
    public async Task AValueThatReadsBackEqualIsStored()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtReadable>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtReadable> { Id = 1, P = new RtReadable { V = 7 } });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtReadable>>(options);
        Assert.Equal(7, read.Set<RtHolder<RtReadable>>().AsNoTracking().Single().P.V);
    }

    [Fact]
    public async Task ADefaultValueOfATypeThatCannotComeBackIsStoredBecauseNothingIsLost()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtHolder<RtGetOnly>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtGetOnly> { Id = 1 });
            await context.SaveChangesAsync();
        }

        await using var read = new RtDb<RtHolder<RtGetOnly>>(options);
        Assert.Equal(0, read.Set<RtHolder<RtGetOnly>>().AsNoTracking().Single().P.V);
    }

    [Fact(Skip = "The comparison of values is step 2")]
    public async Task AFileWhoseValueWouldNotComeBackIsNotReadAndTheFileIsNotOverwritten()
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<RtGetOnly>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<RtGetOnly> { Id = 1 });
            await context.SaveChangesAsync();
        }

        // An old store: the file holds {"V":7}, which a get-only struct cannot be read back from.
        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file).Replace("\"V\": 0", "\"V\": 7", StringComparison.Ordinal);
        Assert.Contains("\"V\": 7", text);
        File.WriteAllText(file, text);

        await using (var context = new RtDb<RtHolder<RtGetOnly>>(options))
        {
            var ex = Assert.Throws<InvalidDataException>(() => context.Set<RtHolder<RtGetOnly>>().ToList());
            Assert.Contains("'P'", ex.Message);
            Assert.Contains("Nothing was changed", ex.Message);
        }

        Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public async Task AStringWithHalfOfATwoPartCharacterIsRefusedAsAValueAndAsAKey()
    {
        var (options, _) = Store();
        await using (var context = new RtDb<RtText>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtText { Id = "a", Text = "a\uD800b" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using (var context = new RtDb<RtText>(options))
        {
            context.Add(new RtText { Id = "a\uD800", Text = "t" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("Nothing was saved", ex.Message);
        }

        await using var read = new RtDb<RtText>(options);
        Assert.Empty(read.Set<RtText>().AsNoTracking().ToList());
    }

    [Fact]
    public async Task AFileWithoutAPropertyKeepsWhatTheClassGivesIt()
    {
        var (options, directory) = Store();
        await using (var context = new RtDb<RtHolder<int>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new RtHolder<int> { Id = 1, P = 5, Other = "x" });
            await context.SaveChangesAsync();
        }

        var file = Directory.EnumerateFiles(directory, "1.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Other\": \"x\",", "", StringComparison.Ordinal));

        await using var read = new RtDb<RtHolder<int>>(options);
        var row = read.Set<RtHolder<int>>().AsNoTracking().Single();
        Assert.Equal(5, row.P);
        Assert.Equal("o", row.Other);
    }
}
