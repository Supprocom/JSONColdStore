using System.Numerics;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// One test for each behaviour that was reported of 0.2.1. Only the public API, so the file also compiles there.
public sealed class JsonColdStoreKnownBehaviourTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "jcs-known-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    // Values and keys

    [Fact]
    public Task ABigIntegerThatWouldBeLostIsRefused() =>
        AssertSaveRefused<ValueModel<BigInteger>, Holder<BigInteger>>(
            new Holder<BigInteger> { Id = 1, Value = BigInteger.Pow(10, 30) });

    [Fact]
    public async Task AStructWithAGetOnlyPropertyComesBack()
    {
        await Save<ValueModel<GetOnly>>(new Holder<GetOnly> { Id = 1, Value = new GetOnly(3) });
        await using var context = Open<ValueModel<GetOnly>>();
        Assert.Equal(3, (await context.Set<Holder<GetOnly>>().FindAsync(1))!.Value.V);
    }

    [Fact]
    public Task AStructWithFieldsThatWouldBeLostIsRefused() =>
        AssertSaveRefused<ValueModel<Fields>, Holder<Fields>>(
            new Holder<Fields> { Id = 1, Value = new Fields { V = 3 } });

    [Fact]
    public async Task AClassWithAPrivateSetterComesBackAsAPropertyValue()
    {
        await Save<ValueModel<Sealed>>(new Holder<Sealed> { Id = 1, Value = Sealed.Of(3) });
        await using var context = Open<ValueModel<Sealed>>();
        Assert.Equal(3, (await context.Set<Holder<Sealed>>().FindAsync(1))!.Value!.V);
    }

    [Fact]
    public async Task MembersWithoutAPublicSetterInAnOwnClassSurviveTheNextSave()
    {
        await Save<ValueModel<Guarded>>(new Holder<Guarded> { Id = 1, Value = new Guarded(4, 5) });
        await using (var context = Open<ValueModel<Guarded>>())
        {
            var holder = (await context.Set<Holder<Guarded>>().FindAsync(1))!;
            holder.Note = "changed";
            await context.SaveChangesAsync();
        }

        await using var again = Open<ValueModel<Guarded>>();
        var value = (await again.Set<Holder<Guarded>>().FindAsync(1))!.Value!;
        Assert.Equal((4, 5), (value.Private, value.Fixed));
    }

    [Fact]
    public async Task AChangeInsideAnOwnClassIsSaved()
    {
        await Save<ValueModel<Box>>(new Holder<Box> { Id = 1, Value = new Box { V = 1 } });
        await using (var context = Open<ValueModel<Box>>())
        {
            (await context.Set<Holder<Box>>().FindAsync(1))!.Value!.V = 2;
            await context.SaveChangesAsync();
        }

        await using var again = Open<ValueModel<Box>>();
        Assert.Equal(2, (await again.Set<Holder<Box>>().FindAsync(1))!.Value!.V);
    }

    // As in EF Core, which compares a byte array by reference unless a comparer says otherwise.
    [Fact]
    public async Task AChangeOfOneByteInPlaceIsNotNoticed()
    {
        await Save<ValueModel<byte[]>>(new Holder<byte[]> { Id = 1, Value = [1] });
        await using (var context = Open<ValueModel<byte[]>>())
        {
            (await context.Set<Holder<byte[]>>().FindAsync(1))!.Value![0] = 2;
            Assert.Equal(0, await context.SaveChangesAsync());
        }
    }

    [Fact]
    public Task AValueOfADerivedClassInABaseTypedPropertyIsRefused() =>
        AssertSaveRefused<ValueModel<Animal>, Holder<Animal>>(
            new Holder<Animal> { Id = 1, Value = new Dog { Name = "a", Tricks = 2 } });

    [Fact]
    public Task AValueInAnInterfaceTypedPropertyIsRefused() =>
        AssertSaveRefused<ValueModel<ILabel>, Holder<ILabel>>(
            new Holder<ILabel> { Id = 1, Value = new Label { Text = "a" } });

    [Fact]
    public async Task ANullInARequiredPropertyStopsTheSave() =>
        await AssertSaveRefused<RequiredModel, Item>(new Item { Id = 1, Name = null });

    [Fact]
    public async Task TheSecondSaveWithTheSameConcurrencyTokenIsRefused()
    {
        await Save<TokenModel>(new Item { Id = 1, Version = 1 });
        await using var first = Open<TokenModel>();
        await using var second = Open<TokenModel>();
        var one = (await first.Set<Item>().FindAsync(1))!;
        var two = (await second.Set<Item>().FindAsync(1))!;
        one.Version = 2;
        await first.SaveChangesAsync();
        two.Version = 3;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task UpdateOfADeletedRecordDoesNotCreateItAgain()
    {
        await using (var context = Open<PlainModel>())
        {
            context.Update(new Item { Id = 1 });
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        }

        await using var again = Open<PlainModel>();
        Assert.Null(await again.Set<Item>().FindAsync(1));
    }

    [Fact]
    public async Task RemovingARecordTwiceIsReported()
    {
        await Save<PlainModel>(new Item { Id = 1 });
        await using var first = Open<PlainModel>();
        await using var second = Open<PlainModel>();
        first.Remove((await first.Set<Item>().FindAsync(1))!);
        second.Remove((await second.Set<Item>().FindAsync(1))!);
        await first.SaveChangesAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task AValueConverterIsApplied()
    {
        await Save<ConverterModel>(new Item { Id = 1, Name = "ab" });
        await using var context = Open<ConverterModel>();
        Assert.Equal("ab", (await context.Set<Item>().FindAsync(1))!.Name);
        Assert.Contains("\"ba\"", ReadRecords());
    }

    [Fact]
    public async Task DecimalKeysThatAreEqualAreOneRecord()
    {
        await Save<PlainModel>(new Priced { Id = 1.0m });
        await Assert.ThrowsAnyAsync<Exception>(() => Save<PlainModel>(new Priced { Id = 1.00m }));
        await using var context = Open<PlainModel>();
        Assert.Single(await context.Set<Priced>().ToListAsync());
    }

    [Fact]
    public async Task DateTimeKeysWithinOneSecondAreBothStored()
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await Save<PlainModel>(new Reading { Id = at }, new Reading { Id = at.AddMilliseconds(1) });
        await using var context = Open<PlainModel>();
        Assert.Equal(2, (await context.Set<Reading>().ToListAsync()).Count);
    }

    [Fact]
    public async Task TextKeysThatDifferInCaseAreBothStored()
    {
        await Save<PlainModel>(new Named { Id = "a", Text = "lower" }, new Named { Id = "A", Text = "upper" });
        await using var context = Open<PlainModel>();
        Assert.Equal("lower", (await context.Set<Named>().FindAsync("a"))!.Text);
        Assert.Equal("upper", (await context.Set<Named>().FindAsync("A"))!.Text);
    }

    [Fact]
    public async Task AUniqueValueMovesBetweenRecordsInOneSave()
    {
        await Save<UniqueModel>(new Item { Id = 1, Name = "a" }, new Item { Id = 2, Name = "b" });
        await using (var context = Open<UniqueModel>())
        {
            (await context.Set<Item>().FindAsync(1))!.Name = "c";
            (await context.Set<Item>().FindAsync(2))!.Name = "a";
            await context.SaveChangesAsync();
        }

        await using var again = Open<UniqueModel>();
        Assert.Equal("a", (await again.Set<Item>().FindAsync(2))!.Name);
    }

    [Fact]
    public async Task AnOwnedCollectionWithoutItsOwnKeyHoldsMoreThanOneItem()
    {
        await Save<OwnedModel>(new Order { Id = 1, Lines = [new Line { Text = "a" }, new Line { Text = "b" }] });
        await using var context = Open<OwnedModel>();
        Assert.Equal(2, (await context.Set<Order>().FindAsync(1))!.Lines.Count);
    }

    // Queries and model

    [Fact]
    public async Task AFilterOverARelationshipThatIsNotIncludedAnswers()
    {
        await SeedBlog<BlogModel>();
        await using var context = Open<BlogModel>();
        var posts = await context.Set<Post>().Where(post => post.Blog!.Title == "t").ToListAsync();
        Assert.Single(posts);
    }

    // As in EF Core: a property that is not mapped cannot be part of a query.
    [Fact]
    public async Task AComputedPropertyInAFilterOnAClassWithRelationshipsIsRefused()
    {
        await SeedBlog<BlogModel>();
        await using var context = Open<BlogModel>();
        await Assert.ThrowsAnyAsync<Exception>(
            () => context.Set<Blog>().Where(blog => blog.Shout == "T").ToListAsync());
    }

    [Fact]
    public async Task ExecuteUpdateOnAClassWithDerivedClassesWritesEveryRecord()
    {
        await Save<AnimalModel>(new Animal { Id = 1, Name = "a" }, new Dog { Id = 2, Name = "b" });
        await using var context = Open<AnimalModel>();
        Assert.Equal(2, await context.Set<Animal>().ExecuteUpdateAsync(set => set.SetProperty(a => a.Name, "z")));
    }

    [Fact]
    public async Task AMethodOfANullNameLeavesTheRecordOut()
    {
        await Save<PlainModel>(new Item { Id = 1, Name = "A" }, new Item { Id = 2, Name = null });
        await using var context = Open<PlainModel>();
        var found = await context.Set<Item>().Where(item => item.Name!.ToLower() == "a").ToListAsync();
        Assert.Equal(1, Assert.Single(found).Id);
    }

    [Fact]
    public async Task ACompositeIndexAnswersAQueryWithoutAScan()
    {
        await Save<CompositeIndexModel>(
            new Item { Id = 1, Name = "a", Version = 1 },
            new Item { Id = 2, Name = "a", Version = 2 });
        await using var context = Open<CompositeIndexModel>(JsonColdStoreScanPolicy.FailUnlessExplicit);
        var version = 2;
        var found = await context.Set<Item>().Where(item => item.Name == "a" && item.Version == version).ToListAsync();
        Assert.Equal(2, Assert.Single(found).Id);
    }

    [Fact]
    public async Task ACompositeKeyLookupNeedsNoIndexAndNoScan()
    {
        await Save<CompositeKeyModel>(new Pair { A = 1, B = "x", Text = "one" }, new Pair { A = 1, B = "y" });
        await using var context = Open<CompositeKeyModel>(JsonColdStoreScanPolicy.FailUnlessExplicit);
        var found = await context.Set<Pair>().Where(pair => pair.A == 1 && pair.B == "x").ToListAsync();
        Assert.Equal("one", Assert.Single(found).Text);
        Assert.Empty(await context.Set<Pair>().Where(pair => pair.B == "z" && pair.A == 1).ToListAsync());
    }

    // A reader does not build indexes: until EnsureCreated or a save has built it, a filter on it would read
    // every record.
    [Fact]
    public async Task ANewIndexNeedsAnAllowedScanUntilItIsBuilt()
    {
        await Save<PlainModel>(new Item { Id = 1, Name = "a" });
        await using (var context = Open<UniqueModel>(JsonColdStoreScanPolicy.FailUnlessExplicit))
        {
            var error = await Assert.ThrowsAsync<NotSupportedException>(
                () => context.Set<Item>().Where(item => item.Name == "a").ToListAsync());
            Assert.Contains("isn't built yet", error.Message);
        }

        await using (var allowed = Open<UniqueModel>())
            Assert.Single(await allowed.Set<Item>().Where(item => item.Name == "a").ToListAsync());

        await using var built = Open<UniqueModel>(JsonColdStoreScanPolicy.FailUnlessExplicit);
        await built.Database.EnsureCreatedAsync();
        Assert.Single(await built.Set<Item>().Where(item => item.Name == "a").ToListAsync());
    }

    [Fact]
    public async Task ANewCompositeIndexNeedsAnAllowedScanUntilItIsBuilt()
    {
        await Save<PlainModel>(new Item { Id = 1, Name = "a", Version = 2 });
        await using var context = Open<CompositeIndexModel>(JsonColdStoreScanPolicy.FailUnlessExplicit);
        var version = 2;
        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => context.Set<Item>().Where(item => item.Name == "a" && item.Version == version).ToListAsync());
        Assert.Contains("isn't built yet", error.Message);
    }

    [Fact]
    public async Task AutoIncludeLoadsTheNavigationsAndTheirs()
    {
        await SeedBlog<AutoModel>();
        await using var context = Open<AutoModel>();
        var blog = (await context.Set<Blog>().FindAsync(1))!;
        Assert.Single(blog.Posts);
        Assert.Equal("c", Assert.Single(blog.Posts[0].Comments).Text);
        Assert.Equal("s", blog.Setting!.Text);
    }

    [Fact]
    public async Task AWrittenIncludeKeepsTheAutoIncludesBesideAndBelowIt()
    {
        await SeedBlog<AutoModel>();
        await using var context = Open<AutoModel>();
        var blog = await context.Set<Blog>().AsNoTracking().Include(b => b.Posts).SingleAsync(b => b.Id == 1);
        Assert.Single(Assert.Single(blog.Posts).Comments);
        Assert.NotNull(blog.Setting);
    }

    [Fact]
    public async Task IgnoreAutoIncludesLeavesTheNavigationsEmpty()
    {
        await SeedBlog<AutoModel>();
        await using var context = Open<AutoModel>();
        var blog = await context.Set<Blog>().IgnoreAutoIncludes().SingleAsync(b => b.Id == 1);
        Assert.Empty(blog.Posts);
        Assert.Null(blog.Setting);
    }

    [Fact]
    public async Task AnAutoIncludedNavigationHasTheQueryFilterOfItsTarget()
    {
        await SeedBlog<FilteredAutoModel>();
        await using var context = Open<FilteredAutoModel>();
        Assert.Empty((await context.Set<Blog>().SingleAsync(b => b.Id == 1)).Posts);
    }

    [Fact]
    public async Task IncludeFromThePrincipalSideOfAOneToOneLoads()
    {
        await SeedBlog<BlogModel>();
        await using var context = Open<BlogModel>();
        var blog = await context.Set<Blog>().Include(b => b.Setting).SingleAsync(b => b.Id == 1);
        Assert.Equal("s", blog.Setting!.Text);
        var filtered = await context.Set<Blog>().Where(b => b.Setting!.Text == "s").ToListAsync();
        Assert.Single(filtered);
    }

    [Fact]
    public async Task TwoThenIncludesUnderOneNavigationBothStayLoaded()
    {
        await SeedBlog<BlogModel>();
        await using var context = Open<BlogModel>();
        var blog = await context.Set<Blog>()
            .Include(b => b.Posts).ThenInclude(p => p.Comments)
            .Include(b => b.Posts).ThenInclude(p => p.Likes)
            .AsNoTracking()
            .SingleAsync(b => b.Id == 1);
        var post = Assert.Single(blog.Posts);
        Assert.Single(post.Comments);
        Assert.Single(post.Likes);
    }

    [Fact]
    public async Task RelationshipsFoundByNamingConventionsWork()
    {
        await Save<ConventionModel>(new Shelf { Id = 1, Books = [new Book { Id = 1 }], Tags = [new Mark { Id = 1 }] });
        await using var context = Open<ConventionModel>();
        var shelf = await context.Set<Shelf>().Include(s => s.Books).Include(s => s.Tags).SingleAsync(s => s.Id == 1);
        Assert.Single(shelf.Books);
        Assert.Single(shelf.Tags);
    }

    // Files

    [Fact]
    public async Task AnEncryptedStoreDoesNotShowKeysInFileNames()
    {
        var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var options = new DbContextOptionsBuilder<Db<PlainModel>>()
            .UseJsonColdStoreDatabase(_directory, store => store.UseEncryptionKey(key))
            .Options;
        await using (var context = new Db<PlainModel>(options))
        {
            context.Add(new Named { Id = "visible-key" });
            await context.SaveChangesAsync();
        }

        Assert.DoesNotContain(
            Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories),
            path => Path.GetFileName(path).Contains("visible-key", StringComparison.OrdinalIgnoreCase));
    }

    // Meant: the class name names the folder, as it names the table elsewhere. The records stay under the old name.
    [Fact]
    public async Task ARenamedClassDoesNotSeeTheOldRecordsAndTheOldNameStillDoes()
    {
        await Save<PlainModel>(new Item { Id = 1 });
        await using (var context = Open<RenamedModel>())
            Assert.Empty(await context.Set<ItemRenamed>().ToListAsync());

        await using var again = Open<PlainModel>();
        Assert.Single(await again.Set<Item>().ToListAsync());
    }

    // Meant: a name the model has no property for stays in the record, so that a renamed property loses nothing.
    [Fact]
    public async Task TheValueOfARemovedPropertyStaysThroughASave()
    {
        await Save<PlainModel>(new Item { Id = 1, Name = "kept-until-save" });
        await using (var context = Open<IgnoredNameModel>())
        {
            (await context.Set<Item>().FindAsync(1))!.Version = 2;
            await context.SaveChangesAsync();
        }

        Assert.Contains("kept-until-save", ReadRecords());
    }

    // Meant: a snapshot is a copy inside the store, and deleting the store deletes it.
    [Fact]
    public async Task EnsureDeletedDeletesTheSnapshotsToo()
    {
        await Save<PlainModel>(new Item { Id = 1 });
        await using var context = Open<PlainModel>();
        var snapshot = await context.Database.CreateJsonColdStoreSnapshotAsync();
        await context.Database.EnsureDeletedAsync();
        Assert.False(Directory.Exists(snapshot.SnapshotDirectory));
    }

    // Meant: a save is on disk when it returns, so there is nothing to flush later.
    [Fact]
    public void AsyncFlushIsRefused() =>
        Assert.ThrowsAny<Exception>(() => new DbContextOptionsBuilder<Db<PlainModel>>()
            .UseJsonColdStoreDatabase(_directory, store => store.UseAsyncFlush())
            .Options);

    private Db<TModel> Open<TModel>(JsonColdStoreScanPolicy policy = JsonColdStoreScanPolicy.AllowSilentScans)
        where TModel : IModel =>
        new(new DbContextOptionsBuilder<Db<TModel>>()
            .UseJsonColdStoreDatabase(_directory, store => store.UseFullScanPolicy(policy))
            .Options);

    private async Task Save<TModel>(params object[] records)
        where TModel : IModel
    {
        await using var context = Open<TModel>();
        context.AddRange(records);
        await context.SaveChangesAsync();
    }

    private async Task AssertSaveRefused<TModel, TRecord>(TRecord record)
        where TModel : IModel
        where TRecord : class, IRecord
    {
        await Assert.ThrowsAsync<DbUpdateException>(() => Save<TModel>(record));
        await using var context = Open<TModel>();
        Assert.Null(await context.Set<TRecord>().FindAsync(record.Id));
    }

    private async Task SeedBlog<TModel>()
        where TModel : IModel =>
        await Save<TModel>(new Blog
        {
            Id = 1,
            Title = "t",
            Posts = [new Post { Id = 1, Comments = [new Comment { Id = 1, Text = "c" }], Likes = [new Like { Id = 1 }] }],
            Setting = new Setting { Id = 1, Text = "s" },
        });

    private string ReadRecords() =>
        string.Concat(Directory.EnumerateFiles(_directory, "1.json", SearchOption.AllDirectories)
            .Where(path => !path.Contains("_indexes", StringComparison.Ordinal))
            .Select(File.ReadAllText));

    public interface IModel
    {
        static abstract void Build(ModelBuilder model);
    }

    private sealed class Db<TModel>(DbContextOptions<Db<TModel>> options) : DbContext(options)
        where TModel : IModel
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => TModel.Build(modelBuilder);
    }

    public interface IRecord
    {
        int Id { get; }
    }

    public class Holder<T> : IRecord
    {
        public int Id { get; set; }

        public T? Value { get; set; }

        public string Note { get; set; } = "";
    }

    public readonly struct GetOnly(int v)
    {
        public int V { get; } = v;
    }

    public struct Fields
    {
        public int V;
    }

    public class Sealed
    {
        public int V { get; private set; }

        public static Sealed Of(int v) => new() { V = v };
    }

    public class Guarded
    {
        public Guarded()
        {
        }

        public Guarded(int hidden, int fixedValue)
        {
            Private = hidden;
            Fixed = fixedValue;
        }

        public int Private { get; private set; }

        public int Fixed { get; }
    }

    public class Box
    {
        public int V { get; set; }
    }

    public interface ILabel
    {
        string Text { get; }
    }

    public class Label : ILabel
    {
        public string Text { get; set; } = "";
    }

    public class Animal : IRecord
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    public class Dog : Animal
    {
        public int Tricks { get; set; }
    }

    public class Item : IRecord
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public int Version { get; set; }
    }

    public class ItemRenamed
    {
        public int Id { get; set; }
    }

    public class Priced
    {
        public decimal Id { get; set; }
    }

    public class Reading
    {
        public DateTime Id { get; set; }
    }

    public class Named
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";
    }

    public class Pair
    {
        public int A { get; set; }

        public string B { get; set; } = "";

        public string Text { get; set; } = "";
    }

    public class Order
    {
        public int Id { get; set; }

        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public string Text { get; set; } = "";
    }

    public class Blog
    {
        public int Id { get; set; }

        public string Title { get; set; } = "";

        public string Shout => Title.ToUpperInvariant();

        public List<Post> Posts { get; set; } = [];

        public Setting? Setting { get; set; }
    }

    public class Post
    {
        public int Id { get; set; }

        public int BlogId { get; set; }

        public Blog? Blog { get; set; }

        public List<Comment> Comments { get; set; } = [];

        public List<Like> Likes { get; set; } = [];
    }

    public class Like
    {
        public int Id { get; set; }

        public int PostId { get; set; }
    }

    public class Comment
    {
        public int Id { get; set; }

        public int PostId { get; set; }

        public string Text { get; set; } = "";
    }

    public class Setting
    {
        public int Id { get; set; }

        public int BlogId { get; set; }

        public string Text { get; set; } = "";
    }

    public class Shelf
    {
        public int Id { get; set; }

        public List<Book> Books { get; set; } = [];

        public List<Mark> Tags { get; set; } = [];
    }

    public class Book
    {
        public int Id { get; set; }
    }

    public class Mark
    {
        public int Id { get; set; }

        public List<Shelf> Shelves { get; set; } = [];
    }

    public sealed class ValueModel<T> : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Holder<T>>().Property(e => e.Value);
    }

    public sealed class PlainModel : IModel
    {
        public static void Build(ModelBuilder model)
        {
            model.Entity<Item>();
            model.Entity<Priced>();
            model.Entity<Reading>();
            model.Entity<Named>();
        }
    }

    public sealed class RenamedModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<ItemRenamed>();
    }

    public sealed class IgnoredNameModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>().Ignore(e => e.Name);
    }

    public sealed class RequiredModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>().Property(e => e.Name).IsRequired();
    }

    public sealed class TokenModel : IModel
    {
        public static void Build(ModelBuilder model) =>
            model.Entity<Item>().Property(e => e.Version).IsConcurrencyToken();
    }

    public sealed class ConverterModel : IModel
    {
        public static void Build(ModelBuilder model) =>
            model.Entity<Item>().Property(e => e.Name).HasConversion(
                value => new string(value!.Reverse().ToArray()),
                stored => new string(stored!.Reverse().ToArray()));
    }

    public sealed class UniqueModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>().HasIndex(e => e.Name).IsUnique();
    }

    public sealed class CompositeIndexModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Item>().HasIndex(e => new { e.Name, e.Version });
    }

    public sealed class CompositeKeyModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Pair>().HasKey(e => new { e.A, e.B });
    }

    public sealed class OwnedModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Order>().OwnsMany(e => e.Lines);
    }

    public sealed class AnimalModel : IModel
    {
        public static void Build(ModelBuilder model)
        {
            model.Entity<Animal>();
            model.Entity<Dog>();
        }
    }

    public sealed class BlogModel : IModel
    {
        public static void Build(ModelBuilder model)
        {
            model.Entity<Blog>().HasMany(e => e.Posts).WithOne(e => e.Blog).HasForeignKey(e => e.BlogId);
            model.Entity<Blog>().HasOne(e => e.Setting).WithOne().HasForeignKey<Setting>(e => e.BlogId);
            model.Entity<Post>().HasMany(e => e.Comments).WithOne().HasForeignKey(e => e.PostId);
            model.Entity<Post>().HasMany(e => e.Likes).WithOne().HasForeignKey(e => e.PostId);
        }
    }

    public sealed class AutoModel : IModel
    {
        public static void Build(ModelBuilder model)
        {
            BlogModel.Build(model);
            model.Entity<Blog>().Navigation(e => e.Posts).AutoInclude();
            model.Entity<Blog>().Navigation(e => e.Setting).AutoInclude();
            model.Entity<Post>().Navigation(e => e.Comments).AutoInclude();
        }
    }

    public sealed class FilteredAutoModel : IModel
    {
        public static void Build(ModelBuilder model)
        {
            AutoModel.Build(model);
            model.Entity<Post>().HasQueryFilter(post => post.Id < 0);
        }
    }

    public sealed class ConventionModel : IModel
    {
        public static void Build(ModelBuilder model) => model.Entity<Shelf>();
    }
}
