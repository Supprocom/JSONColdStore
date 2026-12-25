using System.Security.Cryptography;
using System.Text;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>An encrypted store's record file names don't show the keys.</summary>
public sealed class JsonColdStoreSealedStoreTests
{
    private const string Readable = "alice-wonder";
    private const string Upper = "Bob.Builder@Example";
    private const string Lower = "bob.builder@example";
    // Fits a file name made of the key, not a sealed one.
    private static readonly string Long = "long-" + new string('z', 175);
    private static readonly string[] Keys = [Readable, Upper, Lower, Long];
    private static readonly string First = "first-" + new string('a', 84);
    private static readonly string Second = "second-" + new string('b', 83);

    private sealed class Killed : Exception;

    [Fact]
    public async Task RecordsAreFoundListedChangedAndDeleted()
    {
        using var key = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key);
        AssertNoKeyInAPath(directory);

        await using (var context = new Store(directory, key))
        {
            foreach (var id in Keys)
                Assert.Equal(id, (await context.People.FindAsync(id))!.Id);
            Assert.NotNull(await context.Pairs.FindAsync(First, Second));
            Assert.Equal(Keys.Order(StringComparer.Ordinal), (await ReadKeysAsync(context)));
        }

        await using (var context = new Store(directory, key))
        {
            (await context.People.FindAsync(Long))!.Name = "changed";
            context.People.Remove((await context.People.FindAsync(Upper))!);
            await context.SaveChangesAsync();
        }

        await using (var context = new Store(directory, key))
        {
            Assert.Equal("changed", (await context.People.FindAsync(Long))!.Name);
            Assert.Null(await context.People.FindAsync(Upper));
            Assert.NotNull(await context.People.FindAsync(Lower));
        }

        Assert.Equal(3, Records(directory, typeof(Person)).Length);
        AssertNoKeyInAPath(directory);
    }

    [Fact]
    public async Task APlainStoreKeepsItsNames()
    {
        var directory = NewDirectory();
        await SaveAsync(directory, key: null);

        Assert.Contains(Records(directory, typeof(Person)), file => Path.GetFileNameWithoutExtension(file) == Readable);
    }

    [Fact]
    public async Task AnIntegrityKeyAloneKeepsTheNames()
    {
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = NewDirectory();
        await SaveAsync(directory, key: null, integrity);

        Assert.Contains(Records(directory, typeof(Person)), file => Path.GetFileNameWithoutExtension(file) == Readable);
    }

    [Fact]
    public async Task TwoStoresWithOneKeyHaveDifferentNames()
    {
        using var key = NewKey();
        var one = NewDirectory();
        var other = NewDirectory();
        await SaveAsync(one, key);
        await SaveAsync(other, key);

        Assert.Empty(Records(one, typeof(Person)).Select(Path.GetFileName)
            .Intersect(Records(other, typeof(Person)).Select(Path.GetFileName)));
    }

    [Fact]
    public async Task AnotherKeyReadsNothing()
    {
        using var key = NewKey();
        using var other = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key);

        await using var context = new Store(directory, other);

        await Assert.ThrowsAnyAsync<Exception>(() => context.People.FindAsync(Readable).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => context.People.ToListAsync());
    }

    [Fact]
    public async Task AConversionRenamesRecordsQuarantinedFilesAndSnapshots()
    {
        using var key = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key: null);
        await using (var context = new Store(directory, key: null))
            await context.Database.CreateJsonColdStoreSnapshotAsync();
        var folder = JsonColdStoreNameEncoder.EncodePathSegment(typeof(Person).FullName!);
        var quarantine = Path.Combine(directory, "_quarantine", "kept", folder);
        Directory.CreateDirectory(quarantine);
        var kept = "202601010000000000000-0123456789abcdef0123456789abcdef";
        await File.WriteAllTextAsync(Path.Combine(quarantine, $"{kept}-{Readable}.json"), "{}");

        await using (var context = new Store(directory, key))
        {
            context.People.Add(new Person { Id = "carol-danvers" });
            await context.SaveChangesAsync();
            await context.Database.CreateJsonColdStoreSnapshotAsync();
        }

        AssertNoKeyInAPath(directory);
        Assert.Single(Directory.GetFiles(quarantine));
        await using (var context = new Store(directory, key))
        {
            foreach (var id in Keys)
                Assert.NotNull(await context.People.FindAsync(id));
            Assert.NotNull(await context.Pairs.FindAsync(First, Second));
        }
    }

    [Fact]
    public async Task ARepairQuarantinesUnderTheSealedName()
    {
        using var key = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key);
        var file = Records(directory, typeof(Person)).Order(StringComparer.Ordinal).First();
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file, bytes);

        await using (var context = new Store(directory, key))
            Assert.Equal(1, (await context.Database.RepairJsonColdStoreAsync()).QuarantinedRecords);

        AssertNoKeyInAPath(directory);
    }

    [Fact]
    public async Task AKillAfterAnyStepOfTheConversionLeavesEveryRecordOnce()
    {
        using var key = NewKey();
        var steps = 0;
        var counted = NewDirectory();
        await SaveAsync(counted, key: null);
        await ConvertAsync(counted, key, _ => steps++);
        Assert.True(steps > Keys.Length);

        for (var stop = 1; stop <= steps; stop++)
        {
            var directory = NewDirectory();
            await SaveAsync(directory, key: null);
            var calls = 0;
            await Assert.ThrowsAsync<Killed>(() => ConvertAsync(directory, key, _ =>
            {
                if (++calls == stop)
                    throw new Killed();
            }));

            await ConvertAsync(directory, key, _ => { });

            await using var context = new Store(directory, key);
            foreach (var id in Keys)
                Assert.NotNull(await context.People.FindAsync(id));
            Assert.NotNull(await context.Pairs.FindAsync(First, Second));
            Assert.Equal(Keys.Order(StringComparer.Ordinal), await ReadKeysAsync(context));
            Assert.Equal(Keys.Length, Records(directory, typeof(Person)).Length);
            AssertNoKeyInAPath(directory);
        }
    }

    [Fact]
    public async Task ARepairNamesLongKeysFromTheirRecordsWhenTheHashListIsLost()
    {
        using var key = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key);
        File.Delete(HashList(directory, typeof(Person)));
        File.Delete(HashList(directory, typeof(Pair)));

        await using (var context = new Store(directory, key))
            await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        await using var after = new Store(directory, key);
        Assert.NotNull(await after.People.FindAsync(Long));
        Assert.NotNull(await after.Pairs.FindAsync(First, Second));
        Assert.Equal(Keys.Order(StringComparer.Ordinal), await ReadKeysAsync(after));
    }

    [Fact]
    public async Task ARepairRefusesALongNameOfATypeThatIsNotInTheModel()
    {
        using var key = NewKey();
        var directory = NewDirectory();
        await SaveAsync(directory, key);
        File.Delete(HashList(directory, typeof(Pair)));
        var file = Records(directory, typeof(Pair)).Single();
        var before = Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        await using var context = new PeopleOnly(directory, key);
        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true));

        Assert.Contains(Path.GetFileName(file), exception.Message);
        Assert.Equal(before, Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal));
    }

    private static JsonColdStoreEncryptionKey NewKey() =>
        JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "sealed", Guid.NewGuid().ToString("N"));

    private static async Task SaveAsync(
        string directory,
        JsonColdStoreEncryptionKey? key,
        JsonColdStoreIntegrityKey? integrity = null)
    {
        await using var context = new Store(directory, key, integrity);
        foreach (var id in Keys)
            context.People.Add(new Person { Id = id });
        context.Pairs.Add(new Pair { First = First, Second = Second });
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadKeysAsync(Store context) =>
        [.. (await context.People.AsNoTracking().ToListAsync()).Select(person => person.Id).Order(StringComparer.Ordinal)];

    // One file per batch, so that there is a step between every two files.
    private static async Task ConvertAsync(string directory, JsonColdStoreEncryptionKey key, Action<string> afterStep)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory);
        builder.UseFsyncOnWrite(false).UseEncryptionKey(key);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            builder.Build(),
            acquireWriterLock: true,
            default,
            new JsonColdStoreEncryptionConversionSettings { BatchFiles = 1, AfterStep = afterStep });
    }

    private static string[] Records(string directory, Type type) =>
        Directory.GetFiles(Path.Combine(
            directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(type.FullName!),
            "records"));

    private static string HashList(string directory, Type type) =>
        Path.Combine(directory, "entities", JsonColdStoreNameEncoder.EncodePathSegment(type.FullName!), "hashes.json");

    // No key as text, in base64 or in base32, anywhere in a path below the store's folder.
    private static void AssertNoKeyInAPath(string directory)
    {
        var forms = Keys.Append(First).Append(Second).Append("carol-danvers")
            .SelectMany(id =>
            {
                var bytes = Encoding.UTF8.GetBytes(id);
                // A long form counts by its start: a name may have been cut.
                var base64 = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return new[] { id, base64, Base32(bytes) };
            })
            .Select(form => form.Length > 24 ? form[..24] : form)
            .ToArray();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, path);
            Assert.DoesNotContain(forms, form => relative.Contains(form, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string Base32(byte[] bytes)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var text = new StringBuilder();
        for (var bit = 0; bit < bytes.Length * 8; bit += 5)
        {
            var value = 0;
            for (var i = bit; i < bit + 5; i++)
                value = (value << 1) | (i < bytes.Length * 8 ? (bytes[i / 8] >> (7 - i % 8)) & 1 : 0);
            text.Append(alphabet[value]);
        }

        return text.ToString();
    }

    public sealed class Person
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }

    public sealed class Pair
    {
        public string First { get; set; } = "";

        public string Second { get; set; } = "";
    }

    private class PeopleOnly(
        string directory,
        JsonColdStoreEncryptionKey? key,
        JsonColdStoreIntegrityKey? integrity = null) : DbContext
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                // These tests read whole sets.
                builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    builder.UseEncryptionKey(key);
                if (integrity is not null)
                    builder.UseIntegrityKey(integrity);
            });
    }

    private sealed class Store(
        string directory,
        JsonColdStoreEncryptionKey? key,
        JsonColdStoreIntegrityKey? integrity = null) : PeopleOnly(directory, key, integrity)
    {
        public DbSet<Pair> Pairs => Set<Pair>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Pair>().HasKey(pair => new { pair.First, pair.Second });
    }
}
