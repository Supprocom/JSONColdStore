using System.Text.Json;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreModelChangeTests
{
    [Fact]
    public void AnAddedPropertyReadsAsItsDefaultAndASaveWritesIt()
    {
        var root = NewDirectory();
        Seed<BaseContext>(root, new Widget { Id = 1, Name = "a" });

        using (var context = Open<ExtraContext>(root))
        {
            var widget = context.Widgets.Single(w => w.Id == 1);
            Assert.Null(widget.Extra);
            widget.Extra = "added";
            context.SaveChanges();
        }

        Assert.Contains("\"Extra\"", File.ReadAllText(RecordFile(root, 1)));
        using var verify = Open<ExtraContext>(root);
        Assert.Equal("added", verify.Widgets.Single(w => w.Id == 1).Extra);
    }

    [Fact]
    public void ARemovedPropertyStillReadsAndTheNextSaveKeepsTheField()
    {
        var root = NewDirectory();
        Seed<ExtraContext>(root, new Widget { Id = 1, Name = "a", Extra = "old" });
        Assert.Contains("\"Extra\"", File.ReadAllText(RecordFile(root, 1)));

        using (var context = Open<BaseContext>(root))
        {
            var widget = context.Widgets.Single(w => w.Id == 1);
            Assert.Equal("a", widget.Name);
            widget.Name = "b";
            context.SaveChanges();
        }

        Assert.Contains("\"Extra\"", File.ReadAllText(RecordFile(root, 1)));
        using var again = Open<ExtraContext>(root);
        Assert.Equal("old", again.Widgets.Single(w => w.Id == 1).Extra);
    }

    [Fact]
    public async Task AWidenedIntegerPropertyStillReads()
    {
        var root = NewDirectory();
        Seed<BaseContext>(root, new Widget { Id = 1, Name = "a", Amount = 5 });
        await RecordAmountAsIntAsync(root);

        using var context = Open<BaseContext>(root);

        Assert.Equal(5L, context.Widgets.Single(w => w.Id == 1).Amount);
    }

    [Fact]
    public void ANewIndexAnswersAQueryOnceTheFirstSaveHasBuiltIt()
    {
        var root = NewDirectory();
        Seed<BaseContext>(root, new Widget { Id = 1, Name = "a" }, new Widget { Id = 2, Name = "b" });

        using (var reader = Open<IndexedContext>(root))
        {
            var exception = Assert.Throws<NotSupportedException>(
                () => reader.Widgets.Where(w => w.Name == "b").ToList());
            Assert.Contains("isn't built yet", exception.Message);
        }

        Assert.False(File.Exists(IndexFile(root)));

        using (var writer = Open<IndexedContext>(root))
        {
            writer.Widgets.Add(new Widget { Id = 3, Name = "b" });
            writer.SaveChanges();
        }

        Assert.True(File.Exists(IndexFile(root)));
        using var verify = Open<IndexedContext>(root);
        Assert.Equal([2, 3], verify.Widgets.Where(w => w.Name == "b").Select(w => w.Id).ToArray().Order().ToArray());
    }

    [Fact]
    public void ANewUniqueIndexOverDuplicateValuesNamesTheIndexAndRecords()
    {
        var root = NewDirectory();
        Seed<BaseContext>(
            root,
            new Widget { Id = 1, Name = "same" },
            new Widget { Id = 2, Name = "same" },
            new Widget { Id = 3, Name = "other" });

        using var context = Open<UniqueContext>(root);
        context.Widgets.Add(new Widget { Id = 4, Name = "fresh" });
        var error = Assert.Throws<InvalidDataException>(() => context.SaveChanges());

        Assert.Contains("Name", error.Message);
        Assert.Contains("1, 2", error.Message);
        Assert.False(File.Exists(RecordFile(root, 4)));
    }

    [Fact]
    public void ARemovedIndexHasItsFileDeletedByTheNextSave()
    {
        var root = NewDirectory();
        Seed<IndexedContext>(root, new Widget { Id = 1, Name = "a" });
        Assert.True(File.Exists(IndexFile(root)));

        using (var context = Open<BaseContext>(root))
        {
            context.Widgets.Single(w => w.Id == 1).Name = "b";
            context.SaveChanges();
        }

        Assert.False(File.Exists(IndexFile(root)));
    }

    [Fact]
    public void AReaderOnAChangedModelCreatesAndChangesNothing()
    {
        var root = NewDirectory();
        Seed<BaseContext>(root, new Widget { Id = 1, Name = "a" });
        var before = Snapshot(root);

        using (var context = Open<IndexedContext>(root))
        {
            var notBuilt = Assert.Throws<NotSupportedException>(() => context.Widgets.Where(w => w.Name == "a").ToList());
            Assert.Contains("isn't built yet", notBuilt.Message);

            // No filter uses an index, so this needs an explicit scan whether or not an index is built yet.
            var exception = Assert.Throws<NotSupportedException>(() => context.Widgets.ToList());
            Assert.Contains("full scan", exception.Message);
        }

        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void TheModelFileReflectsTheNewModelAfterTheFirstSave()
    {
        var root = NewDirectory();
        Seed<BaseContext>(root, new Widget { Id = 1, Name = "a" });
        Assert.Empty(ModelIndexes(root));

        using (var context = Open<UniqueContext>(root))
        {
            context.Widgets.Add(new Widget { Id = 2, Name = "b" });
            context.SaveChanges();
        }

        var index = Assert.Single(ModelIndexes(root));
        Assert.True(index.GetProperty("isUnique").GetBoolean());
        Assert.Equal("Name", index.GetProperty("propertyNames")[0].GetString());
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
    }

    private static List<JsonElement> ModelIndexes(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "_model.json")));
        return document.RootElement.GetProperty("model").GetProperty("entities")[0]
            .GetProperty("indexes").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static async Task RecordAmountAsIntAsync(string root)
    {
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var catalog = new JsonColdStoreModelCatalog(options, protectDocument: false);
        var stored = (await catalog.ReadStoredAsync())!;
        var snapshot = stored.Model with
        {
            Entities = [.. stored.Model.Entities.Select(entity => entity with
            {
                Properties = [.. entity.Properties.Select(property =>
                    property.Name == "Amount" ? property with { ClrTypeName = typeof(int).FullName! } : property)],
            })],
        };
        await File.WriteAllBytesAsync(Path.Combine(root, "_model.json"), catalog.CreateDocumentBytes(snapshot, stored.CreatedAt));
    }

    private static string[] Snapshot(string root) =>
        Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => path + "|" + (File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string EntityDirectory(string root)
    {
        using var context = Open<BaseContext>(NewDirectory());
        var name = JsonColdStoreModelDescriptor.Create(context).FindEntity(typeof(Widget)).EntityName;
        return Path.Combine(root, "entities", JsonColdStoreNameEncoder.EncodePathSegment(name));
    }

    private static string RecordFile(string root, int id) =>
        Path.Combine(EntityDirectory(root), "records", id + ".json");

    private static string IndexFile(string root) =>
        Path.Combine(EntityDirectory(root), "indexes", JsonColdStoreNameEncoder.EncodePathSegment("Name") + ".json");

    private static string NewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-modelchange-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Seed<TContext>(string root, params Widget[] widgets)
        where TContext : WidgetContext
    {
        using var context = Open<TContext>(root);
        context.Database.EnsureCreated();
        context.Widgets.AddRange(widgets);
        context.SaveChanges();
    }

    private static TContext Open<TContext>(string root)
        where TContext : WidgetContext
    {
        var builder = new DbContextOptionsBuilder<TContext>();
        builder.UseJsonColdStoreDatabase(root, store => store.UseFsyncOnWrite(false));
        return (TContext)Activator.CreateInstance(typeof(TContext), builder.Options)!;
    }

    private abstract class WidgetContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Widget> Widgets => Set<Widget>();

        protected abstract void Configure(EntityTypeBuilder<Widget> widget);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Widget>(widget =>
            {
                widget.HasKey(value => value.Id);
                widget.Property(value => value.Id).ValueGeneratedNever();
                Configure(widget);
            });
        }
    }

    private sealed class BaseContext(DbContextOptions<BaseContext> options) : WidgetContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Widget> widget) => widget.Ignore(value => value.Extra);
    }

    private sealed class ExtraContext(DbContextOptions<ExtraContext> options) : WidgetContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Widget> widget)
        {
        }
    }

    private sealed class IndexedContext(DbContextOptions<IndexedContext> options) : WidgetContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Widget> widget)
        {
            widget.Ignore(value => value.Extra);
            widget.HasIndex(value => value.Name);
        }
    }

    private sealed class UniqueContext(DbContextOptions<UniqueContext> options) : WidgetContext(options)
    {
        protected override void Configure(EntityTypeBuilder<Widget> widget)
        {
            widget.Ignore(value => value.Extra);
            widget.HasIndex(value => value.Name).IsUnique();
        }
    }

    private sealed class Widget
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Extra { get; set; }

        public long Amount { get; set; }
    }
}
