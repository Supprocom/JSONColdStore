using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// The operators of a query work in the order they are written: what follows a Skip or a Take sees that page only.
// Every expected value is what EF Core's InMemory provider answers in the same test.
public sealed class JsonColdStorePageOrderTests
{
    public sealed class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Color { get; set; } = "";
        public int Score { get; set; }
        public bool Hidden { get; set; }
    }

    public sealed class Shelf
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public List<Book> Books { get; set; } = [];
    }

    public sealed class Book
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public int ShelfId { get; set; }
        public Shelf? Shelf { get; set; }
    }

    private sealed class Context(string? directory, string? inMemoryName) : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Book> Books => Set<Book>();

        public DbSet<Shelf> Shelves => Set<Shelf>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (directory is null)
                options.UseInMemoryDatabase(inMemoryName!);
            else
                options.UseJsonColdStoreDatabase(directory, store => store
                    .UseFsyncOnWrite(false)
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().HasIndex(item => item.Color);
            modelBuilder.Entity<Item>().HasQueryFilter(item => !item.Hidden);
            modelBuilder.Entity<Shelf>().Property(shelf => shelf.Id).ValueGeneratedNever();
            modelBuilder.Entity<Book>().Property(book => book.Id).ValueGeneratedNever();
            modelBuilder.Entity<Book>()
                .HasOne(book => book.Shelf)
                .WithMany(shelf => shelf.Books)
                .HasForeignKey(book => book.ShelfId);
        }
    }

    private static readonly Dictionary<string, Func<Context, object?>> Queries = new()
    {
        ["Where after Take"] = c => c.Items.OrderBy(i => i.Id).Take(4).Where(i => i.Color == "red").ToList(),
        ["Where after Skip"] = c => c.Items.OrderBy(i => i.Id).Skip(5).Where(i => i.Color == "red").ToList(),
        ["Where on both sides"] = c => c.Items.Where(i => i.Score > 10).OrderBy(i => i.Id).Skip(1).Take(4).Where(i => i.Color == "red").ToList(),
        ["Where on the index before, another after"] = c => c.Items.Where(i => i.Color == "red").OrderBy(i => i.Id).Take(2).Where(i => i.Score > 20).ToList(),
        ["OrderBy after Take"] = c => c.Items.OrderBy(i => i.Id).Take(4).OrderByDescending(i => i.Score).ToList(),
        ["OrderBy and ThenBy after Skip and Take"] = c => c.Items.OrderBy(i => i.Id).Skip(1).Take(6).OrderBy(i => i.Color).ThenByDescending(i => i.Name).ToList(),
        ["equal values keep the order of the page"] = c => c.Items.OrderByDescending(i => i.Id).Take(6).OrderBy(i => i.Color).ToList(),
        ["a page of a page"] = c => c.Items.OrderBy(i => i.Id).Take(6).OrderByDescending(i => i.Score).Skip(1).Take(2).ToList(),
        ["a page of a page, ordered again"] = c => c.Items.OrderBy(i => i.Id).Take(6).OrderByDescending(i => i.Score).Take(3).OrderBy(i => i.Name).ToList(),
        ["Skip after Take"] = c => c.Items.OrderBy(i => i.Id).Take(4).Skip(1).ToList(),
        ["Skip after Skip"] = c => c.Items.OrderBy(i => i.Id).Skip(1).Skip(2).ToList(),
        ["Take after Take"] = c => c.Items.OrderBy(i => i.Id).Take(5).Take(2).ToList(),
        ["a smaller Take before a larger"] = c => c.Items.OrderBy(i => i.Id).Take(2).Take(5).ToList(),
        ["Skip past the page"] = c => c.Items.OrderBy(i => i.Id).Take(2).Skip(5).ToList(),
        ["Take(0) and Where"] = c => c.Items.OrderBy(i => i.Id).Take(0).Where(i => i.Score > 0).ToList(),
        ["First with a condition on the page"] = c => c.Items.OrderBy(i => i.Id).Take(3).FirstOrDefault(i => i.Score == 5),
        ["First of a page ordered anew"] = c => c.Items.OrderBy(i => i.Id).Take(3).OrderByDescending(i => i.Score).First(),
        ["Single with a condition on the page"] = c => c.Items.OrderBy(i => i.Id).Take(3).Single(i => i.Color == "blue"),
        ["Count of the page"] = c => c.Items.OrderBy(i => i.Id).Skip(6).Take(9).Count(),
        ["Count with a condition on the page"] = c => c.Items.OrderBy(i => i.Id).Take(4).Count(i => i.Color == "red"),
        ["LongCount with a condition on the page"] = c => c.Items.OrderBy(i => i.Id).Skip(4).LongCount(i => i.Color == "red"),
        ["Any with a condition on the page, no"] = c => c.Items.OrderBy(i => i.Id).Take(3).Any(i => i.Score == 5),
        ["Any with a condition on the page, yes"] = c => c.Items.OrderBy(i => i.Id).Skip(3).Any(i => i.Score == 5),
        ["Distinct on the page"] = c => c.Items.OrderBy(i => i.Id).Take(4).Select(i => i.Color).Distinct().ToList(),
        ["Distinct on the page, projected first"] = c => c.Items.OrderBy(i => i.Id).Select(i => i.Color).Take(4).Distinct().ToList(),
        ["Distinct of records on the page"] = c => c.Items.OrderBy(i => i.Id).Take(4).Distinct().ToList(),
        ["a page of the distinct values"] = c => c.Items.OrderBy(i => i.Id).Select(i => i.Color).Distinct().Take(2).ToList(),
        ["Skip over the distinct values"] = c => c.Items.OrderBy(i => i.Id).Select(i => i.Color).Distinct().Skip(1).ToList(),
        ["a page, distinct, a page"] = c => c.Items.OrderBy(i => i.Id).Take(5).Select(i => i.Color).Distinct().Skip(1).Take(1).ToList(),
        ["Count of the distinct values"] = c => c.Items.Select(i => i.Color).Distinct().Count(),
        ["Count of the distinct values of a page"] = c => c.Items.OrderBy(i => i.Id).Take(3).Select(i => new { i.Color }).Distinct().Count(),
        ["Any after Skip over the distinct values, no"] = c => c.Items.Select(i => i.Color).Distinct().Skip(3).Any(),
        ["Any after Skip over the distinct values, yes"] = c => c.Items.Select(i => i.Color).Distinct().Skip(2).Any(),
        ["Where, OrderBy, projection on the page"] = c => c.Items.OrderBy(i => i.Id).Take(6).Where(i => i.Color != "blue").OrderByDescending(i => i.Score).Select(i => i.Name).ToList(),
        ["a second OrderBy replaces the first"] = c => c.Items.OrderBy(i => i.Color).OrderByDescending(i => i.Score).ToList(),
        ["a second OrderBy with ThenBy replaces the first"] = c => c.Items.OrderBy(i => i.Name).OrderBy(i => i.Color).ThenBy(i => i.Id).ToList(),
        ["a second OrderBy on the page replaces the first"] = c => c.Items.OrderBy(i => i.Id).Take(6).OrderByDescending(i => i.Score).OrderBy(i => i.Color).ToList(),
        ["the query filter comes before the page"] = c => c.Items.OrderBy(i => i.Score).Take(2).Where(i => i.Id > 0).ToList(),
        ["a related record filters the page"] = c => c.Books.OrderBy(b => b.Id).Take(3).Where(b => b.Shelf!.Name != "C").ToList(),
        ["a related record filters and orders the page"] = c => c.Books.OrderBy(b => b.Id).Skip(1).Where(b => b.Shelf!.Name != "C").OrderByDescending(b => b.Shelf!.Name).ToList(),
        ["a related record before and after the page"] = c => c.Books.Where(b => b.Shelf!.Name != "A").OrderBy(b => b.Shelf!.Name).ThenBy(b => b.Id).Take(2).OrderByDescending(b => b.Shelf!.Name).ToList(),
        ["a collection filters the page"] = c => c.Shelves.OrderBy(s => s.Id).Take(2).Where(s => s.Books.Count > 1).Select(s => s.Name).ToList(),
        ["a related record filters the page and is projected"] = c => c.Books.OrderBy(b => b.Id).Take(3).Where(b => b.Shelf!.Name != "C").Select(b => b.Shelf!.Name).ToList(),
        ["Count with a related record on the page"] = c => c.Books.OrderBy(b => b.Id).Take(3).Count(b => b.Shelf!.Name != "C"),
        ["Count of the distinct values of related records"] = c => c.Books.Select(b => b.Shelf!.Name).Distinct().Count(),
        ["without the query filter"] = c => c.Items.IgnoreQueryFilters().OrderBy(i => i.Score).Take(2).Where(i => i.Hidden).ToList(),
    };

    public static TheoryData<string> Names() => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void TheOperatorsWorkInTheOrderTheyAreWritten(string name) => OnBoth((stored, inMemory) =>
        Assert.Equal(JsonSerializer.Serialize(Queries[name](inMemory)), JsonSerializer.Serialize(Queries[name](stored))));

    [Fact]
    public void ARelatedRecordCanFilterAndOrderThePage() => OnBoth((stored, inMemory) =>
    {
        Assert.Equal(Shown(inMemory), Shown(stored));

        static string Shown(Context context) => string.Join(",", context.Books
            .Include(book => book.Shelf)
            .OrderBy(book => book.Id)
            .Take(3)
            .Where(book => book.Shelf!.Name != "C")
            .OrderByDescending(book => book.Shelf!.Name)
            .ToList()
            .Select(book => book.Title + "/" + book.Shelf!.Name));
    });

    [Fact]
    public Task TheAsyncFormsDoTheSame() => OnBothAsync(async (stored, inMemory) =>
    {
        Assert.Equal(await Shown(inMemory), await Shown(stored));

        static async Task<string> Shown(Context context)
        {
            var page = context.Items.OrderBy(item => item.Id).Take(4);
            return JsonSerializer.Serialize(new
            {
                Rows = await page.Where(item => item.Color == "red").OrderByDescending(item => item.Id).ToListAsync(),
                Count = await page.CountAsync(item => item.Color == "red"),
                Any = await page.AnyAsync(item => item.Score == 5),
                First = await page.FirstOrDefaultAsync(item => item.Color == "green"),
                Colors = await page.Select(item => item.Color).Distinct().Skip(1).ToListAsync(),
                ColorCount = await page.Select(item => item.Color).Distinct().CountAsync(),
            });
        }
    });

    private static void OnBoth(Action<Context, Context> test) =>
        OnBothAsync((stored, inMemory) =>
        {
            test(stored, inMemory);
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();

    private static async Task OnBothAsync(Func<Context, Context, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("jsoncoldstore-page-order-").FullName;
        var inMemoryName = Guid.NewGuid().ToString("N");
        try
        {
            foreach (var context in new[] { new Context(directory, null), new Context(null, inMemoryName) })
            {
                await using (context)
                {
                    context.AddRange(Rows());
                    await context.SaveChangesAsync();
                }
            }

            await using var stored = new Context(directory, null);
            await using var inMemory = new Context(null, inMemoryName);
            await test(stored, inMemory);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static IEnumerable<object> Rows() =>
    [
        new Item { Id = 1, Name = "h", Color = "red", Score = 30 },
        new Item { Id = 2, Name = "g", Color = "blue", Score = 10 },
        new Item { Id = 3, Name = "f", Color = "red", Score = 20 },
        new Item { Id = 4, Name = "e", Color = "green", Score = 60 },
        new Item { Id = 5, Name = "d", Color = "red", Score = 5 },
        new Item { Id = 6, Name = "c", Color = "blue", Score = 50 },
        new Item { Id = 7, Name = "b", Color = "red", Score = 40 },
        new Item { Id = 8, Name = "a", Color = "green", Score = 15 },
        new Item { Id = 9, Name = "z", Color = "red", Score = 1, Hidden = true },
        new Shelf { Id = 1, Name = "A" },
        new Shelf { Id = 2, Name = "B" },
        new Shelf { Id = 3, Name = "C" },
        new Book { Id = 1, Title = "one", ShelfId = 2 },
        new Book { Id = 2, Title = "two", ShelfId = 3 },
        new Book { Id = 3, Title = "three", ShelfId = 1 },
        new Book { Id = 4, Title = "four", ShelfId = 2 },
    ];
}
