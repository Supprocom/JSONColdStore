using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A type that has derived types is read from its own folder and from the folder of every derived type.
// Expected values are what EF Core's InMemory provider answers, except where a test says otherwise
// (InMemory checks no unique index; a table with one would).
public sealed class JsonColdStoreInheritanceTests
{
    public static TheoryData<bool> Modes => new() { false, true };

    [Theory, MemberData(nameof(Modes))]
    public void AQueryOnTheBaseTypeReadsEveryType(bool encrypted)
    {
        using var context = Seeded(encrypted);

        Assert.Equal(["c:Cat", "d:Dog", "p:Puppy"], context.Animals.OrderBy(a => a.Id).ToList().Select(Describe).ToArray());
        Assert.Equal(["d:Dog", "p:Puppy"], context.Set<Dog>().OrderBy(a => a.Id).ToList().Select(Describe).ToArray());
        Assert.Equal(["c:Cat"], context.Set<Cat>().ToList().Select(Describe).ToArray());
        Assert.Equal(3, context.Animals.Count());
        Assert.True(context.Animals.Any(a => a.Name == "bit"));
        Assert.Equal(["c:Cat"], context.Animals.Where(a => a.Name == "tom").ToList().Select(Describe).ToArray());
        Assert.Equal(["d:Dog"], context.Animals.Where(a => a is Dog && ((Dog)a).Barks > 1).ToList().Select(Describe).ToArray());
        Assert.Equal(["d:Dog", "c:Cat"], context.Animals.OrderBy(a => a.Name).Skip(1).Take(2).ToList().Select(Describe).ToArray());
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task FindIncludeAndTheDirectReadsFollowTheType(bool encrypted)
    {
        using var context = Seeded(encrypted);

        Assert.Equal("p:Puppy", Describe(context.Animals.Find("p")!));
        Assert.Same(context.Animals.Find("p"), context.Animals.Find("p"));
        Assert.Null(context.Set<Cat>().Find("d"));
        Assert.Equal("p:Puppy", Describe(context.Set<Dog>().Find("p")!));
        Assert.Equal(["o1->p:Puppy"], context.Owners.Include(o => o.Pet).ToList().Select(o => o.Id + "->" + Describe(o.Pet!)).ToArray());
        Assert.Equal("PUP", context.Entry(context.Animals.Single(a => a.Id == "p")).Property("Kind").CurrentValue);

        using var reader = Open(context.Directory, encrypted);
        Assert.Equal("d:Dog", Describe((await reader.Database.ReadJsonColdStoreAsync<Animal>("d"))!));
        Assert.Equal(
            ["c:Cat", "d:Dog", "p:Puppy"],
            (await reader.Database.ScanJsonColdStoreAsync<Animal>()).Select(Describe).OrderBy(x => x).ToArray());
    }

    [Theory, MemberData(nameof(Modes))]
    public void ChangesThroughTheBaseQueryAreSaved(bool encrypted)
    {
        using (var context = Seeded(encrypted))
        {
            var directory = context.Directory;
            context.Animals.Single(a => a.Id == "c").Name = "tim";
            context.Remove(context.Animals.Single(a => a.Id == "p"));
            context.SaveChanges();

            using var after = Open(directory, encrypted);
            Assert.Equal(["c:Cat=tim", "d:Dog=rex"], after.Animals.OrderBy(a => a.Id).ToList().Select(a => Describe(a) + "=" + a.Name).ToArray());
        }
    }

    [Theory, MemberData(nameof(Modes))]
    public void AKeyStoredUnderAnotherTypeOfTheHierarchyIsRefused(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        context.Add(new Cat { Id = "d", Name = "x" });
        var exception = Assert.Throws<DbUpdateException>(() => context.SaveChanges());
        Assert.Contains("already contains a record with the added entity's key", exception.Message);

        using var reader = Open(directory, encrypted);
        Assert.Equal(3, reader.Animals.Count());
        Assert.Equal("d:Dog", Describe(reader.Animals.Find("d")!));

        using var other = Open(directory, encrypted);
        using var transaction = other.Database.BeginTransaction();
        other.Add(new Cat { Id = "d", Name = "y" });
        Assert.ThrowsAny<Exception>(() => { other.SaveChanges(); transaction.Commit(); });
        using var again = Open(directory, encrypted);
        Assert.Equal(3, again.Animals.Count());
    }

    [Theory, MemberData(nameof(Modes))]
    public void AUniqueValueOfTheBaseTypeIsUniqueOverAllTypes(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        context.Add(new Cat { Id = "c2", Name = "rex" });
        Assert.Throws<InvalidOperationException>(() => context.SaveChanges());

        using var oneSave = Open(directory, encrypted);
        oneSave.Add(new Cat { Id = "n1", Name = "same" });
        oneSave.Add(new Dog { Id = "n2", Name = "same" });
        Assert.Throws<InvalidOperationException>(() => oneSave.SaveChanges());

        using var inTransaction = Open(directory, encrypted);
        using (var transaction = inTransaction.Database.BeginTransaction())
        {
            inTransaction.Add(new Cat { Id = "n1", Name = "same" });
            inTransaction.Add(new Dog { Id = "n2", Name = "same" });
            Assert.ThrowsAny<Exception>(() => { inTransaction.SaveChanges(); transaction.Commit(); });
        }

        using var reader = Open(directory, encrypted);
        Assert.Equal(3, reader.Animals.Count());
    }

    [Theory, MemberData(nameof(Modes))]
    public void AUniqueValueThatTheSameSaveDeletesIsFreeForAnotherType(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        context.Remove(context.Animals.Single(a => a.Id == "c"));
        context.Add(new Dog { Id = "t2", Name = "tom" });
        context.SaveChanges();

        using var after = Open(directory, encrypted);
        Assert.Equal(["t2:Dog"], after.Animals.Where(a => a.Name == "tom").ToList().Select(Describe).ToArray());

        using var inTransaction = Open(directory, encrypted);
        using (var transaction = inTransaction.Database.BeginTransaction())
        {
            inTransaction.Remove(inTransaction.Animals.Single(a => a.Id == "t2"));
            inTransaction.Add(new Cat { Id = "c3", Name = "tom" });
            inTransaction.SaveChanges();
            transaction.Commit();
        }

        using var last = Open(directory, encrypted);
        Assert.Equal(["c3:Cat"], last.Animals.Where(a => a.Name == "tom").ToList().Select(Describe).ToArray());
    }

    // A unique value that moves between types in one save by a change, not by a delete. One type refuses it today
    // (the old value of the changed record still counts); the hierarchy may refuse it too, but never save one value twice.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AUniqueValueThatMovesBetweenTypesByAChangeIsNeverSavedTwice(bool encrypted, bool dogFirst)
    {
        using var seeded = Seeded(encrypted);
        var directory = seeded.Directory;
        using (var context = Open(directory, encrypted))
        {
            if (dogFirst)
                context.Add(new Dog { Id = "t2", Name = "tom" });

            context.Animals.Single(a => a.Id == "c").Name = "tim";
            if (!dogFirst)
                context.Add(new Dog { Id = "t2", Name = "tom" });

            AssertSavedRightOrRefused(
                context,
                directory,
                encrypted,
                ["c:Cat=tim", "d:Dog=rex", "p:Puppy=bit", "t2:Dog=tom"],
                ["c:Cat=tom", "d:Dog=rex", "p:Puppy=bit"]);
        }
    }

    [Theory, MemberData(nameof(Modes))]
    public void TwoTypesThatSwapTheirUniqueValuesNeverSaveOneValueTwice(bool encrypted)
    {
        using var seeded = Seeded(encrypted);
        var directory = seeded.Directory;
        using var context = Open(directory, encrypted);
        context.Animals.Single(a => a.Id == "c").Name = "rex";
        context.Animals.Single(a => a.Id == "d").Name = "tom";

        AssertSavedRightOrRefused(
            context,
            directory,
            encrypted,
            ["c:Cat=rex", "d:Dog=tom", "p:Puppy=bit"],
            ["c:Cat=tom", "d:Dog=rex", "p:Puppy=bit"]);
    }

    private static void AssertSavedRightOrRefused(
        ZooContext context,
        string directory,
        bool encrypted,
        string[] savedState,
        string[] untouchedState)
    {
        var refused = false;
        try
        {
            context.SaveChanges();
        }
        catch (Exception exception) when (exception is InvalidOperationException or DbUpdateException)
        {
            refused = true;
        }

        using var after = Open(directory, encrypted);
        var state = after.Animals.OrderBy(a => a.Id).ToList().Select(a => Describe(a) + "=" + a.Name).ToArray();
        Assert.Equal(state.Length, after.Animals.ToList().Select(a => a.Name).Distinct().Count());
        Assert.Equal(refused ? untouchedState : savedState, state);
    }

    [Theory, MemberData(nameof(Modes))]
    public void ExecuteDeleteOnABaseTypeAndOnALeafStopsAndDeletesNothing(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        Assert.ThrowsAny<Exception>(() => context.Animals.ExecuteDelete());
        Assert.ThrowsAny<Exception>(() => context.Set<Cat>().ExecuteDelete());

        using var after = Open(directory, encrypted);
        Assert.Equal(3, after.Animals.Count());
    }

    [Theory, MemberData(nameof(Modes))]
    public void ExecuteUpdateOnABaseTypeWritesEveryRecordAsItsOwnType(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        Assert.Equal(1, context.Animals.Where(a => a.Name == "tom").ExecuteUpdate(s => s.SetProperty(a => a.Name, "tim")));
        Assert.Equal(3, context.Animals.Where(a => a.Name != "").ExecuteUpdate(s => s.SetProperty(a => a.Name, a => a.Name + "!")));

        using var after = Open(directory, encrypted);
        Assert.Equal(["c:Cat=tim!", "d:Dog=rex!", "p:Puppy=bit!"], after.Animals.OrderBy(a => a.Id).ToList().Select(a => Describe(a) + "=" + a.Name).ToArray());
        Assert.Equal(9, after.Set<Cat>().Single().Lives);
        Assert.Equal("ball", after.Set<Puppy>().Single().Toy);
        Assert.Equal(3, after.Animals.Count());
    }

    [Theory, MemberData(nameof(Modes))]
    public void ExecuteUpdateKeepsAUniqueValueUniqueOverAllTypes(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        // A value that a record of another type holds, and one value for records of two types.
        Assert.Throws<InvalidOperationException>(
            () => context.Set<Cat>().Where(a => a.Name == "tom").ExecuteUpdate(s => s.SetProperty(a => a.Name, "rex")));
        Assert.Throws<InvalidOperationException>(
            () => context.Animals.Where(a => a.Name != "bit").ExecuteUpdate(s => s.SetProperty(a => a.Name, "one")));

        using var after = Open(directory, encrypted);
        Assert.Equal(["bit", "rex", "tom"], after.Animals.ToList().Select(a => a.Name).OrderBy(x => x).ToArray());
    }

    [Theory, MemberData(nameof(Modes))]
    public void AnAbstractBaseWithThreeLevelsIsRead(bool encrypted)
    {
        var directory = NewDirectory();
        using (var context = new ShapeContext(directory, Configure(encrypted)))
        {
            context.Database.EnsureCreated();
            context.AddRange(new Circle { Id = 1, Radius = 2 }, new Square { Id = 2, Side = 3 }, new Ring { Id = 3, Radius = 4, Inner = 1 });
            context.SaveChanges();
        }

        using var reader = new ShapeContext(directory, Configure(encrypted));
        Assert.Equal(["1Circle", "2Square", "3Ring"], reader.Shapes.OrderBy(x => x.Id).ToList().Select(x => x.Id + x.GetType().Name).ToArray());
        Assert.Equal(["1Circle", "3Ring"], reader.Set<Round>().OrderBy(x => x.Id).ToList().Select(x => x.Id + x.GetType().Name).ToArray());
        Assert.Equal("Ring", reader.Shapes.Find(3)!.GetType().Name);
        Assert.Equal(3, reader.Shapes.Count());
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task AKeyThatAStoreOf020HoldsUnderTwoTypesIsNeverAnsweredWithOneOfThem(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        await WriteDirectAsync(context, directory, encrypted, new Cat { Id = "d", Name = "other", Lives = 1 });

        using var reader = Open(directory, encrypted);
        var exception = Assert.Throws<InvalidOperationException>(() => reader.Animals.Find("d"));
        Assert.Contains("+Dog'", exception.Message);
        Assert.Contains("+Cat'", exception.Message);
        Assert.Contains("Delete or move one", exception.Message);
        using var noTracking = Open(directory, encrypted);
        var filtered = Assert.Throws<InvalidOperationException>(() => noTracking.Animals.AsNoTracking().Where(a => a.Id == "d").ToList());
        Assert.Contains("+Dog'", filtered.Message);
        Assert.Contains("+Cat'", filtered.Message);
        Assert.Contains("/records/d", filtered.Message);
        using var verifier = Open(directory, encrypted);
        var invalid = Assert.Throws<InvalidDataException>(() => verifier.Database.VerifyJsonColdStoreAsync().GetAwaiter().GetResult());
        Assert.Contains("+Dog'", invalid.Message);
        Assert.Contains("+Cat'", invalid.Message);

        // The way out: list both without the key filter, remove one, save.
        using var repair = Open(directory, encrypted);
        var both = repair.Animals.AsNoTracking().ToList().Where(a => a.Id == "d").ToList();
        Assert.Equal(["d:Cat", "d:Dog"], both.Select(Describe).OrderBy(x => x).ToArray());
        repair.Remove(both.Single(a => a is Cat));
        repair.SaveChanges();

        using var repaired = Open(directory, encrypted);
        Assert.Equal(["d:Dog"], repaired.Animals.AsNoTracking().Where(a => a.Id == "d").ToList().Select(Describe).ToArray());
        Assert.Equal("d:Dog", Describe(repaired.Animals.Find("d")!));
        await repaired.Database.VerifyJsonColdStoreAsync();
    }

    // A key too long for a file name of its text is stored under a name made of its hash.
    [Theory, MemberData(nameof(Modes))]
    public async Task TheMessageAboutAKeyUnderTwoTypesNamesTheFilesOfAnExactName(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        var key = new string('d', 300);
        context.Add(new Dog { Id = key, Name = "long", Barks = 1 });
        context.SaveChanges();
        await WriteDirectAsync(context, directory, encrypted, new Cat { Id = key, Name = "other", Lives = 1 });

        using var reader = Open(directory, encrypted);
        var found = Assert.Throws<InvalidOperationException>(() => reader.Animals.Find(key));
        using var verifier = Open(directory, encrypted);
        var invalid = Assert.Throws<InvalidDataException>(() => verifier.Database.VerifyJsonColdStoreAsync().GetAwaiter().GetResult());
        foreach (var message in new[] { found.Message, invalid.Message })
        {
            var files = System.Text.RegularExpressions.Regex.Matches(message, "entities/([^/ ]+)/records/(h_[a-z2-7]+)");
            Assert.Equal(2, files.Count);
            Assert.All(files, file => Assert.Single(System.IO.Directory.GetFiles(
                Path.Combine(directory, "entities", file.Groups[1].Value, "records"), file.Groups[2].Value + ".*")));
        }
    }

    // A tracking query keeps one record per key: it would show one of the two twice and leave the other out.
    [Theory, MemberData(nameof(Modes))]
    public async Task ATrackingQueryOverAKeyStoredUnderTwoTypesStopsAndNamesBoth(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        await WriteDirectAsync(context, directory, encrypted, new Cat { Id = "d", Name = "other", Lives = 1 });

        using var list = Open(directory, encrypted);
        AssertStopsWithBothNamed(() => list.Animals.ToList());

        // The same, when one of the two is already tracked.
        using var second = Open(directory, encrypted);
        Assert.Equal(["c:Cat", "d:Cat"], second.Set<Cat>().ToList().Select(Describe).OrderBy(x => x).ToArray());
        AssertStopsWithBothNamed(() => second.Animals.Where(a => a.Name == "rex").ToList());
    }

    private static void AssertStopsWithBothNamed(Func<List<Animal>> query)
    {
        List<Animal> shown = [];
        var exception = Record.Exception(() => shown = query());
        Assert.True(exception is InvalidOperationException, "shown: " + string.Join(", ", shown.Select(a => Describe(a) + "=" + a.Name)) + " " + exception);
        Assert.Contains("+Dog'", exception!.Message);
        Assert.Contains("+Cat'", exception.Message);
        Assert.Contains("/records/d", exception.Message);
        Assert.Contains("AsNoTracking", exception.Message);
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task AUniqueValueThatAStoreOf020HoldsInTwoTypesIsNamedByVerify(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        await WriteDirectAsync(context, directory, encrypted, new Cat { Id = "c9", Name = "rex", Lives = 1 });

        using var reader = Open(directory, encrypted);
        Assert.Equal(["c9:Cat", "d:Dog"], reader.Animals.Where(a => a.Name == "rex").ToList().Select(Describe).OrderBy(x => x).ToArray());
        var invalid = Assert.Throws<InvalidDataException>(() => reader.Database.VerifyJsonColdStoreAsync().GetAwaiter().GetResult());
        Assert.Contains("+Dog'", invalid.Message);
        Assert.Contains("+Cat'", invalid.Message);
    }

    // Never rows missing without an error (JsonColdStoreHierarchyQueryTests compares the answers themselves).
    [Theory, MemberData(nameof(Modes))]
    public void OfTypeIsAndCastsGiveTheRightAnswerOrStop(bool encrypted)
    {
        using var context = Seeded(encrypted);

        AssertRightOrStopped(["c:Cat"], () => context.Animals.OfType<Cat>().ToList().Select(Describe).ToArray());
        AssertRightOrStopped(["c:Cat"], () => context.Animals.Where(a => a is Cat).ToList().Select(Describe).ToArray());
        AssertRightOrStopped(["tom"], () => context.Animals.Where(a => a is Cat).Select(a => ((Cat)a).Name).ToList().ToArray());
    }

    private static void AssertRightOrStopped(string[] expected, Func<string[]> query)
    {
        string[] answer;
        try
        {
            answer = query();
        }
        catch (NotSupportedException exception)
        {
            Assert.Contains("JSONColdStore", exception.Message);
            return;
        }

        Assert.Equal(expected, answer);
    }

    [Theory, MemberData(nameof(Modes))]
    public void ADerivedTypeWithAPrivateSetterAndOneWithAConstructorAreReadThroughTheBaseType(bool encrypted)
    {
        var directory = NewDirectory();
        using (var seed = Open(directory, encrypted))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(new Fox("f", "foxy", "hill"), new Wolf { Id = "w", Name = "grey" }.InPack("north"), new Dog { Id = "d", Name = "rex" });
            seed.SaveChanges();
        }

        using var context = Open(directory, encrypted);
        var all = context.Animals.OrderBy(a => a.Id).ToList();
        Assert.Equal(["d:Dog", "f:Fox", "w:Wolf"], all.Select(Describe).ToArray());
        Assert.Equal("hill", ((Fox)all[1]).Den);
        Assert.Equal("north", ((Wolf)all[2]).Pack);
        Assert.Equal("north", ((Wolf)context.Set<Dog>().Single(d => d.Id == "w")).Pack);
        Assert.Equal("hill", ((Fox)context.Animals.Find("f")!).Den);
    }

    [Theory, MemberData(nameof(Modes))]
    public void AUniqueValueIsUniqueOverAllTypesWhenTheOtherTypesIndexFileIsGone(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        var dogs = JsonColdStoreModelDescriptor.Create(context).FindEntity(typeof(Dog)).EntityName;
        Directory.Delete(Path.Combine(directory, "entities", JsonColdStoreNameEncoder.EncodePathSegment(dogs), "indexes"), recursive: true);

        using var writer = Open(directory, encrypted);
        writer.Add(new Cat { Id = "c2", Name = "rex" });
        Assert.Throws<InvalidOperationException>(() => writer.SaveChanges());
    }

    [Fact]
    public void ARecordOfAnotherTypeInTheOldLayoutHoldsItsKeyAndItsUniqueValue()
    {
        using var context = Seeded(encrypted: false);
        var directory = context.Directory;
        Directory.CreateDirectory(Path.Combine(directory, nameof(Dog)));
        File.WriteAllText(Path.Combine(directory, nameof(Dog), "old.json"), "{\"Id\":\"old\",\"Name\":\"lion\",\"Barks\":1}");

        using var sameValue = Open(directory, encrypted: false);
        sameValue.Add(new Cat { Id = "c2", Name = "lion" });
        Assert.Throws<InvalidOperationException>(() => sameValue.SaveChanges());

        using var sameKey = Open(directory, encrypted: false);
        sameKey.Add(new Cat { Id = "old", Name = "x" });
        var exception = Assert.Throws<DbUpdateException>(() => sameKey.SaveChanges());
        Assert.Contains("already contains a record with the added entity's key", exception.Message);
    }

    [Theory, MemberData(nameof(Modes))]
    public void ASeedRowWhoseKeyAnotherTypeHoldsIsLeftOut(bool encrypted)
    {
        using var context = Seeded(encrypted);
        var directory = context.Directory;
        context.Add(new Dog { Id = "s", Name = "mine" });
        context.SaveChanges();
        File.WriteAllText(Path.Combine(directory, "_seed-pending.json"), "{}");

        using var seeding = new SeededZooContext(directory, Configure(encrypted));
        seeding.Database.EnsureCreated();
        Assert.Equal("s:Dog", Describe(seeding.Animals.Find("s")!));
        Assert.False(File.Exists(Path.Combine(directory, "_seed-pending.json")));
    }

    // Writes under the type's own folder without the checks a save makes: what a store of 0.2.0 may hold.
    private static async Task WriteDirectAsync(ZooContext context, string directory, bool encrypted, object entity)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory).UseFsyncOnWrite(false);
        if (encrypted)
            builder.UseEncryptionKey(Key);

        var options = builder.Build();
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context));
        // The unique value of the record under the other type is ignored here: this writes what 0.2.0 could write.
        var descriptor = JsonColdStoreModelDescriptor.Create(context).FindEntity(typeof(Dog));
        store.PendingDeletedRecordIds = new Dictionary<string, HashSet<string>> { [descriptor.EntityName] = ["d"] };
        await store.WriteEntityAsync(entity, entity.GetType());
    }

    private static string Describe(Animal animal) => animal.Id + ":" + animal.GetType().Name;

    private static readonly JsonColdStoreEncryptionKey Key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);

    private static Action<JsonColdStoreOptionsBuilder> Configure(bool encrypted) =>
        options =>
        {
            options.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
            if (encrypted)
                options.UseEncryptionKey(Key);
        };

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "zoo-" + Guid.NewGuid().ToString("N"));

    private static ZooContext Open(string directory, bool encrypted) => new(directory, Configure(encrypted));

    private static ZooContext Seeded(bool encrypted)
    {
        var directory = NewDirectory();
        using (var seed = Open(directory, encrypted))
        {
            seed.Database.EnsureCreated();
            seed.AddRange(
                new Dog { Id = "d", Name = "rex", Barks = 3 },
                new Cat { Id = "c", Name = "tom", Lives = 9 },
                new Puppy { Id = "p", Name = "bit", Barks = 1, Toy = "ball" },
                new Owner { Id = "o1", PetId = "p" });
            seed.SaveChanges();
        }

        return Open(directory, encrypted);
    }

    public class Animal
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }

    public class Cat : Animal
    {
        public int Lives { get; set; }
    }

    public class Dog : Animal
    {
        public int Barks { get; set; }
    }

    public class Puppy : Dog
    {
        public string Toy { get; set; } = "";
    }

    public class Fox : Animal
    {
        public Fox(string id, string name, string den)
        {
            Id = id;
            Name = name;
            Den = den;
        }

        public string Den { get; private set; }
    }

    public class Wolf : Dog
    {
        public string Pack { get; private set; } = "";

        public Wolf InPack(string pack)
        {
            Pack = pack;
            return this;
        }
    }

    public class Owner
    {
        public string Id { get; set; } = "";

        public string PetId { get; set; } = "";

        public Animal? Pet { get; set; }
    }

    public abstract class Shape
    {
        public int Id { get; set; }
    }

    public abstract class Round : Shape
    {
        public double Radius { get; set; }
    }

    public class Circle : Round;

    public class Ring : Round
    {
        public double Inner { get; set; }
    }

    public class Square : Shape
    {
        public double Side { get; set; }
    }

    public class ZooContext(string directory, Action<JsonColdStoreOptionsBuilder> configure) : DbContext
    {
        public string Directory { get; } = directory;

        public DbSet<Animal> Animals => Set<Animal>();

        public DbSet<Owner> Owners => Set<Owner>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(Directory, configure);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>(x =>
            {
                x.HasKey(y => y.Id);
                x.HasIndex(y => y.Name).IsUnique();
                x.HasDiscriminator<string>("Kind").HasValue<Animal>("ANY").HasValue<Dog>("DOG").HasValue<Cat>("CAT").HasValue<Puppy>("PUP").HasValue<Fox>("FOX").HasValue<Wolf>("WOLF");
            });
            modelBuilder.Entity<Owner>().HasOne(o => o.Pet).WithMany().HasForeignKey(o => o.PetId);
        }
    }

    public sealed class SeededZooContext(string directory, Action<JsonColdStoreOptionsBuilder> configure)
        : ZooContext(directory, configure)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Cat>().HasData(new Cat { Id = "s", Name = "seed", Lives = 1 });
        }
    }

    public sealed class ShapeContext(string directory, Action<JsonColdStoreOptionsBuilder> configure) : DbContext
    {
        public DbSet<Shape> Shapes => Set<Shape>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, configure);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Shape>(x =>
            {
                x.HasKey(y => y.Id);
                x.Property(y => y.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Round>();
            modelBuilder.Entity<Circle>();
            modelBuilder.Entity<Ring>();
            modelBuilder.Entity<Square>();
        }
    }
}
