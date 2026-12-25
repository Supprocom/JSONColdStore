using System.Text;
using JSONColdStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreModelSettingsTests
{
    private const string PlainText = "plaintext-secret";
    private const string Annotation = "JSONColdStore:StoreWithoutConverter";

    public static TheoryData<string> FirstUses =>
    [
        "query",
        "add",
        "save",
        "ensure-created",
        "can-connect",
        "ensure-deleted",
        "begin-transaction",
        "read-by-key",
        "scan",
        "read-by-index",
        "rebuild-indexes",
        "verify",
        "repair",
        "snapshot",
        "diagnostics",
        "entry",
    ];

    public static TheoryData<string> WaysToSetOne =>
    [
        "lambdas",
        "instance",
        "class",
        "generic-class",
        "conventions",
        "compose-with",
        "key",
        "foreign-key",
        "nullable",
        "owned",
        "complex",
        "element",
        "shadow",
        "base-class",
        "derived-class",
    ];

    [Theory]
    [MemberData(nameof(FirstUses))]
    public async Task AConverterThatCannotBeAppliedIsRefusedAtTheFirstUseWhateverItIs(string firstUse)
    {
        var directory = TestDirectory("model-first-use-" + firstUse);
        await using var context = Context(directory, "complex-secret", ComplexConverter);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Use(context, firstUse));

        Assert.Contains("Holder.Where.Street", exception.Message);
        Assert.DoesNotContain(PlainText, AllText(directory));
    }

    [Fact]
    public void TheMessageNamesEveryAffectedPropertyAndTheWaysOut()
    {
        var directory = TestDirectory("model-message");
        using var context = Context(directory, "message", modelBuilder =>
        {
            modelBuilder.Entity<Secret>().Property(e => e.Value).HasConversion(v => Encrypt(v), v => Decrypt(v));
            modelBuilder.Entity<Holder>().ComplexProperty<Address>(
                e => e.Where,
                b => { b.Property(i => i.Street).HasConversion<RotConverter>(); });
            modelBuilder.Entity<Tagged>().PrimitiveCollection(e => e.Tags).ElementType().HasConversion<RotConverter>();
        });

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Equal(
            "JSONColdStore doesn't apply value converters to elements of a collection or inside a complex type, "
            + "so these values would be stored as they are:\n"
            + "  Holder.Where.Street (RotConverter)\n"
            + "  Tagged.Tags, elements (RotConverter)\n"
            + "If a converter protects a value, for example by encrypting it, earlier values already lie readable "
            + "in the store's records, indexes, snapshots, backups and quarantine. "
            + "To protect the values, give the store its own encryption key. "
            + "Use UseEncryptionKey on JsonColdStoreOptionsBuilder. "
            + "Once the store has a key, or if the converter protects nothing, allow the converter on the property with this line:\n"
            + "  .HasAnnotation(\"JSONColdStore:StoreWithoutConverter\", true)",
            exception.Message);
        Assert.DoesNotContain('\u2014', exception.Message);
        Assert.DoesNotContain("e.g.", exception.Message);
        Assert.DoesNotContain("Secret", exception.Message);
    }

    [Fact]
    public async Task TheAnnotationPermitsOnlyTheValueTrue()
    {
        // True stores the value as it is. Any other value of the annotation leaves the converter applied.
        var directory = TestDirectory("model-annotation-true");
        await using (var context = Context(directory, "annotation-true", modelBuilder => ConfigureSecret(modelBuilder, true)))
        {
            Assert.True(await context.Database.EnsureCreatedAsync());
            context.Add(new Secret { Id = 1, Value = PlainText });
            await context.SaveChangesAsync();
        }

        Assert.Contains(PlainText, AllText(directory));
        await using (var context = Context(directory, "annotation-true", modelBuilder => ConfigureSecret(modelBuilder, true)))
        {
            Assert.Equal(PlainText, (await context.Set<Secret>().SingleAsync(e => e.Id == 1)).Value);
        }

        foreach (var notPermission in new object[] { false, "true", "True", 1, null! })
        {
            var key = "annotation-not-" + (notPermission?.GetType().Name ?? "null") + "-" + notPermission;
            var other = TestDirectory("model-" + key);
            await using (var context = Context(other, key, modelBuilder => ConfigureSecret(modelBuilder, notPermission)))
            {
                context.Add(new Secret { Id = 1, Value = PlainText });
                await context.SaveChangesAsync();
            }

            Assert.DoesNotContain(PlainText, AllText(other));
            await using (var context = Context(other, key, modelBuilder => ConfigureSecret(modelBuilder, notPermission)))
            {
                Assert.Equal(PlainText, (await context.Set<Secret>().SingleAsync(e => e.Id == 1)).Value);
            }
        }
    }

    [Theory]
    [MemberData(nameof(WaysToSetOne))]
    public void EveryWayToSetAConverterIsAppliedOrRefusedAndAnAnnotationTurnsItOff(string way)
    {
        if (way is "complex" or "element")
        {
            var refused = Assert.Throws<InvalidOperationException>(
                () => Context(TestDirectory("model-way-" + way), "way-" + way, Ways[way](null), Conventions(way)).Model);
            Assert.Contains(WayProperty[way], refused.Message);
        }
        else
        {
            using var applied = Context(TestDirectory("model-way-" + way), "way-" + way, Ways[way](null), Conventions(way));
            Assert.True(JSONColdStore.Infrastructure.JsonColdStoreModelDescriptor.Create(applied).HasConversions);
        }

        using var permitted = Context(
            TestDirectory("model-way-" + way), "way-ok-" + way, Ways[way](true), Conventions(way));

        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreModelDescriptor.Create(permitted).HasConversions);
    }

    [Fact]
    public async Task AFinalizedModelGivenToUseModelIsRefusedAtFirstUse()
    {
        var directory = TestDirectory("model-use-model");
        var model = BuildUnvalidatedModel(directory, modelBuilder =>
        {
            modelBuilder.Entity<Secret>().Property(e => e.Id).ValueGeneratedNever();
            ComplexConverter(modelBuilder);
        });
        var builder = new DbContextOptionsBuilder<DbContext>();
        builder.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
        builder.UseModel(model);

        await using var context = new DbContext(builder.Options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Database.CanConnectAsync());
        Assert.Contains("Holder.Where.Street", exception.Message);

        // The app caught the error and goes on: the same context and a new one are refused again.
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.CanConnectAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Set<Secret>().SingleAsync(e => e.Id == 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.BeginTransactionAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.EnsureCreatedAsync());
        await using (var another = new DbContext(builder.Options))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => another.Database.CanConnectAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => another.Set<Secret>().SingleAsync(e => e.Id == 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => another.Database.EnsureCreatedAsync());
        }

        Assert.DoesNotContain(PlainText, AllText(directory));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task AFinalizedModelWithTheAnnotationIsAcceptedAndKeepsTheAnnotation()
    {
        var directory = TestDirectory("model-use-model-ok");
        var model = BuildUnvalidatedModel(directory, modelBuilder =>
        {
            modelBuilder.Entity<Secret>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Secret>().Property(e => e.Value)
                .HasConversion(v => Encrypt(v), v => Decrypt(v))
                .HasAnnotation(Annotation, true);
        });
        var builder = new DbContextOptionsBuilder<DbContext>();
        builder.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
        builder.UseModel(model);

        await using var context = new DbContext(builder.Options);

        Assert.True(await context.Database.EnsureCreatedAsync());
        var runtimeProperty = context.Model.FindEntityType(typeof(Secret))!.FindProperty(nameof(Secret.Value))!;
        Assert.True((bool?)runtimeProperty.FindAnnotation(Annotation)?.Value);
    }

    [Fact]
    public async Task AModelWithOnlyAllowedConvertersOrNoneIsNotRefused()
    {
        var directory = TestDirectory("model-allowed");
        await using var context = Context(directory, "allowed", modelBuilder =>
        {
            modelBuilder.Entity<Note>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<Note>().Property(e => e.Color).HasConversion<string>();
            modelBuilder.Entity<Note>().Property(e => e.Shade).HasConversion<int>();
            modelBuilder.Entity<Note>().Property(e => e.Text);
        });

        Assert.True(await context.Database.EnsureCreatedAsync());
        context.Add(new Note { Id = 1, Text = "t", Color = Hue.Green, Shade = Hue.Green });
        await context.SaveChangesAsync();
    }

    [Fact]
    public void AModelThatIsOnlyFinalizedIsCheckedByTheConvertersOnItsProperties()
    {
        var directory = TestDirectory("model-only-finalized");

        var refused = Assert.Throws<InvalidOperationException>(() =>
            JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.CheckOnce(
                BuildUnvalidatedModel(directory, ComplexConverter)));
        Assert.Contains("Holder.Where.Street", refused.Message);

        var elements = Assert.Throws<InvalidOperationException>(() =>
            JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.CheckOnce(
                BuildUnvalidatedModel(directory, Ways["element"](null))));
        Assert.Contains("Tagged.Tags, elements", elements.Message);

        JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.CheckOnce(
            BuildUnvalidatedModel(directory, modelBuilder => SecretValue(modelBuilder)));
    }

    [Fact]
    public async Task AConverterOfTheTypeMappingAloneIsRefusedInAContextAlsoAfterTheModelWasCheckedWithoutMappings()
    {
        var directory = TestDirectory("model-mapping-converter");
        // A member of a complex type: there a converter is refused, on a property of an entity it is applied.
        var model = BuildUnvalidatedModel(directory, modelBuilder =>
            modelBuilder.Entity<Holder>().ComplexProperty<Address>(e => e.Where, b => { b.Property(i => i.Street); }));
        Assert.Null(model.FindEntityType(typeof(Holder))!.FindComplexProperty(nameof(Holder.Where))!
            .ComplexType.FindProperty(nameof(Address.Street))!.GetValueConverter());
        JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.CheckOnce(model);
        var builder = new DbContextOptionsBuilder<DbContext>();
        builder.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
        builder.UseModel(model);
        builder.ReplaceService<ITypeMappingSource, RotMappingSource>();
        builder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        await using var context = new DbContext(builder.Options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.CanConnectAsync());
        Assert.Contains("Holder.Where.Street", exception.Message);
    }

    [Fact]
    public void ContextsUsingOneModelForTheFirstTimeTogetherAreNotRefusedByTheRace()
    {
        const int threadCount = 8;
        for (var round = 0; round < 300; round++)
        {
            var model = new ModelBuilder().FinalizeModel();
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            using var barrier = new Barrier(threadCount);
            var threads = Enumerable.Range(0, threadCount)
                .Select(_ => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.CheckOnce(model);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }))
                .ToList();

            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());

            Assert.Empty(errors);
        }
    }

    [Fact]
    public void OnlyEfsOwnBuiltInConverterTypesAreAllowedByExactType()
    {
        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(
            typeof(ValueConverter<string, string>)));
        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(
            typeof(RotConverter)));
        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(
            typeof(DerivedFromBuiltIn)));
        var composed = new StringToBytesConverter(Encoding.UTF8).ComposeWith(new BytesToStringConverter());
        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(composed.GetType()));
        var composedWithApp = new ValueConverter<string, string>(v => Encrypt(v), v => Decrypt(v))
            .ComposeWith(new StringToBytesConverter(Encoding.UTF8));
        Assert.False(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(composedWithApp.GetType()));
        Assert.True(JSONColdStore.Infrastructure.JsonColdStoreConverterCheck.IsAllowedType(
            typeof(EnumToStringConverter<Hue>)));
    }

    // ---- ways to set a converter -------------------------------------------------------------

    private static readonly Dictionary<string, string> WayProperty = new()
    {
        ["lambdas"] = "Secret.Value",
        ["instance"] = "Secret.Value",
        ["class"] = "Secret.Value",
        ["generic-class"] = "Secret.Value",
        ["conventions"] = "Secret.Value",
        ["compose-with"] = "Secret.Value",
        ["key"] = "KeyedBySecret.Id",
        ["foreign-key"] = "Child.ParentId",
        ["nullable"] = "NullableSecret.Value",
        ["owned"] = ".Value",
        ["complex"] = "Holder.Where.Street",
        ["element"] = "Tagged.Tags",
        ["shadow"] = "Secret.Hidden",
        ["base-class"] = "Base.Value",
        ["derived-class"] = "Derived.Extra",
    };

    private static readonly Dictionary<string, Func<bool?, Action<ModelBuilder>>> Ways = new()
    {
        ["lambdas"] = permit => modelBuilder => Annotate(
            SecretValue(modelBuilder).HasConversion(v => Encrypt(v), v => Decrypt(v)), permit),
        ["instance"] = permit => modelBuilder => Annotate(
            SecretValue(modelBuilder).HasConversion(new ValueConverter<string, string>(v => Encrypt(v), v => Decrypt(v))),
            permit),
        ["class"] = permit => modelBuilder => Annotate(SecretValue(modelBuilder).HasConversion<RotConverter>(), permit),
        ["generic-class"] = permit => modelBuilder => Annotate(SecretValue(modelBuilder).HasConversion<RotConverter>(), permit),
        ["conventions"] = permit => modelBuilder =>
        {
            SecretValue(modelBuilder);
            if (permit is true)
            {
                modelBuilder.Entity<Secret>().Property(e => e.Value).HasAnnotation(Annotation, true);
                modelBuilder.Entity<Secret>().Property(e => e.Other).HasAnnotation(Annotation, true);
            }
        },
        ["compose-with"] = permit => modelBuilder => Annotate(
            SecretValue(modelBuilder).HasConversion(
                new ValueConverter<string, string>(v => Encrypt(v), v => Decrypt(v))
                    .ComposeWith(new StringToBytesConverter(Encoding.UTF8).ComposeWith(new BytesToStringConverter()))),
            permit),
        ["key"] = permit => modelBuilder =>
        {
            var key = modelBuilder.Entity<KeyedBySecret>().Property(e => e.Id).HasConversion<RotConverter>();
            Annotate(key, permit);
        },
        ["foreign-key"] = permit => modelBuilder =>
        {
            modelBuilder.Entity<Parent>().Property(e => e.Id).HasConversion<RotConverter>();
            modelBuilder.Entity<Child>().HasOne(e => e.Parent).WithMany().HasForeignKey(e => e.ParentId);
            Annotate(modelBuilder.Entity<Parent>().Property(e => e.Id), permit);
            Annotate(modelBuilder.Entity<Child>().Property(e => e.ParentId), permit);
        },
        ["nullable"] = permit => modelBuilder => Annotate(
            modelBuilder.Entity<NullableSecret>().Property(e => e.Value).HasConversion<RotConverter>(), permit),
        ["owned"] = permit => modelBuilder =>
        {
            modelBuilder.Entity<Owner>().OwnsOne<Inner>(
                e => e.Inner,
                b => { Annotate(b.Property(i => i.Value).HasConversion<RotConverter>(), permit); });
        },
        ["complex"] = permit => modelBuilder =>
        {
            modelBuilder.Entity<Holder>().ComplexProperty<Address>(
                e => e.Where,
                b =>
                {
                    var property = b.Property(i => i.Street).HasConversion<RotConverter>();
                    if (permit is true)
                        property.HasAnnotation(Annotation, true);
                });
        },
        ["element"] = permit => modelBuilder =>
        {
            var tags = modelBuilder.Entity<Tagged>().PrimitiveCollection(e => e.Tags);
            tags.ElementType().HasConversion<RotConverter>();
            if (permit is true)
                tags.HasAnnotation(Annotation, true);
        },
        ["shadow"] = permit => modelBuilder => Annotate(
            modelBuilder.Entity<Secret>().Property<string>("Hidden").HasConversion<RotConverter>(), permit),
        ["base-class"] = permit => modelBuilder =>
        {
            modelBuilder.Entity<Base>().Property(e => e.Value).HasConversion<RotConverter>();
            modelBuilder.Entity<Derived>();
            Annotate(modelBuilder.Entity<Base>().Property(e => e.Value), permit);
        },
        ["derived-class"] = permit => modelBuilder =>
        {
            modelBuilder.Entity<Base>();
            Annotate(modelBuilder.Entity<Derived>().Property(e => e.Extra).HasConversion<RotConverter>(), permit);
        },
    };

    // ---- helpers -----------------------------------------------------------------------------

    private static PropertyBuilder<string> SecretValue(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Secret>().Property(e => e.Id).ValueGeneratedNever();
        return modelBuilder.Entity<Secret>().Property(e => e.Value);
    }

    private static void ConfigureSecret(ModelBuilder modelBuilder, object? permission)
    {
        var property = SecretValue(modelBuilder).HasConversion(v => Encrypt(v), v => Decrypt(v));
        if (permission is not null)
            property.HasAnnotation(Annotation, permission);
    }

    private static void ComplexConverter(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Holder>().ComplexProperty<Address>(
            e => e.Where,
            b => { b.Property(i => i.Street).HasConversion<RotConverter>(); });

    private static void Annotate<T>(PropertyBuilder<T> builder, bool? permit)
    {
        if (permit is true)
            builder.HasAnnotation(Annotation, true);
    }

    private static string Encrypt(string v) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(v.Reverse().ToArray())));

    private static string Decrypt(string v) =>
        new(Encoding.UTF8.GetString(Convert.FromBase64String(v)).Reverse().ToArray());

    private static Task Use(DbContext context, string firstUse) => firstUse switch
    {
        "query" => context.Set<Secret>().ToListAsync(),
        "add" => Task.Run(() => context.Add(new Secret { Id = 1, Value = PlainText })),
        "save" => context.SaveChangesAsync(),
        "ensure-created" => context.Database.EnsureCreatedAsync(),
        "can-connect" => context.Database.CanConnectAsync(),
        "ensure-deleted" => context.Database.EnsureDeletedAsync(),
        "begin-transaction" => context.Database.BeginTransactionAsync(),
        "read-by-key" => context.Database.ReadJsonColdStoreAsync<Secret>(1),
        "scan" => context.Database.ScanJsonColdStoreAsync<Secret>(),
        "read-by-index" => context.Database.ReadJsonColdStoreIndexAsync<Secret>("Value", PlainText),
        "rebuild-indexes" => context.Database.RebuildJsonColdStoreIndexesAsync<Secret>(),
        "verify" => context.Database.VerifyJsonColdStoreAsync(),
        "repair" => context.Database.RepairJsonColdStoreAsync(),
        "snapshot" => context.Database.CreateJsonColdStoreSnapshotAsync(),
        "diagnostics" => context.Database.GetJsonColdStoreDiagnosticsAsync(),
        "entry" => Task.Run(() => context.Entry(new Secret())),
        _ => throw new ArgumentOutOfRangeException(nameof(firstUse)),
    };

    private static Action<ModelConfigurationBuilder>? Conventions(string way) =>
        way == "conventions" ? configuration => configuration.Properties<string>().HaveConversion<RotConverter>() : null;

    private static ModelContext Context(
        string directory,
        string key,
        Action<ModelBuilder> build,
        Action<ModelConfigurationBuilder>? conventions = null)
    {
        var builder = new DbContextOptionsBuilder<ModelContext>();
        builder.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
        builder.ReplaceService<IModelCacheKeyFactory, KeyFactory>();
        builder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return new ModelContext(builder.Options, key, build, conventions);
    }

    private static IModel BuildUnvalidatedModel(string directory, Action<ModelBuilder> build)
    {
        using var context = Context(directory, "unvalidated", _ => { });
        var conventions = context.GetService<IConventionSetBuilder>().CreateConventionSet();
        var modelBuilder = new ModelBuilder(conventions);
        build(modelBuilder);
        return modelBuilder.FinalizeModel();
    }

    private static string AllText(string directory)
    {
        if (!Directory.Exists(directory))
            return string.Empty;

        var text = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            text.Append(File.ReadAllText(file));
        return text.ToString();
    }

    private static string TestDirectory(string name) =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);

    private sealed class KeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((ModelContext)context).Key, designTime);
    }

    private sealed class ModelContext(
        DbContextOptions<ModelContext> options,
        string key,
        Action<ModelBuilder> build,
        Action<ModelConfigurationBuilder>? conventions) : DbContext(options)
    {
        public string Key { get; } = key;

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
            conventions?.Invoke(configurationBuilder);

        protected override void OnModelCreating(ModelBuilder modelBuilder) => build(modelBuilder);
    }

    private sealed class RotConverter : ValueConverter<string, string>
    {
        public RotConverter() : base(v => new string(v.Reverse().ToArray()), v => new string(v.Reverse().ToArray()))
        {
        }
    }

    // Only the mapping of a text has the converter: no property of the model names it.
    private sealed class RotMappingSource(TypeMappingSourceDependencies dependencies) : TypeMappingSource(dependencies)
    {
        protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo) =>
            mappingInfo.ClrType is { } type
                ? new RotMapping(type, type == typeof(string) ? new RotConverter() : null)
                : null;
    }

    private sealed class RotMapping : CoreTypeMapping
    {
        public RotMapping(Type type, ValueConverter? converter)
            : base(new CoreTypeMappingParameters(type, converter))
        {
        }

        private RotMapping(CoreTypeMappingParameters parameters)
            : base(parameters)
        {
        }

        public override CoreTypeMapping WithComposedConverter(
            ValueConverter? converter,
            ValueComparer? comparer = null,
            ValueComparer? keyComparer = null,
            CoreTypeMapping? elementMapping = null,
            Microsoft.EntityFrameworkCore.Storage.Json.JsonValueReaderWriter? jsonValueReaderWriter = null) =>
            new RotMapping(Parameters.WithComposedConverter(
                converter, comparer, keyComparer, elementMapping, jsonValueReaderWriter));

        protected override CoreTypeMapping Clone(CoreTypeMappingParameters parameters) => new RotMapping(parameters);
    }

    private sealed class DerivedFromBuiltIn : EnumToStringConverter<Hue>
    {
    }

    private enum Hue { Red, Green }

    private sealed class Secret
    {
        public int Id { get; set; }
        public string Value { get; set; } = string.Empty;
        public string Other { get; set; } = string.Empty;
    }

    private sealed class Note
    {
        public int Id { get; set; }
        public string Text { get; set; } = string.Empty;
        public Hue Color { get; set; }
        public Hue Shade { get; set; }
    }

    private sealed class KeyedBySecret { public string Id { get; set; } = string.Empty; }
    private sealed class Parent { public string Id { get; set; } = string.Empty; }
    private sealed class Child { public int Id { get; set; } public string ParentId { get; set; } = string.Empty; public Parent? Parent { get; set; } }
    private sealed class NullableSecret { public int Id { get; set; } public string? Value { get; set; } }
    private sealed class Owner { public int Id { get; set; } public Inner Inner { get; set; } = new(); }
    private sealed class Inner { public string Value { get; set; } = string.Empty; }
    private sealed class Holder { public int Id { get; set; } public Address Where { get; set; } = new(); }
    private sealed class Address { public string Street { get; set; } = string.Empty; }
    private sealed class Tagged { public int Id { get; set; } public List<string> Tags { get; set; } = []; }
    private class Base { public int Id { get; set; } public string Value { get; set; } = string.Empty; }
    private sealed class Derived : Base { public string Extra { get; set; } = string.Empty; }
}
