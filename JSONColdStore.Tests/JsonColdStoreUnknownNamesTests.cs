using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

// Stored names that the model has no property for. Each pair of models stores the same types; where the one has a
// property "Name", the other has "Title": to the store that is a rename.
public sealed class JsonColdStoreUnknownNamesTests
{
    private const string NamesWarning = "JsonColdStore.StoredNamesWithoutProperty";
    private const string TypesWarning = "JsonColdStore.StoredTypesWithoutClass";

    private readonly string _directory = Directory.CreateTempSubdirectory("jcs-names-").FullName;
    private readonly ConcurrentQueue<string> _warnings = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenamedPropertyKeepsItsValueThroughASaveAndTheRenameBack(bool encrypted) =>
        await KeepsTheOldValues(encrypted, async db =>
        {
            var note = (await db.Set<Note>().FindAsync(1))!;
            note.Count = 2;
            note.Part!.Other = "changed";
            note.Place.Other = "changed";
            await db.SaveChangesAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateOfAnObjectThatWasNeverLoadedKeepsTheOldValues(bool encrypted) =>
        await KeepsTheOldValues(encrypted, async db =>
        {
            db.Update(new Note
            {
                Id = 1,
                Count = 2,
                Label = "|x",
                Part = new Part { Other = "changed" },
                Place = new Place { Other = "changed" },
            });
            await db.SaveChangesAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveInATransactionKeepsTheOldValues(bool encrypted) =>
        await KeepsTheOldValues(encrypted, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var note = (await db.Set<Note>().FindAsync(1))!;
            note.Count = 9;
            await db.SaveChangesAsync();
            note.Count = 2;
            note.Part!.Other = "changed";
            note.Place.Other = "changed";
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteUpdateKeepsTheOldValues(bool encrypted)
    {
        using var key = encrypted ? NewKey() : null;
        await Seed(key);
        await using (var db = Open<After>(key))
        {
            Assert.Equal(1, await db.Set<Note>()
                .Where(note => note.Id == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(note => note.Count, 2)));
        }

        await using var again = Open<Before>(key);
        var found = (await again.Set<Note>().FindAsync(1))!;
        Assert.Equal(2, found.Count);
        Assert.Equal("plain", found.Name);
        Assert.Equal("owned", found.Part!.Name);
        Assert.Equal("complex", found.Place.Name);
        Assert.Equal("own|x", found.Label);
    }

    [Fact]
    public async Task ItemsOfACollectionKeepTheirOwnNames()
    {
        await using (var db = Open<Before>())
        {
            db.Add(new Note
            {
                Id = 1,
                Part = new Part(),
                Entries = [new Entry { Id = 1, Name = "first" }, new Entry { Id = 2, Name = "second" }],
            });
            await db.SaveChangesAsync();
        }

        await using (var db = Open<After>())
        {
            var note = (await db.Set<Note>().FindAsync(1))!;
            note.Entries = [new Entry { Id = 2 }, new Entry { Id = 3 }, new Entry { Id = 1 }];
            await db.SaveChangesAsync();
        }

        await using var again = Open<Before>();
        var entries = (await again.Set<Note>().FindAsync(1))!.Entries;
        Assert.Equal(["second", null, "first"], entries.Select(entry => entry.Name).ToArray());
    }

    [Fact]
    public async Task ARecordRemovedAndAddedAgainStartsNew()
    {
        await Seed(null);
        await using (var db = Open<After>())
        {
            db.Remove((await db.Set<Note>().FindAsync(1))!);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            db.Add(new Note { Id = 1, Label = "|x", Part = new Part() });
            await db.SaveChangesAsync();
        }

        await using var again = Open<Before>();
        var found = (await again.Set<Note>().FindAsync(1))!;
        Assert.Null(found.Name);
        Assert.Null(found.Part!.Name);
        Assert.Null(found.Place.Name);
    }

    [Fact]
    public async Task APropertyRemovedOnPurposeIsWarnedAboutOnceAndEverythingWorks()
    {
        await using (var db = Open<WithName>())
        {
            db.Add(new Item { Id = 1, Name = "a" });
            db.Add(new Item { Id = 2, Name = "b" });
            await db.SaveChangesAsync();
        }

        await using (var db = Open<WithoutName>())
        {
            var item = (await db.Set<Item>().FindAsync(1))!;
            item.Count = 2;
            await db.SaveChangesAsync();
        }

        await using (var db = Open<WithoutName>())
            Assert.Equal(2, (await db.Set<Item>().ToListAsync()).Count);

        var warning = Assert.Single(_warnings, text => text.Contains(NamesWarning, StringComparison.Ordinal));
        Assert.Contains(typeof(Item).FullName!, warning);
        Assert.Contains("no property for: Name.", warning);

        await using var again = Open<WithName>();
        Assert.Equal("a", (await again.Set<Item>().FindAsync(1))!.Name);
    }

    [Fact]
    public async Task ARenamedClassIsWarnedAboutWithItsNumberOfRecords()
    {
        await using (var db = Open<Cards>())
        {
            db.AddRange(new Card { Id = 1 }, new Card { Id = 2 }, new Card { Id = 3 });
            await db.SaveChangesAsync();
        }

        await using (var db = Open<RenamedCards>())
            Assert.Empty(await db.Set<RenamedCard>().ToListAsync());

        var warning = Assert.Single(_warnings, text => text.Contains(TypesWarning, StringComparison.Ordinal));
        Assert.Contains($"'{typeof(Card).FullName}' (3 records)", warning);

        await using var again = Open<Cards>();
        Assert.Equal(3, (await again.Set<Card>().ToListAsync()).Count);
    }

    private async Task KeepsTheOldValues(bool encrypted, Func<Db<After>, Task> change)
    {
        using var key = encrypted ? NewKey() : null;
        await Seed(key);
        await using (var db = Open<After>(key))
            await change(db);

        // A second save by the other side of the rename, then back again.
        await using (var db = Open<Before>(key))
        {
            var note = (await db.Set<Note>().FindAsync(1))!;
            Assert.Equal(2, note.Count);
            Assert.Equal("plain", note.Name);
            Assert.Equal("owned", note.Part!.Name);
            Assert.Equal("complex", note.Place.Name);
            Assert.Equal("own|x", note.Label);
            Assert.Equal("changed", note.Part.Other);
            Assert.Equal("changed", note.Place.Other);
        }
    }

    private async Task Seed(JsonColdStoreEncryptionKey? key)
    {
        await using var db = Open<Before>(key);
        db.Add(new Note
        {
            Id = 1,
            Name = "plain",
            Label = "own|x",
            Part = new Part { Name = "owned" },
            Place = new Place { Name = "complex" },
        });
        await db.SaveChangesAsync();
    }

    private Db<TModel> Open<TModel>(JsonColdStoreEncryptionKey? key = null)
        where TModel : IModel
    {
        var options = new DbContextOptionsBuilder<Db<TModel>>()
            .UseJsonColdStoreDatabase(_directory, store =>
            {
                store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    store.UseEncryptionKey(key);
            })
            .LogTo(_warnings.Enqueue, LogLevel.Warning)
            .Options;
        return new Db<TModel>((DbContextOptions<Db<TModel>>)options);
    }

    private static JsonColdStoreEncryptionKey NewKey() =>
        JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

    private interface IModel
    {
        static abstract void Build(ModelBuilder model);
    }

    private sealed class Db<TModel>(DbContextOptions<Db<TModel>> options) : DbContext(options)
        where TModel : IModel
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => TModel.Build(modelBuilder);
    }

    // The model value is "first|other". The stored value is an object of the app's own class, whose first property
    // is called Name by the one model and Title by the other.
    private sealed class Before : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Note>(note =>
        {
            note.Property(row => row.Id).ValueGeneratedNever();
            note.Ignore(row => row.Title);
            note.Property(row => row.Label).HasConversion(
                value => BoxWithName.From(value!),
                box => box.Text());
            note.OwnsOne(row => row.Part, part => part.Ignore(row => row.Title));
            note.ComplexProperty(row => row.Place, place => place.Ignore(row => row.Title));
            note.ComplexCollection(row => row.Entries, entry => entry.Ignore(row => row.Title));
        });
    }

    private sealed class After : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Note>(note =>
        {
            note.Property(row => row.Id).ValueGeneratedNever();
            note.Ignore(row => row.Name);
            note.Property(row => row.Label).HasConversion(
                value => BoxWithTitle.From(value!),
                box => box.Text());
            note.OwnsOne(row => row.Part, part => part.Ignore(row => row.Name));
            note.ComplexProperty(row => row.Place, place => place.Ignore(row => row.Name));
            note.ComplexCollection(row => row.Entries, entry => entry.Ignore(row => row.Name));
        });
    }

    private sealed class WithName : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>().Property(row => row.Id).ValueGeneratedNever();
    }

    private sealed class WithoutName : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>(item =>
        {
            item.Property(row => row.Id).ValueGeneratedNever();
            item.Ignore(row => row.Name);
        });
    }

    private sealed class Cards : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Card>().Property(row => row.Id).ValueGeneratedNever();
    }

    private sealed class RenamedCards : IModel
    {
        public static void Build(ModelBuilder model) =>
            model.Entity<RenamedCard>().Property(row => row.Id).ValueGeneratedNever();
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public int Count { get; set; }

        public string? Name { get; set; }

        public string? Title { get; set; }

        public string? Label { get; set; }

        public Part? Part { get; set; }

        public Place Place { get; set; } = new();

        public List<Entry> Entries { get; set; } = [];
    }

    private sealed class Part
    {
        public string? Name { get; set; }

        public string? Title { get; set; }

        public string? Other { get; set; }
    }

    private sealed class Place
    {
        public string? Name { get; set; }

        public string? Title { get; set; }

        public string? Other { get; set; }
    }

    private sealed class Entry
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public string? Title { get; set; }
    }

    private sealed class BoxWithName
    {
        public string? Name { get; set; }

        public string? Other { get; set; }

        public static BoxWithName From(string text) =>
            new() { Name = text.Split('|')[0], Other = text.Split('|')[1] };

        public string Text() => Name + "|" + Other;
    }

    private sealed class BoxWithTitle
    {
        public string? Title { get; set; }

        public string? Other { get; set; }

        public static BoxWithTitle From(string text) =>
            new() { Title = text.Split('|')[0], Other = text.Split('|')[1] };

        public string Text() => Title + "|" + Other;
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public int Count { get; set; }

        public string? Name { get; set; }
    }

    private sealed class Card
    {
        public int Id { get; set; }
    }

    private sealed class RenamedCard
    {
        public int Id { get; set; }
    }
}
