using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A record of the old layout holds its owned objects inside itself. They are kept by every step that removes its file.
public sealed class JsonColdStoreOldLayoutOwnedTests : IDisposable
{
    private const string OldRecord =
        """{"id":1,"name":"Ana","home":{"city":"Split"},"lines":[{"text":"a"},{"text":"b"}]}""";

    private readonly string _directory = Directory.CreateTempSubdirectory("jcs-old-owned-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public class Address
    {
        public string City { get; set; } = "";
    }

    public class Line
    {
        public string Text { get; set; } = "";
    }

    public class Person
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public Address? Home { get; set; }

        public List<Line> Lines { get; set; } = [];
    }

    private sealed class Db(string directory, bool encrypted) : DbContext
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (encrypted)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
            });

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Person>().Property(person => person.Id).ValueGeneratedNever();
            model.Entity<Person>().OwnsOne(person => person.Home);
            model.Entity<Person>().OwnsMany(person => person.Lines);
        }
    }

    private string OldFile => Path.Combine(_directory, nameof(Person), "1.json");

    private async Task WriteOldAsync(string record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OldFile)!);
        await File.WriteAllTextAsync(OldFile, record);
    }

    // The record files of the old layout; an encrypted store renames them.
    private string[] OldFiles() =>
        Directory.Exists(Path.GetDirectoryName(OldFile))
            ? Directory.GetFiles(Path.GetDirectoryName(OldFile)!, "*.json")
                .Where(file => !Path.GetFileName(file).StartsWith('_'))
                .ToArray()
            : [];

    private async Task ImportAsync(bool encrypted)
    {
        await using var context = new Db(_directory, encrypted);
        await context.Database.EnsureCreatedAsync();
    }

    private static string Show(Person person) =>
        $"{person.Name}|{person.Home?.City}|{string.Join(",", person.Lines.Select(line => line.Text).Order())}";

    private async Task AssertStoredAsync(bool encrypted, string expected, int records)
    {
        Assert.Empty(OldFiles());
        await using var context = new Db(_directory, encrypted);
        Assert.Equal(expected, Show(await context.People.SingleAsync()));
        Assert.Equal(records, (await context.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheImportKeepsOwnedObjects(bool encrypted)
    {
        await WriteOldAsync(OldRecord);

        await ImportAsync(encrypted);

        await AssertStoredAsync(encrypted, "Ana|Split|a,b", records: 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedOwnedObjectsCanBeChanged(bool encrypted)
    {
        await WriteOldAsync(OldRecord);
        await ImportAsync(encrypted);

        await using (var context = new Db(_directory, encrypted))
        {
            var person = await context.People.SingleAsync();
            person.Home!.City = "Zadar";
            person.Lines.Remove(person.Lines.Single(line => line.Text == "a"));
            person.Lines.Add(new Line { Text = "c" });
            await context.SaveChangesAsync();
        }

        await AssertStoredAsync(encrypted, "Ana|Zadar|b,c", records: 4);
    }

    // As a killed import of an earlier version, or a save it left unfinished, leaves it: the owner has its record,
    // the old file is still there. The owned object the store has stays, the ones it lacks come from the file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheImportKeepsOwnedObjectsOfAnOwnerThatHasItsOwnRecord(bool encrypted)
    {
        await using (var context = new Db(_directory, encrypted))
        {
            context.Add(new Person { Id = 1, Name = "Iva", Home = new Address { City = "Zadar" } });
            await context.SaveChangesAsync();
        }

        // A file added by hand to a store with a key is refused. An earlier version wrote its files in the first format.
        if (encrypted)
        {
            var options = new JsonColdStoreOptionsBuilder(_directory)
                .UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()))
                .Build();
            await JsonColdStoreBoundFilesTests.RewriteInTheFirstFormatAsync(_directory, options, storeFileEncrypted: true);
        }

        await WriteOldAsync(OldRecord);
        await ImportAsync(encrypted);

        await AssertStoredAsync(encrypted, "Iva|Zadar|a,b", records: 4);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnUpdateOverAnOldRecordKeepsTheOwnedObjects(bool encrypted, bool inTransaction)
    {
        await WriteOldAsync(OldRecord);

        await using (var context = new Db(_directory, encrypted))
        {
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            context.Update(new Person { Id = 1, Name = "Iva" });
            await context.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();
        }

        await AssertStoredAsync(encrypted, "Iva|Split|a,b", records: 4);
    }

    // Read before any import, the record comes without its owned objects. The save must not lose them.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ASaveOfAnOwnerReadBeforeTheImportKeepsTheOwnedObjects(bool encrypted, bool inTransaction)
    {
        await WriteOldAsync(OldRecord);

        await using (var context = new Db(_directory, encrypted))
        {
            var person = await context.People.SingleAsync();
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            person.Name = "Iva";
            await context.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();
        }

        await AssertStoredAsync(encrypted, "Iva|Split|a,b", records: 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteUpdateOverAnOldRecordKeepsTheOwnedObjects(bool encrypted)
    {
        await WriteOldAsync(OldRecord);

        await using (var context = new Db(_directory, encrypted))
            await context.People.Where(person => person.Id == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(person => person.Name, "Iva"));

        await AssertStoredAsync(encrypted, "Iva|Split|a,b", records: 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingAnOwnerOfAnOldRecordRemovesItsOwnedObjects(bool encrypted)
    {
        await WriteOldAsync(OldRecord);

        await using (var context = new Db(_directory, encrypted))
        {
            context.Remove(await context.People.SingleAsync());
            await context.SaveChangesAsync();
        }

        Assert.Empty(OldFiles());
        await using var read = new Db(_directory, encrypted);
        Assert.Empty(await read.People.ToListAsync());
        Assert.Equal(0, (await read.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    // The two lines have one Id, so the import stops after it has written the owner and the first line.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoppedImportLeavesTheOwnerToBeImportedAgain(bool encrypted)
    {
        await WriteOldAsync("""{"id":1,"home":{"city":"Split"},"lines":[{"id":7,"text":"a"},{"id":7,"text":"b"}]}""");
        await using (var context = new Db(_directory, encrypted))
            await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.EnsureCreatedAsync());
        Assert.Single(OldFiles());
        // Neither the owner nor the first line was stored.
        await using (var context = new Db(_directory, encrypted))
            Assert.Equal(0, (await context.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);

        // A store with a key refuses a file changed by hand, so the file is mended only in the plain one.
        if (encrypted)
            return;

        await WriteOldAsync(OldRecord);
        await ImportAsync(encrypted);

        await AssertStoredAsync(encrypted, "Ana|Split|a,b", records: 4);
    }
}
