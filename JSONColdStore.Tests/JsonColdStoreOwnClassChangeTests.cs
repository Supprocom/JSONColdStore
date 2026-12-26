using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Changes inside objects of one's own, and required properties that are null, compared with EF Core's InMemory
// provider where it does the same.
public sealed class JsonColdStoreOwnClassChangeTests
{
    public sealed class Part
    {
        public string Name { get; set; } = "a";
        public List<int> Sizes { get; set; } = [1];
    }

    public sealed record Fixed(string Code, int Number);

    public sealed class Thing
    {
        public int Id { get; set; }
        public string Title { get; set; } = "t";
        public Part Main { get; set; } = new();
        public List<Part> Parts { get; set; } = [new Part()];
        public Part[] Spares { get; set; } = [new Part()];
        public Dictionary<string, Part> Named { get; set; } = new() { ["x"] = new Part() };
        public Fixed Mark { get; set; } = new("m", 1);
        public List<Fixed> Marks { get; set; } = [new Fixed("m", 1)];
    }

    private sealed class ThingContext(string? directory, string name) : DbContext
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.EnableSensitiveDataLogging();
            if (directory is null)
                options.UseInMemoryDatabase(name);
            else
                options.UseJsonColdStoreDatabase(directory, store =>
                {
                    store.UseFsyncOnWrite(false);
                    store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var thing = modelBuilder.Entity<Thing>();
            thing.Property(item => item.Id).ValueGeneratedNever();
            if (directory is not null)
                return;

            // InMemory can't build a model with objects of one's own, so it gets the plain members only.
            thing.Ignore(item => item.Main);
            thing.Ignore(item => item.Parts);
            thing.Ignore(item => item.Spares);
            thing.Ignore(item => item.Named);
            thing.Ignore(item => item.Mark);
            thing.Ignore(item => item.Marks);
        }
    }

    private static readonly Dictionary<string, Action<Thing>> Changes = new()
    {
        ["object"] = t => t.Main.Name = "b",
        ["list inside an object"] = t => t.Main.Sizes.Add(2),
        ["object in a list"] = t => t.Parts[0].Name = "b",
        ["object added to a list"] = t => t.Parts.Add(new Part()),
        ["object in an array"] = t => t.Spares[0].Sizes[0] = 9,
        ["object in a dictionary"] = t => t.Named["x"].Name = "b",
        ["record added to a list"] = t => t.Marks.Add(new Fixed("n", 2)),
        ["record replaced"] = t => t.Mark = new Fixed("n", 2),
    };

    public static TheoryData<string> ChangeNames() => new(Changes.Keys);

    private static string Dump(Thing thing) => System.Text.Json.JsonSerializer.Serialize(thing);

    private static string NewDirectory() => Directory.CreateTempSubdirectory("jsoncoldstore-own-class-").FullName;

    [Theory]
    [MemberData(nameof(ChangeNames))]
    public void AChangeInsideIsSaved(string change)
    {
        var directory = NewDirectory();
        try
        {
            using (var context = new ThingContext(directory, ""))
            {
                context.Things.Add(new Thing { Id = 1 });
                context.SaveChanges();
            }

            string changed;
            using (var context = new ThingContext(directory, ""))
            {
                var thing = context.Things.Single();
                Changes[change](thing);
                changed = Dump(thing);
                Assert.Equal(1, context.SaveChanges());
                Assert.Equal(0, context.SaveChanges());
            }

            using var reader = new ThingContext(directory, "");
            Assert.Equal(changed, Dump(reader.Things.Single()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AChangeAfterASaveOfANewEntityIsSeen()
    {
        var directory = NewDirectory();
        try
        {
            using var context = new ThingContext(directory, "");
            var thing = new Thing { Id = 1 };
            context.Things.Add(thing);
            context.SaveChanges();
            Assert.Equal(0, context.SaveChanges());

            thing.Parts[0].Name = "b";

            Assert.Equal(1, context.SaveChanges());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ATypeThatCannotChangeIsNotCopied()
    {
        var directory = NewDirectory();
        try
        {
            using var context = new ThingContext(directory, "");
            var thing = new Thing { Id = 1 };
            context.Things.Add(thing);
            context.SaveChanges();

            var entry = context.Entry(thing);
            Assert.Same(thing.Mark, entry.Property(value => value.Mark).OriginalValue);
            Assert.NotSame(thing.Main, entry.Property(value => value.Main).OriginalValue);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARequiredPropertyThatIsNullStopsTheSaveAsInMemoryDoes(bool update)
    {
        var directory = NewDirectory();
        var inMemory = Guid.NewGuid().ToString();
        try
        {
            foreach (var path in new[] { directory, null })
            {
                // InMemory takes a null on update; a database refuses it, and so does the store.
                if (update && path is null)
                    continue;

                if (update)
                {
                    using var first = new ThingContext(path, inMemory);
                    first.Things.Add(new Thing { Id = 7 });
                    first.SaveChanges();
                }

                using (var context = new ThingContext(path, inMemory))
                {
                    var thing = update ? context.Things.Single() : new Thing { Id = 7 };
                    thing.Title = null!;
                    if (!update)
                        context.Things.Add(thing);

                    var error = Record.Exception(() => context.SaveChanges()) as DbUpdateException;
                    Assert.True(error is not null, $"no refusal, store: {path is not null}, state: {context.Entry(thing).State}");

                    Assert.Contains("Title", error.Message, StringComparison.Ordinal);
                    Assert.Contains("Thing", error.Message, StringComparison.Ordinal);
                }

                using var reader = new ThingContext(path, inMemory);
                Assert.Equal(update ? "t" : null, reader.Things.SingleOrDefault()?.Title);
            }

            using var store = new ThingContext(directory, inMemory);
            var named = new Thing { Id = 8, Title = null! };
            store.Things.Add(named);
            Assert.Contains("Id: 8", Assert.Throws<DbUpdateException>(() => store.SaveChanges()).Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
