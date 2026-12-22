using Microsoft.EntityFrameworkCore;
using static JSONColdStore.Tests.JsonColdStoreInheritanceTests;

namespace JSONColdStore.Tests;

// OfType, `is` and casts over a hierarchy answer what EF Core's InMemory provider answers, except where that is not
// what the expression means in .NET.
public sealed class JsonColdStoreHierarchyQueryTests
{
    private static readonly (string Name, Func<ZooContext, IEnumerable<object?>> Query)[] Cases =
    [
        ("OfType", z => z.Animals.OfType<Cat>().ToList().Select(a => a.Id)),
        ("OfType with types below", z => z.Animals.OfType<Dog>().OrderBy(a => a.Id).ToList().Select(a => a.Id + a.GetType().Name)),
        ("Where before OfType", z => z.Animals.Where(a => a.Name != "rex").OfType<Dog>().ToList().Select(a => a.Id)),
        ("Where after OfType", z => z.Animals.OfType<Dog>().Where(d => d.Barks > 1).ToList().Select(a => a.Id)),
        ("OrderBy before OfType", z => z.Animals.OrderByDescending(a => a.Name).OfType<Dog>().ToList().Select(a => a.Id)),
        ("OfType to the queried type", z => z.Animals.OfType<Animal>().OrderBy(a => a.Id).ToList().Select(a => a.Id)),
        ("OfType count", z => [z.Animals.OfType<Puppy>().Count()]),
        ("OfType single", z => [z.Animals.OfType<Cat>().Single(c => c.Lives == 9).Id]),
        ("OfType select", z => z.Animals.OfType<Dog>().OrderBy(d => d.Id).Select(d => d.Barks).ToList().Cast<object?>()),
        ("is", z => z.Animals.Where(a => a is Cat).ToList().Select(a => a.Id)),
        ("is not", z => z.Animals.Where(a => !(a is Dog)).ToList().Select(a => a.Id)),
        ("is and cast", z => z.Animals.Where(a => a is Dog && ((Dog)a).Barks > 1).ToList().Select(a => a.Id)),
        ("cast, greater", z => z.Animals.Where(a => ((Dog)a).Barks > 1).ToList().Select(a => a.Id)),
        ("cast, less", z => z.Animals.Where(a => ((Dog)a).Barks < 5).OrderBy(a => a.Id).ToList().Select(a => a.Id)),
        ("cast, not equal", z => z.Animals.Where(a => ((Cat)a).Lives != 9).OrderBy(a => a.Id).ToList().Select(a => a.Id)),
        ("as, member", z => z.Animals.Where(a => (a as Cat)!.Lives == 9).ToList().Select(a => a.Id)),
        ("as, not null", z => z.Animals.Where(a => (a as Dog) != null).OrderBy(a => a.Id).ToList().Select(a => a.Id)),
        ("cast, text of a derived type", z => z.Animals.Where(a => ((Puppy)a).Toy == "ball").ToList().Select(a => a.Id)),
        ("cast, missing text", z => z.Animals.Where(a => ((Puppy)a).Toy == null).OrderBy(a => a.Id).ToList().Select(a => a.Id)),
        ("cast, base member", z => z.Animals.Where(a => ((Cat)a).Name == "rex").ToList().Select(a => a.Id)),
        ("order by cast", z => z.Animals.OrderBy(a => ((Dog)a).Barks).ThenBy(a => a.Id).ToList().Select(a => a.Id)),
        ("select conditional", z => z.Animals.OrderBy(a => a.Id).Select(a => a is Cat ? ((Cat)a).Lives : 0).ToList().Cast<object?>()),
        ("select nullable cast", z => z.Animals.OrderBy(a => a.Id).Select(a => new { a.Id, Lives = (int?)((Cat)a).Lives }).ToList()),
        ("select base member through cast", z => z.Animals.OrderBy(a => a.Id).Select(a => ((Cat)a).Name).ToList()),
        ("include, is", z => z.Owners.Include(o => o.Pet).Where(o => o.Pet is Dog).ToList().Select(o => o.Id)),
        ("include, cast", z => z.Owners.Include(o => o.Pet).Where(o => ((Dog)o.Pet!).Barks > 0).ToList().Select(o => o.Id)),
        ("include, order by cast", z => z.Owners.Include(o => o.Pet).OrderBy(o => ((Cat)o.Pet!).Lives).ThenBy(o => o.Id).ToList().Select(o => o.Id)),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCaseAnswersAsInMemoryDoes(bool encrypted)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "hierarchy-" + Guid.NewGuid().ToString("N"));
        Action<JsonColdStoreOptionsBuilder> configure = options =>
        {
            options.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
            if (encrypted)
                options.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32]));
        };
        Seed(new ZooContext(directory, configure));
        Seed(new InMemoryZooContext(directory, configure));

        var expected = new List<string>();
        var actual = new List<string>();
        foreach (var (name, query) in Cases)
        {
            using var reference = new InMemoryZooContext(directory, configure);
            expected.Add(name + ": " + string.Join(",", query(reference)));
            using var store = new ZooContext(directory, configure);
            try
            {
                actual.Add(name + ": " + string.Join(",", query(store)));
            }
            catch (Exception exception)
            {
                actual.Add(name + ": " + exception.GetType().Name + " " + exception.Message);
            }
        }

        // InMemory answers "as, not null" with every animal; only the two dogs are a Dog.
        expected[expected.FindIndex(line => line.StartsWith("as, not null:", StringComparison.Ordinal))] = "as, not null: d,p";

        Assert.Equal(expected, actual);
    }

    private static void Seed(ZooContext context)
    {
        using (context)
        {
            context.Database.EnsureCreated();
            context.AddRange(
                new Dog { Id = "d", Name = "rex", Barks = 3 },
                new Cat { Id = "c", Name = "tom", Lives = 9 },
                new Puppy { Id = "p", Name = "bit", Barks = 1, Toy = "ball" },
                new Animal { Id = "a", Name = "any" },
                new Owner { Id = "o1", PetId = "p" },
                new Owner { Id = "o2", PetId = "c" });
            context.SaveChanges();
        }
    }

    private sealed class InMemoryZooContext(string directory, Action<JsonColdStoreOptionsBuilder> configure)
        : ZooContext(directory, configure)
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseInMemoryDatabase(Directory);
    }
}
