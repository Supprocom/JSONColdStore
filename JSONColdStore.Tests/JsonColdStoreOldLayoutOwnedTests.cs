using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A record of the old layout holds its owned objects inside itself.
public sealed class JsonColdStoreOldLayoutOwnedTests : IDisposable
{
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

    private sealed class Db(string directory) : DbContext
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Person>().Property(person => person.Id).ValueGeneratedNever();
            model.Entity<Person>().OwnsOne(person => person.Home);
            model.Entity<Person>().OwnsMany(person => person.Lines);
        }
    }

    private const string OldRecord = """{"id":1,"name":"Ana","home":{"city":"Split"},"lines":[{"text":"a"},{"text":"b"}]}""";

    private string OldFile => Path.Combine(_directory, nameof(Person), "1.json");

    private async Task WriteOldAsync(string record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OldFile)!);
        await File.WriteAllTextAsync(OldFile, record);
    }

    private async Task ImportAsync()
    {
        await WriteOldAsync(OldRecord);
        await using var context = new Db(_directory);
        await context.Database.EnsureCreatedAsync();
    }

    private static string Show(Person person) =>
        $"{person.Home?.City}|{string.Join(",", person.Lines.Select(line => line.Text).Order())}";

    [Fact]
    public async Task TheImportKeepsOwnedObjects()
    {
        await ImportAsync();

        await using var context = new Db(_directory);
        Assert.Equal("Split|a,b", Show(await context.People.SingleAsync()));
        Assert.Equal(4, (await context.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    // The two lines have one Id, so the import stops after it has written the owner and the first line.
    [Fact]
    public async Task AStoppedImportLeavesTheOwnerToBeImportedAgain()
    {
        await WriteOldAsync("""{"id":1,"home":{"city":"Split"},"lines":[{"id":7,"text":"a"},{"id":7,"text":"b"}]}""");
        await using (var context = new Db(_directory))
            await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.EnsureCreatedAsync());
        Assert.True(File.Exists(OldFile));

        await WriteOldAsync(OldRecord);
        await using (var context = new Db(_directory))
            await context.Database.EnsureCreatedAsync();

        await using var read = new Db(_directory);
        Assert.Equal("Split|a,b", Show(await read.People.SingleAsync()));
    }

    // Read before any import, the record comes without its owned objects. The save must not lose them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveOfAnOwnerReadBeforeTheImportKeepsTheOwnedObjects(bool inTransaction)
    {
        await WriteOldAsync(OldRecord);

        await using (var context = new Db(_directory))
        {
            var person = await context.People.SingleAsync();
            await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;
            person.Name = "Iva";
            await context.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();
        }

        await using var read = new Db(_directory);
        var saved = await read.People.SingleAsync();
        Assert.Equal("Iva", saved.Name);
        Assert.Equal("Split|a,b", Show(saved));
    }

    [Fact]
    public async Task ImportedOwnedObjectsCanBeChanged()
    {
        await ImportAsync();

        await using (var context = new Db(_directory))
        {
            var person = await context.People.SingleAsync();
            person.Home!.City = "Zadar";
            person.Lines.Remove(person.Lines.Single(line => line.Text == "a"));
            person.Lines.Add(new Line { Text = "c" });
            await context.SaveChangesAsync();
        }

        await using var read = new Db(_directory);
        Assert.Equal("Zadar|b,c", Show(await read.People.SingleAsync()));
        Assert.Equal(4, (await read.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }
}
