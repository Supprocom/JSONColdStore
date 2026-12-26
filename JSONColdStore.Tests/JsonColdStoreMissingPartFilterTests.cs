using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A member of an owned or complex object that a record does not have is null in a filter, as in EF Core.
public sealed class JsonColdStoreMissingPartFilterTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jcs-missing-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public class Address
    {
        public string City { get; set; } = "";
    }

    public class Person
    {
        public int Id { get; set; }

        public Address? Home { get; set; }

        public Address? Work { get; set; }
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
            model.Entity<Person>().OwnsOne(person => person.Home);
            model.Entity<Person>().ComplexProperty(person => person.Work).IsRequired(false);
        }
    }

    private async Task<Db> SeededAsync()
    {
        await using (var seed = new Db(_directory))
        {
            seed.Add(new Person { Id = 1, Home = new Address { City = "Split" }, Work = new Address { City = "Zadar" } });
            seed.Add(new Person { Id = 2 });
            await seed.SaveChangesAsync();
        }

        return new Db(_directory);
    }

    private static int[] Ids(IQueryable<Person> query) => query.AsEnumerable().Select(person => person.Id).Order().ToArray();

    [Fact]
    public async Task AnOwnedObjectThatIsMissingReadsAsNull()
    {
        await using var context = await SeededAsync();

        Assert.Equal([1], Ids(context.People.Where(person => person.Home!.City == "Split")));
        Assert.Equal([2], Ids(context.People.Where(person => person.Home!.City != "Split")));
        Assert.Equal([2], Ids(context.People.Where(person => person.Home!.City == null)));
        Assert.Equal([2, 1], context.People.OrderBy(person => person.Home!.City).AsEnumerable().Select(person => person.Id));
    }

    [Fact]
    public async Task AComplexObjectThatIsMissingReadsAsNull()
    {
        await using var context = await SeededAsync();

        Assert.Equal([1], Ids(context.People.Where(person => person.Work!.City == "Zadar")));
        Assert.Equal([2], Ids(context.People.Where(person => person.Work!.City != "Zadar")));
        Assert.Equal([2], Ids(context.People.Where(person => person.Work!.City == null)));
        Assert.Equal([2, 1], context.People.OrderBy(person => person.Work!.City).AsEnumerable().Select(person => person.Id));
    }
}
