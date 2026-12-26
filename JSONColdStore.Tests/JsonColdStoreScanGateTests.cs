using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A query that would read every record of a type says so, also when an Include or a related filter leads to it;
// what an index or a record name answers is read without opening the other records.
public sealed class JsonColdStoreScanGateTests
{
    [Fact]
    public void AnIncludeOverACompositeForeignKeyNeedsTheScanToBeAllowed()
    {
        var directory = NewDirectory();
        using (var seed = new GateDb(directory))
        {
            var pair = new Pair { A = 1, B = 2, Name = "x" };
            seed.Add(pair);
            seed.Add(new Half { Id = 1, Pair = pair });
            seed.SaveChanges();
        }

        using var db = new GateDb(directory);
        var error = Assert.Throws<NotSupportedException>(
            () => db.Set<Pair>().Where(pair => pair.Name == "x").Include(pair => pair.Halves).ToList());
        Assert.Contains("full scan", error.Message);
        Assert.Contains("(PairA, PairB)", error.Message);

        using var allowed = new GateDb(directory, policy: JsonColdStoreScanPolicy.AllowExplicitScans);
        var found = allowed.Set<Pair>()
            .AsJsonColdStoreExplicitScan()
            .Where(pair => pair.Name == "x")
            .Include(pair => pair.Halves)
            .Single();
        Assert.Equal([1], found.Halves.Select(half => half.Id).ToArray());
    }

    [Fact]
    public async Task ACollectionIncludeOpensOnlyTheChildrenOfTheRecordsReadAndKeepsTheOrderOfAScan()
    {
        var directory = NewDirectory();
        using var key = NewKey();
        using (var seed = new GateDb(directory, key))
        {
            seed.Add(new Box { Id = 1, Items = [new Item { Id = 1 }, new Item { Id = 2 }, new Item { Id = 10 }] });
            seed.SaveChanges();
            seed.Add(new Item { Id = 11, BoxId = 1 });
            seed.SaveChanges();
        }

        int[] scanned;
        using (var db = new GateDb(directory, key, JsonColdStoreScanPolicy.AllowSilentScans))
        {
            scanned = (await db.Database.ScanJsonColdStoreAsync<Item>())
                .Where(item => item.BoxId == 1)
                .Select(item => item.Id)
                .ToArray();
        }

        DamageWhatIsAdded(directory, () =>
        {
            using var seed = new GateDb(directory, key);
            seed.Add(new Box { Id = 2, Items = [new Item { Id = 3 }] });
            seed.SaveChanges();
        }, FolderOf(typeof(Item)));

        using var read = new GateDb(directory, key);
        var box = read.Set<Box>().Include(box => box.Items).Single(box => box.Id == 1);

        Assert.Equal(scanned, box.Items.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void AManyToManyIncludeOpensOnlyItsOwnJoinRecordsFromBothSides()
    {
        var directory = NewDirectory();
        using var key = NewKey();
        using (var seed = new GateDb(directory, key))
        {
            seed.Add(new Post { Id = 1, Labels = [new Label { Id = 1 }] });
            seed.SaveChanges();
        }

        DamageWhatIsAdded(directory, () =>
        {
            using var seed = new GateDb(directory, key);
            seed.Add(new Post { Id = 2, Labels = [new Label { Id = 2 }] });
            seed.SaveChanges();
        }, "");

        using var db = new GateDb(directory, key);
        var post = db.Set<Post>().Include(post => post.Labels).Single(post => post.Id == 1);
        var label = db.Set<Label>().AsNoTracking().Include(label => label.Posts).Single(label => label.Id == 1);

        Assert.Equal([1], post.Labels.Select(found => found.Id).ToArray());
        Assert.Equal([1], label.Posts.Select(found => found.Id).ToArray());
    }

    [Fact]
    public void AnOwnedCollectionWithItsOwnKeyOpensOnlyTheItemsOfItsOwner()
    {
        var directory = NewDirectory();
        using var key = NewKey();
        using (var seed = new GateDb(directory, key))
        {
            seed.Add(new Order { Id = 1, Lines = [new Line { Id = 1 }, new Line { Id = 2 }] });
            seed.SaveChanges();
        }

        DamageWhatIsAdded(directory, () =>
        {
            using var seed = new GateDb(directory, key);
            seed.Add(new Order { Id = 2, Lines = [new Line { Id = 3 }] });
            seed.SaveChanges();
        }, "");

        using var db = new GateDb(directory, key);
        var order = db.Set<Order>().Single(order => order.Id == 1);

        Assert.Equal([1, 2], order.Lines.Select(line => line.Id).ToArray());
    }

    [Fact]
    public void AFilterThatReadsRelatedRecordsIsAskedOnlyAboutTheRecordsThatWereRead()
    {
        var directory = NewDirectory();
        using var key = NewKey();
        using (var seed = new GateDb(directory, key))
        {
            seed.Add(new Shelf
            {
                Id = 1,
                Books =
                [
                    new Book { Id = 1, Writer = new Writer { Id = 1 } },
                    new Book { Id = 2, Writer = new Writer { Id = 2, Hidden = true } },
                ],
            });
            seed.SaveChanges();
        }

        DamageWhatIsAdded(directory, () =>
        {
            using var seed = new GateDb(directory, key);
            seed.Add(new Shelf { Id = 2, Books = [new Book { Id = 3, Writer = new Writer { Id = 3 } }] });
            seed.SaveChanges();
        }, FolderOf(typeof(Book)));

        using var db = new GateDb(directory, key);
        var shelf = db.Set<Shelf>().Include(shelf => shelf.Books).Single(shelf => shelf.Id == 1);

        Assert.Equal([1], shelf.Books.Select(book => book.Id).ToArray());
    }

    private static string FolderOf(Type type) => JSONColdStore.Storage.JsonColdStoreNameEncoder.EncodePathSegment(type.FullName!);

    // Every record file that the save adds, of the types whose folder has the text, is made unreadable.
    private static void DamageWhatIsAdded(string directory, Action save, string folderText)
    {
        var before = RecordFiles(directory);
        save();
        var added = RecordFiles(directory)
            .Except(before)
            .Where(file => Path.GetDirectoryName(Path.GetDirectoryName(file))!.Contains(folderText, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(added);
        foreach (var file in added)
            File.WriteAllText(file, "unreadable");
    }

    private static string[] RecordFiles(string directory) =>
        Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "records")
            .ToArray();

    private static string NewDirectory() => Directory.CreateTempSubdirectory("jcs-gate-").FullName;

    private static JsonColdStoreEncryptionKey NewKey() =>
        JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

    private sealed class GateDb(
        string directory,
        JsonColdStoreEncryptionKey? key = null,
        JsonColdStoreScanPolicy policy = JsonColdStoreScanPolicy.FailUnlessExplicit) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false).UseFullScanPolicy(policy);
                if (key is not null)
                    store.UseEncryptionKey(key);
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Pair>(entity =>
            {
                entity.HasKey(pair => new { pair.A, pair.B });
                entity.HasIndex(pair => pair.Name);
            });
            modelBuilder.Entity<Half>(entity =>
            {
                entity.Property(half => half.Id).ValueGeneratedNever();
                entity.HasOne(half => half.Pair).WithMany(pair => pair.Halves)
                    .HasForeignKey(half => new { half.PairA, half.PairB });
            });
            modelBuilder.Entity<Box>().Property(box => box.Id).ValueGeneratedNever();
            modelBuilder.Entity<Box>().HasMany(box => box.Items).WithOne().HasForeignKey(item => item.BoxId);
            modelBuilder.Entity<Post>().HasMany(post => post.Labels).WithMany(label => label.Posts);
            modelBuilder.Entity<Shelf>().HasMany(shelf => shelf.Books).WithOne().HasForeignKey(book => book.ShelfId);
            modelBuilder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<Post>().Property(post => post.Id).ValueGeneratedNever();
            modelBuilder.Entity<Label>().Property(label => label.Id).ValueGeneratedNever();
            modelBuilder.Entity<Shelf>().Property(shelf => shelf.Id).ValueGeneratedNever();
            modelBuilder.Entity<Writer>().Property(writer => writer.Id).ValueGeneratedNever();
            modelBuilder.Entity<Book>(entity =>
            {
                entity.Property(book => book.Id).ValueGeneratedNever();
                entity.HasOne(book => book.Writer).WithMany().HasForeignKey(book => book.WriterId);
                entity.HasQueryFilter(book => !book.Writer!.Hidden);
            });
            modelBuilder.Entity<Order>(entity =>
            {
                entity.Property(order => order.Id).ValueGeneratedNever();
                entity.OwnsMany(order => order.Lines, lines =>
                {
                    lines.WithOwner().HasForeignKey("OrderId");
                    lines.HasKey(line => line.Id);
                    lines.Property(line => line.Id).ValueGeneratedNever();
                });
            });
        }
    }

    private sealed class Pair
    {
        public int A { get; set; }

        public int B { get; set; }

        public string Name { get; set; } = "";

        public List<Half> Halves { get; set; } = [];
    }

    private sealed class Half
    {
        public int Id { get; set; }

        public int PairA { get; set; }

        public int PairB { get; set; }

        public Pair? Pair { get; set; }
    }

    private sealed class Box
    {
        public int Id { get; set; }

        public List<Item> Items { get; set; } = [];
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public int BoxId { get; set; }
    }

    private sealed class Post
    {
        public int Id { get; set; }

        public List<Label> Labels { get; set; } = [];
    }

    private sealed class Label
    {
        public int Id { get; set; }

        public List<Post> Posts { get; set; } = [];
    }

    private sealed class Shelf
    {
        public int Id { get; set; }

        public List<Book> Books { get; set; } = [];
    }

    private sealed class Book
    {
        public int Id { get; set; }

        public int ShelfId { get; set; }

        public int WriterId { get; set; }

        public Writer? Writer { get; set; }
    }

    private sealed class Writer
    {
        public int Id { get; set; }

        public bool Hidden { get; set; }
    }

    private sealed class Order
    {
        public int Id { get; set; }

        public List<Line> Lines { get; set; } = [];
    }

    private sealed class Line
    {
        public int Id { get; set; }
    }
}
