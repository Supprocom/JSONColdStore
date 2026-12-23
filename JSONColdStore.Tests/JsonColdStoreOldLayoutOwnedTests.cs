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

    private async Task ImportAsync()
    {
        var folder = Path.Combine(_directory, nameof(Person));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "1.json"),
            """{"id":1,"home":{"city":"Split"},"lines":[{"text":"a"},{"text":"b"}]}""");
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
