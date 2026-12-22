using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// HasData and UseSeeding scenarios. The same code runs in the tests and in a console program against the
// published 0.2.0 package (and against EF's InMemory provider, which is the reference for what is expected).
public sealed record SeedScenario(string Name, Func<Action<DbContextOptionsBuilder>, string> Run, string Expected);

public static class SeedScenarios
{
    public static IReadOnlyList<SeedScenario> All { get; } =
    [
        new("one entity type, two rows", OneType, "[321:Apple, 322:Orange] created=True again=False [321:Apple, 322:Orange]"),
        new("two entity types with a foreign key", TwoTypes, "authors=[1:Ann] books=[10:Ann:Dune, 11:Ann:Emma] again=2"),
        new("an owned type", Owned, "people=[1:Zed]"),
        new("an enum", Enums, "[1:Green, 2:Red]"),
        new("an explicit int key", IntKey, "[5:five, 7:seven]"),
        new("UseSeeding, EnsureCreated", SyncSeeding, "calls=[True, False] rows=[1:seeded-by-callback, 321:Apple]"),
        new("UseAsyncSeeding, EnsureCreatedAsync", AsyncSeeding, "calls=[True, False] rows=[1:seeded-by-callback, 321:Apple]"),
        new("UseSeeding and UseAsyncSeeding, EnsureCreatedAsync", BothSeeders, "async=[True] sync=[] rows=[321:Apple]"),
        new("only UseSeeding, EnsureCreatedAsync", OnlySyncSeederAsync, "throws InvalidOperationException naming both options"),
        new("only UseAsyncSeeding, EnsureCreated", OnlyAsyncSeederSync, "throws InvalidOperationException naming both options"),
        new("HasData, EnsureCreatedAsync", HasDataAsync, "[321:Apple, 322:Orange]"),
        new("EnsureCreated, then a second context on the same store", SecondContext, "[321:Apple, 322:Orange]"),
    ];

    private static T Build<T>(Action<DbContextOptionsBuilder> use, Func<DbContextOptions<T>, T> create, Action<DbContextOptionsBuilder>? more = null)
        where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        use(builder);
        more?.Invoke(builder);
        return create(builder.Options);
    }

    private static string Rows(IEnumerable<string> rows) => "[" + string.Join(", ", rows) + "]";

    private static string OneType(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<FruitDb>(use, o => new FruitDb(o));
        var created = db.Database.EnsureCreated();
        var rows = Rows(db.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species));
        using var again = Build<FruitDb>(use, o => new FruitDb(o));
        var createdAgain = again.Database.EnsureCreated();
        var rowsAgain = Rows(again.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species));
        return $"{rows} created={created} again={createdAgain} {rowsAgain}";
    }

    private static string TwoTypes(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<LibraryDb>(use, o => new LibraryDb(o));
        db.Database.EnsureCreated();
        var authors = Rows(db.Authors.AsEnumerable().Select(a => a.Id + ":" + a.Name));
        var books = Rows(db.Books.Include(b => b.Author).OrderBy(b => b.Id).AsEnumerable().Select(b => b.Id + ":" + b.Author!.Name + ":" + b.Title));
        using var again = Build<LibraryDb>(use, o => new LibraryDb(o));
        again.Database.EnsureCreated();
        return $"authors={authors} books={books} again={again.Books.Count()}";
    }

    private static string Owned(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<OwnedDb>(use, o => new OwnedDb(o));
        db.Database.EnsureCreated();
        return "people=" + Rows(db.People.ToList().Select(p => p.Id + ":" + p.Name));
    }

    private static string Enums(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<EnumDb>(use, o => new EnumDb(o));
        db.Database.EnsureCreated();
        return Rows(db.Paints.OrderBy(p => p.Id).AsEnumerable().Select(p => p.Id + ":" + p.Colour));
    }

    private static string IntKey(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<IntDb>(use, o => new IntDb(o));
        db.Database.EnsureCreated();
        return Rows(db.Things.OrderBy(t => t.Id).AsEnumerable().Select(t => t.Id + ":" + t.Name));
    }

    private static string SyncSeeding(Action<DbContextOptionsBuilder> use)
    {
        var calls = new List<bool>();
        Action<DbContextOptionsBuilder> more = b => b.UseSeeding((context, created) =>
        {
            calls.Add(created);
            var db = (FruitDb2)context;
            if (!db.Fruits.Any(f => f.Id == 1))
            {
                db.Fruits.Add(new Fruit { Id = 1, Species = "seeded-by-callback" });
                db.SaveChanges();
            }
        });
        using var db = Build<FruitDb2>(use, o => new FruitDb2(o), more);
        db.Database.EnsureCreated();
        using var again = Build<FruitDb2>(use, o => new FruitDb2(o), more);
        again.Database.EnsureCreated();
        return $"calls={Rows(calls.Select(c => c.ToString()))} rows={Rows(again.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species))}";
    }

    private static string AsyncSeeding(Action<DbContextOptionsBuilder> use)
    {
        var calls = new List<bool>();
        Action<DbContextOptionsBuilder> more = b => b.UseAsyncSeeding(async (context, created, token) =>
        {
            calls.Add(created);
            var db = (FruitDb2)context;
            if (!await db.Fruits.AnyAsync(f => f.Id == 1, token))
            {
                db.Fruits.Add(new Fruit { Id = 1, Species = "seeded-by-callback" });
                await db.SaveChangesAsync(token);
            }
        });
        using var db = Build<FruitDb2>(use, o => new FruitDb2(o), more);
        db.Database.EnsureCreatedAsync().GetAwaiter().GetResult();
        using var again = Build<FruitDb2>(use, o => new FruitDb2(o), more);
        again.Database.EnsureCreatedAsync().GetAwaiter().GetResult();
        return $"calls={Rows(calls.Select(c => c.ToString()))} rows={Rows(again.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species))}";
    }

    private static string BothSeeders(Action<DbContextOptionsBuilder> use)
    {
        var sync = new List<bool>();
        var asynchronous = new List<bool>();
        Action<DbContextOptionsBuilder> more = b => b
            .UseSeeding((_, created) => sync.Add(created))
            .UseAsyncSeeding((_, created, _) =>
            {
                asynchronous.Add(created);
                return Task.CompletedTask;
            });
        using var db = Build<FruitDb3>(use, o => new FruitDb3(o), more);
        db.Database.EnsureCreatedAsync().GetAwaiter().GetResult();
        return $"async={Rows(asynchronous.Select(c => c.ToString()))} sync={Rows(sync.Select(c => c.ToString()))} rows={Rows(db.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species))}";
    }

    private static string OnlySyncSeederAsync(Action<DbContextOptionsBuilder> use)
    {
        var calls = new List<bool>();
        using var db = Build<FruitDb4>(use, o => new FruitDb4(o), b => b.UseSeeding((_, created) => calls.Add(created)));
        try
        {
            db.Database.EnsureCreatedAsync().GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex)
        {
            return NamesBoth(ex);
        }

        return $"calls={Rows(calls.Select(c => c.ToString()))} rows={Rows(db.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species))}";
    }

    private static string OnlyAsyncSeederSync(Action<DbContextOptionsBuilder> use)
    {
        var calls = new List<bool>();
        using var db = Build<FruitDb5>(use, o => new FruitDb5(o), b => b.UseAsyncSeeding((_, created, _) =>
        {
            calls.Add(created);
            return Task.CompletedTask;
        }));
        try
        {
            db.Database.EnsureCreated();
        }
        catch (InvalidOperationException ex)
        {
            return NamesBoth(ex);
        }

        return $"calls={Rows(calls.Select(c => c.ToString()))} rows={Rows(db.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species))}";
    }

    private static string NamesBoth(InvalidOperationException ex) =>
        ex.Message.Contains("UseSeeding") && ex.Message.Contains("UseAsyncSeeding")
            ? "throws InvalidOperationException naming both options"
            : "throws InvalidOperationException: " + ex.Message;

    private static string HasDataAsync(Action<DbContextOptionsBuilder> use)
    {
        using var db = Build<FruitDb>(use, o => new FruitDb(o));
        db.Database.EnsureCreatedAsync().GetAwaiter().GetResult();
        return Rows(db.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species));
    }

    private static string SecondContext(Action<DbContextOptionsBuilder> use)
    {
        using (var first = Build<FruitDb>(use, o => new FruitDb(o)))
            first.Database.EnsureCreated();

        using var second = Build<FruitDb>(use, o => new FruitDb(o));
        return Rows(second.Fruits.OrderBy(s => s.Id).AsEnumerable().Select(s => s.Id + ":" + s.Species));
    }

    public sealed class Fruit
    {
        public int Id { get; set; }

        public string Species { get; set; } = string.Empty;
    }

    public sealed class FruitDb(DbContextOptions<FruitDb> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
            modelBuilder.Entity<Fruit>().HasData(new Fruit { Id = 321, Species = "Apple" }, new Fruit { Id = 322, Species = "Orange" });
        }
    }

    // Same table, one seed row, for the callback scenarios (the callback adds the other).
    public sealed class FruitDb2(DbContextOptions<FruitDb2> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
            modelBuilder.Entity<Fruit>().HasData(new Fruit { Id = 321, Species = "Apple" });
        }
    }

    public sealed class FruitDb3(DbContextOptions<FruitDb3> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
            modelBuilder.Entity<Fruit>().HasData(new Fruit { Id = 321, Species = "Apple" });
        }
    }

    public sealed class FruitDb4(DbContextOptions<FruitDb4> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
            modelBuilder.Entity<Fruit>().HasData(new Fruit { Id = 321, Species = "Apple" });
        }
    }

    public sealed class FruitDb5(DbContextOptions<FruitDb5> options) : DbContext(options)
    {
        public DbSet<Fruit> Fruits => Set<Fruit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Fruit>().Property(f => f.Id).ValueGeneratedNever();
            modelBuilder.Entity<Fruit>().HasData(new Fruit { Id = 321, Species = "Apple" });
        }
    }

    public sealed class Author
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public List<Book> Books { get; set; } = [];
    }

    public sealed class Book
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public int AuthorId { get; set; }

        public Author? Author { get; set; }
    }

    public sealed class LibraryDb(DbContextOptions<LibraryDb> options) : DbContext(options)
    {
        public DbSet<Author> Authors => Set<Author>();

        public DbSet<Book> Books => Set<Book>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Author>(a =>
            {
                a.Property(x => x.Id).ValueGeneratedNever();
                a.HasMany(x => x.Books).WithOne(b => b.Author).HasForeignKey(b => b.AuthorId);
                a.HasData(new Author { Id = 1, Name = "Ann" });
            });
            modelBuilder.Entity<Book>(b =>
            {
                b.Property(x => x.Id).ValueGeneratedNever();
                b.HasData(new Book { Id = 10, Title = "Dune", AuthorId = 1 }, new Book { Id = 11, Title = "Emma", AuthorId = 1 });
            });
        }
    }

    public sealed class Person
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public Address? Home { get; set; }
    }

    public sealed class Address
    {
        public string Street { get; set; } = string.Empty;

        public string City { get; set; } = string.Empty;
    }

    public sealed class OwnedDb(DbContextOptions<OwnedDb> options) : DbContext(options)
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Person>(p =>
            {
                p.Property(x => x.Id).ValueGeneratedNever();
                p.HasData(new Person { Id = 1, Name = "Zed" });
                p.OwnsOne(x => x.Home).HasData(new { PersonId = 1, Street = "Main 1", City = "Zagreb" });
            });
        }
    }

    public enum Colour
    {
        Red,
        Green,
    }

    public sealed class Paint
    {
        public int Id { get; set; }

        public Colour Colour { get; set; }
    }

    public sealed class EnumDb(DbContextOptions<EnumDb> options) : DbContext(options)
    {
        public DbSet<Paint> Paints => Set<Paint>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Paint>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Paint>().HasData(new Paint { Id = 1, Colour = Colour.Green }, new Paint { Id = 2, Colour = Colour.Red });
        }
    }

    public sealed class Thing
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public sealed class IntDb(DbContextOptions<IntDb> options) : DbContext(options)
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Thing>().HasKey(t => t.Id);
            modelBuilder.Entity<Thing>().Property(t => t.Id).ValueGeneratedNever();
            modelBuilder.Entity<Thing>().HasData(new Thing { Id = 5, Name = "five" }, new Thing { Id = 7, Name = "seven" });
        }
    }
}
