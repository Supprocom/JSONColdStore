using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JSONColdStore.Tests;

/// <summary>Value converters are applied to stored values, and values stored before are converted once.</summary>
public sealed class JsonColdStoreAppliedConverterTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "applied-" + Guid.NewGuid().ToString("N")[..10]);

    private readonly List<string> _log = [];

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Fact]
    public async Task TheFilesHoldTheConvertedValueAndTheAppReadsItsOwn()
    {
        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("a", "open words"));
            await context.SaveChangesAsync();
        }

        Assert.DoesNotContain("open words", AllText());
        Assert.Contains("sdrow nepo", AllText());

        await using var read = NewContext(Mode.Converted);
        Assert.Equal("open words", (await read.Notes.FindAsync(new Code("a")))!.Text);
        Assert.Equal("a", (await read.Notes.SingleAsync(n => n.Text == "open words")).Id.Value);
    }

    [Fact]
    public async Task NullIsStoredAsNull()
    {
        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("a", "x", optional: null));
            await context.SaveChangesAsync();
        }

        await using var read = NewContext(Mode.Converted);
        Assert.Null((await read.Notes.SingleAsync()).Optional);
    }

    [Fact]
    public async Task TheMarkKeepsTheValuesAsTheyAre()
    {
        await using (var context = NewContext(Mode.Marked))
        {
            context.Add(Sample("a", "open words"));
            await context.SaveChangesAsync();
        }

        Assert.Contains("open words", AllText());
    }

    // A marked model writes what 0.2.0 wrote with the converter ignored: the model value.
    [Fact]
    public async Task ValuesStoredBeforeAreReadAsTheyAreAndConvertedAtTheFirstSave()
    {
        await SeedUnconverted();

        await using (var context = NewContext(Mode.Converted))
        {
            Assert.Equal("first words", (await context.Notes.FindAsync(new Code("a")))!.Text);
            Assert.Equal("b", (await context.Notes.SingleAsync(n => n.Text == "second words")).Id.Value);
        }

        Assert.Contains("first words", AllText());

        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("c", "third words"));
            await context.SaveChangesAsync();
        }

        await AssertConverted("a", "b", "c");
    }

    [Fact]
    public async Task AStopAfterEveryStepOfTheConversionIsFinishedAtTheNextOpen()
    {
        await SeedUnconverted();
        var seed = _root + "-seed";
        CopyDirectory(_root, seed);
        try
        {
            var steps = int.MaxValue;
            for (var done = 0; done <= steps; done++)
            {
                Directory.Delete(_root, true);
                CopyDirectory(seed, _root);
                var options = new JsonColdStoreOptionsBuilder(_root).UseFsyncOnWrite(false).Build();
                await using (var context = NewContext(Mode.Converted))
                await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
                {
                    var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context));
                    var batch = await store.BuildConversionBatchAsync(CancellationToken.None);
                    var entry = await session.Records.Journal.StageAsync(batch!);
                    steps = entry.Manifest.Operations.Length;
                    // As a kill leaves it: the manifest is there and the first steps are applied.
                    foreach (var operation in entry.Manifest.Operations.Take(done))
                    {
                        var target = Path.Combine([_root, .. operation.Target]);
                        if (operation.Action != JsonColdStoreJournal.PublishAction)
                        {
                            File.Delete(target);
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(Path.Combine([_root, .. operation.Staged!]), target, overwrite: true);
                    }
                }

                await using (var context = NewContext(Mode.Converted))
                {
                    context.Add(Sample("c", "third words"));
                    await context.SaveChangesAsync();
                }

                await AssertConverted("a", "b", "c");
            }
        }
        finally
        {
            Directory.Delete(seed, true);
        }
    }

    [Fact]
    public async Task TwoKeysThatBecomeOneStopTheConversionAndNothingChanges()
    {
        await using (var context = NewContext(Mode.Marked))
        {
            context.Add(Sample("x", "one"));
            context.Add(Sample("X", "two"));
            await context.SaveChangesAsync();
        }

        var before = Files();
        await using var converting = NewContext(Mode.UpperKey);
        converting.Add(Sample("y", "three"));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => converting.SaveChangesAsync());

        Assert.Contains("Value = x", exception.ToString());
        Assert.Contains("Value = X", exception.ToString());
        Assert.Contains("one key", exception.ToString());
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task AFailingConverterNamesTypePropertyAndKeyAndNothingIsSaved()
    {
        await using var context = NewContext(Mode.Failing);
        context.Add(Sample("good", "fine"));
        context.Add(Sample("bad", "boom"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("Note.Text", exception.ToString());
        Assert.Contains("bad", exception.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "entities"))
            && Directory.EnumerateFiles(Path.Combine(_root, "entities"), "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task AConverterThatGivesAnotherValueEachTimeIsRefusedOnAKey()
    {
        await using var context = NewContext(Mode.RandomKey);
        context.Add(Sample("a", "x"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("another value each time", exception.ToString());
    }

    [Fact]
    public async Task OnlyAStoreWithConvertedValuesGetsTheHigherFormatVersion()
    {
        await SeedUnconverted();
        Assert.Equal(1, ModelFormatVersion());

        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("c", "third words"));
            await context.SaveChangesAsync();
        }

        Assert.Equal(2, ModelFormatVersion());
    }

    // The conversion and the one-time rebuild of the indexes both write the store file, in one save.
    [Fact]
    public async Task AnOldStoreWhoseConversionNeedsExactNamesKeepsTheirFormatVersion()
    {
        await using (var context = NewContext(Mode.Marked))
        {
            context.Add(Sample("long", "first words"));
            await context.SaveChangesAsync();
        }

        var catalog = new JsonColdStoreCatalog(new JsonColdStoreOptionsBuilder(_root).UseFsyncOnWrite(false).Build());
        var written = await catalog.LoadAndValidateAsync();
        await catalog.WriteMetadataAsync(
            written with { ProviderVersion = "0.1.3", FormatVersion = JsonColdStoreCatalog.CurrentFormatVersion },
            CancellationToken.None);

        await using (var context = NewContext(Mode.LongKey))
        {
            context.Add(Sample("b", "second words"));
            await context.SaveChangesAsync();
        }

        var metadata = await catalog.LoadAndValidateAsync();
        Assert.NotNull(metadata.IndexesRebuiltAt);
        Assert.Equal(JsonColdStoreCatalog.ExactNamesFormatVersion, metadata.FormatVersion);
        await using var read = NewContext(Mode.LongKey);
        Assert.Equal("first words", (await read.Notes.FindAsync(new Code("long")))!.Text);
    }

    [Fact]
    public async Task WithoutTheModelFileNothingIsChangedUntilTheModelSaysWhatIsStored()
    {
        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("a", "first words"));
            await context.SaveChangesAsync();
        }

        File.Delete(Path.Combine(_root, "_model.json"));
        var before = Files();
        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("b", "second words"));
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            Assert.Contains("_model.json is missing", exception.ToString());
            Assert.Contains("Note.Text", exception.ToString());
            await Assert.ThrowsAnyAsync<Exception>(() => context.Notes.ToListAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => context.Database.EnsureCreatedAsync());
        }

        Assert.Equal(before, Files());
        Assert.False(File.Exists(Path.Combine(_root, "_model.json")));

        await using (var context = NewContext(Mode.StatedConverted))
        {
            context.Add(Sample("b", "second words"));
            await context.SaveChangesAsync();
        }

        await AssertConverted("a", "b");
    }

    [Fact]
    public async Task AfterAFailedConversionInATransactionTheNextSaveWritesNothingEither()
    {
        await using (var context = NewContext(Mode.Marked))
        {
            context.Add(Sample("x", "one"));
            context.Add(Sample("X", "two"));
            await context.SaveChangesAsync();
        }

        var before = Files();
        await using var converting = NewContext(Mode.UpperKey);
        await using var transaction = await converting.Database.BeginTransactionAsync();
        converting.Add(Sample("y", "three"));

        await Assert.ThrowsAnyAsync<Exception>(() => converting.SaveChangesAsync());
        var second = await Assert.ThrowsAnyAsync<Exception>(() => converting.SaveChangesAsync());

        Assert.Contains("one key", second.ToString());
        await transaction.CommitAsync();
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task AReadThatDecidedBeforeAConversionIsRepeatedWithTheNewAnswer()
    {
        await SeedUnconverted();
        var options = new JsonColdStoreOptionsBuilder(_root).UseFsyncOnWrite(false).Build();
        var attempts = 0;

        var text = await JsonColdStoreCommitSequence.ReadConsistentAsync(
            options,
            async token =>
            {
                attempts++;
                await using var context = NewContext(Mode.Converted);
                var descriptor = JsonColdStoreModelDescriptor.Create(context);
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                    options, acquireWriterLock: false, token);
                var store = new JsonColdStoreEntityRecordStore(session, descriptor);
                if (attempts == 1)
                {
                    await using var writer = NewContext(Mode.Converted);
                    writer.Add(Sample("c", "third words"));
                    await writer.SaveChangesAsync(token);
                }

                return (await store.ReadEntityAsync<Note>(new Code("a"), token))?.Text;
            },
            CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal("first words", text);
    }

    [Fact]
    public async Task AConverterThatGivesAnotherValueEachTimeIsRefusedOnAnOrdinaryIndex()
    {
        await using var context = NewContext(Mode.RandomText);
        context.Add(Sample("a", "x"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("another value each time", exception.ToString());
        Assert.Contains("Remove the key or index", exception.ToString());
    }

    [Fact]
    public async Task AFailingConverterOnAUniqueIndexNamesTheKey()
    {
        await using var context = NewContext(Mode.FailingUnique);
        context.Add(Sample("bad", "boom"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("Note.Text", exception.ToString());
        Assert.Contains("with key (", exception.ToString());
        Assert.Contains("bad", exception.ToString());
    }

    [Fact]
    public async Task ReadableCopiesInSnapshotsAreNamedInAWarning()
    {
        await SeedUnconverted();
        await using (var context = NewContext(Mode.Marked))
        {
            await context.Database.CreateJsonColdStoreSnapshotAsync();
        }

        await using (var context = NewContext(Mode.Converted))
        {
            context.Add(Sample("c", "third words"));
            await context.SaveChangesAsync();
        }

        var warning = Assert.Single(_log, line => line.Contains("still hold them as they were"));
        Assert.Contains("2 record files", warning);
        Assert.Contains("_snapshots", warning);
    }

    private string ModelFile() => File.ReadAllText(Path.Combine(_root, "_model.json"));

    private int ModelFormatVersion()
    {
        using var model = System.Text.Json.JsonDocument.Parse(ModelFile());
        return model.RootElement.GetProperty("formatVersion").GetInt32();
    }

    private async Task SeedUnconverted()
    {
        await using var context = NewContext(Mode.Marked);
        context.Add(Sample("a", "first words"));
        context.Add(Sample("b", "second words"));
        await context.SaveChangesAsync();
    }

    private async Task AssertConverted(params string[] ids)
    {
        var text = AllText();
        Assert.DoesNotContain("first words", text);
        Assert.DoesNotContain("second words", text);
        await using var context = NewContext(Mode.Converted);
        var notes = await context.Notes.ToListAsync();
        Assert.Equal(ids, notes.Select(n => n.Id.Value).Order(StringComparer.Ordinal));
        foreach (var note in notes)
        {
            Assert.Equal(note.Id.Value, (await context.Notes.SingleAsync(n => n.Text == note.Text)).Id.Value);
            Assert.NotNull(await context.Notes.FindAsync(note.Id));
        }

        Assert.Empty(Directory.Exists(Path.Combine(_root, "_transactions", "pending"))
            ? Directory.GetFiles(Path.Combine(_root, "_transactions", "pending"))
            : []);
    }

    private static Note Sample(string id, string text, string? optional = "o") =>
        new() { Id = new Code(id), Text = text, Optional = optional };

    // Every file the store holds, apart from the event log.
    private string AllText() => string.Join("\n", Files().Values);

    private SortedDictionary<string, string> Files()
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var folder in new[] { "entities" })
        {
            var path = Path.Combine(_root, folder);
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(_root, file)] = File.ReadAllText(file);
        }

        return files;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }

    private NoteContext NewContext(Mode mode)
    {
        var options = new DbContextOptionsBuilder<NoteContext>()
            .UseJsonColdStoreDatabase(
                _root,
                store => store.UseFsyncOnWrite(false).UseSnapshots(true, TimeSpan.FromHours(1), 3)
                    .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .LogTo(_log.Add, Microsoft.Extensions.Logging.LogLevel.Warning)
            .EnableSensitiveDataLogging()
            .ReplaceService<IModelCacheKeyFactory, ModeKeyFactory>()
            .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        return new NoteContext(options, mode);
    }

    public enum Mode { Converted, Marked, UpperKey, Failing, RandomKey, StatedConverted, RandomText, FailingUnique, LongKey }

    public sealed record Code(string Value);

    public sealed class Note
    {
        public Code Id { get; set; } = new("");
        public string Text { get; set; } = "";
        public string? Optional { get; set; }
    }

    private sealed class ModeKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((NoteContext)context).Mode, designTime);
    }

    public sealed class NoteContext(DbContextOptions<NoteContext> options, Mode mode) : DbContext(options)
    {
        public Mode Mode { get; } = mode;

        public DbSet<Note> Notes => Set<Note>();

        private static string Reverse(string value) => new(value.Reverse().ToArray());

        private static string Fail(string value) =>
            value == "boom" ? throw new FormatException("no") : value;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var note = modelBuilder.Entity<Note>();
            var id = note.Property(n => n.Id);
            var text = note.Property(n => n.Text);
            var optional = note.Property(n => n.Optional);
            var index = note.HasIndex(n => n.Text);
            if (Mode == Mode.FailingUnique)
                index.IsUnique();

            var idConverter = Mode switch
            {
                Mode.UpperKey => new ValueConverter<Code, string>(c => c.Value.ToUpperInvariant(), v => new Code(v)),
                // One key becomes longer than a file name can be.
                Mode.LongKey => new ValueConverter<Code, string>(
                    c => c.Value == "long" ? new string('k', 300) : c.Value,
                    v => new Code(v.Length == 300 ? "long" : v)),
                Mode.RandomKey => new ValueConverter<Code, string>(
                    c => c.Value + Guid.NewGuid().ToString("N"), v => new Code(v)),
                _ => new ValueConverter<Code, string>(c => c.Value, v => new Code(v)),
            };
            id.HasConversion(idConverter);
            if (Mode is Mode.Failing or Mode.FailingUnique)
                text.HasConversion(v => Fail(v), v => v);
            else if (Mode == Mode.RandomText)
                text.HasConversion(v => v + Guid.NewGuid().ToString("N"), v => v.Substring(0, v.Length - 32));
            else
                text.HasConversion(v => Reverse(v), v => Reverse(v));
            optional.HasConversion(v => Reverse(v!), v => Reverse(v));

            if (Mode == Mode.StatedConverted)
            {
                id.HasAnnotation("JSONColdStore:StoredValuesConverted", true);
                text.HasAnnotation("JSONColdStore:StoredValuesConverted", true);
                optional.HasAnnotation("JSONColdStore:StoredValuesConverted", true);
            }

            if (Mode == Mode.Marked)
            {
                id.HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
                text.HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
                optional.HasAnnotation("JSONColdStore:StoreWithoutConverter", true);
            }
        }
    }
}
