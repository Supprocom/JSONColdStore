using System.Text;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStorePlainRecordTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "jsoncoldstore-tests",
        "plain-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task DefaultWriteProducesIndentedPlainJsonFile()
    {
        var options = Options();
        await SeedAsync(options, new Note { Id = 1, Title = "café", Count = 3 });

        var path = PlainPath(1);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(EnvelopePath(1)));

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.False(bytes.AsSpan().IndexOf("JCS1"u8) >= 0);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain('\r', text);
        Assert.Contains("\n  \"Title\": \"café\"", text);

        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(1, document.RootElement.GetProperty("Id").GetInt32());
        Assert.Equal("café", document.RootElement.GetProperty("Title").GetString());
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "_transactions", "staged")));
    }

    [Fact]
    public async Task LargeRecordIsStillPlainText()
    {
        var options = Options();
        var title = new string('x', 10 * 1024);
        await SeedAsync(options, new Note { Id = 1, Title = title });

        var bytes = await File.ReadAllBytesAsync(PlainPath(1));
        Assert.True(bytes.Length > title.Length);
        Assert.Contains(title, Encoding.UTF8.GetString(bytes));
        Assert.False(File.Exists(EnvelopePath(1)));
        Assert.Equal(title, (await FindAsync(options, 1))!.Title);
    }

    [Theory]
    [InlineData("compression-auto")]
    [InlineData("compression-brotli")]
    [InlineData("checksums")]
    [InlineData("encryption")]
    public async Task EnvelopeFeaturesKeepTheEnvelopeFile(string feature)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var options = Options(store =>
        {
            switch (feature)
            {
                case "compression-auto":
                    store.UseCompression(JsonColdStoreCompression.Auto);
                    break;
                case "compression-brotli":
                    store.UseCompression(JsonColdStoreCompression.Brotli);
                    break;
                case "checksums":
                    store.UseChecksums();
                    break;
                default:
                    store.UseEncryptionKey(key);
                    break;
            }
        });

        await SeedAsync(options, new Note { Id = 1, Title = "enveloped" });

        Assert.True(File.Exists(EnvelopePath(1)));
        Assert.False(File.Exists(PlainPath(1)));
        Assert.True(JsonColdStorePayloadCodec.IsEnvelope(await File.ReadAllBytesAsync(EnvelopePath(1))));
        Assert.Equal("enveloped", (await FindAsync(options, 1))!.Title);
    }

    [Fact]
    public async Task EnvelopeRecordsAreReadableAfterSwitchingToDefaultAndRewriteLeavesOnlyJson()
    {
        var envelopeOptions = Options(store => store.UseChecksums());
        await SeedAsync(
            envelopeOptions,
            new Note { Id = 1, Title = "one" },
            new Note { Id = 2, Title = "two" });
        Assert.True(File.Exists(EnvelopePath(1)));

        var plainOptions = Options();
        Assert.Equal("one", (await FindAsync(plainOptions, 1))!.Title);

        await using (var context = new NoteContext(plainOptions))
        {
            var note = await context.Notes.SingleAsync(item => item.Id == 1);
            note.Title = "one rewritten";
            await context.SaveChangesAsync();
        }

        Assert.True(File.Exists(PlainPath(1)));
        Assert.False(File.Exists(EnvelopePath(1)));
        Assert.True(File.Exists(EnvelopePath(2)));
        Assert.False(File.Exists(PlainPath(2)));
        Assert.Equal("one rewritten", (await FindAsync(plainOptions, 1))!.Title);
        Assert.Equal("two", (await FindAsync(plainOptions, 2))!.Title);
    }

    [Fact]
    public async Task PlainRecordsRewrittenWithEnvelopeFeaturesLeaveOnlyTheEnvelope()
    {
        var plainOptions = Options();
        await SeedAsync(plainOptions, new Note { Id = 1, Title = "one" });
        Assert.True(File.Exists(PlainPath(1)));

        var envelopeOptions = Options(store => store.UseCompression(JsonColdStoreCompression.Brotli));
        await using (var context = new NoteContext(envelopeOptions))
        {
            var note = await context.Notes.SingleAsync(item => item.Id == 1);
            note.Title = "one rewritten";
            await context.SaveChangesAsync();
        }

        Assert.True(File.Exists(EnvelopePath(1)));
        Assert.False(File.Exists(PlainPath(1)));
        Assert.Equal("one rewritten", (await FindAsync(envelopeOptions, 1))!.Title);
    }

    [Fact]
    public async Task DeletingARecordRemovesWhicheverFileHoldsIt()
    {
        var envelopeOptions = Options(store => store.UseChecksums());
        await SeedAsync(envelopeOptions, new Note { Id = 1, Title = "one" });

        var plainOptions = Options();
        await using (var context = new NoteContext(plainOptions))
        {
            context.Notes.Remove(await context.Notes.SingleAsync(item => item.Id == 1));
            await context.SaveChangesAsync();
        }

        Assert.False(File.Exists(PlainPath(1)));
        Assert.False(File.Exists(EnvelopePath(1)));
    }

    [Fact]
    public async Task ScansReadPlainAndEnvelopeRecordsTogether()
    {
        await SeedAsync(
            Options(store => store.UseChecksums()),
            new Note { Id = 1, Title = "envelope" });
        var plainOptions = Options(store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        await SeedAsync(plainOptions, new Note { Id = 2, Title = "plain" });

        await using var context = new NoteContext(plainOptions);
        var titles = (await context.Notes.ToListAsync())
            .OrderBy(note => note.Id)
            .Select(note => note.Title)
            .ToArray();

        Assert.Equal(["envelope", "plain"], titles);
    }

    [Fact]
    public async Task ReadsTabIndentedFile() =>
        await AssertReadsAsync(
            "{\n\t\"Id\": 1,\n\t\"Title\": \"tabs\",\n\t\"Count\": 4\n}\n",
            note =>
            {
                Assert.Equal("tabs", note.Title);
                Assert.Equal(4, note.Count);
            });

    [Fact]
    public async Task ReadsCrlfLineEndings() =>
        await AssertReadsAsync(
            "{\r\n  \"Id\": 1,\r\n  \"Title\": \"crlf\"\r\n}\r\n",
            note => Assert.Equal("crlf", note.Title));

    [Fact]
    public async Task ReadsUtf8Bom() =>
        await AssertReadsAsync(
            [.. new UTF8Encoding(true).GetPreamble(), .. Encoding.UTF8.GetBytes("{\"Id\":1,\"Title\":\"bom\"}")],
            note => Assert.Equal("bom", note.Title));

    [Fact]
    public async Task ReadsUtf16LittleEndianWithBom()
    {
        var encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        await AssertReadsAsync(
            [.. encoding.GetPreamble(), .. encoding.GetBytes("{\r\n  \"Id\": 1,\r\n  \"Title\": \"café le\"\r\n}")],
            note => Assert.Equal("café le", note.Title));
    }

    [Fact]
    public async Task ReadsUtf16BigEndianWithBom()
    {
        var encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        await AssertReadsAsync(
            [.. encoding.GetPreamble(), .. encoding.GetBytes("{\"Id\": 1, \"Title\": \"be\"}")],
            note => Assert.Equal("be", note.Title));
    }

    [Fact]
    public async Task ReadsTrailingCommas() =>
        await AssertReadsAsync(
            "{\n  \"Id\": 1,\n  \"Title\": \"commas\",\n  \"Count\": 2,\n}\n",
            note =>
            {
                Assert.Equal("commas", note.Title);
                Assert.Equal(2, note.Count);
            });

    [Fact]
    public async Task ReadsLineAndBlockComments() =>
        await AssertReadsAsync(
            "// edited by hand\n{\n  \"Id\": 1, /* key */\n  \"Title\": \"notes\" // title\n}\n",
            note => Assert.Equal("notes", note.Title));

    [Fact]
    public async Task IgnoresUnknownProperties() =>
        await AssertReadsAsync(
            "{\"Id\": 1, \"Title\": \"extra\", \"Removed\": {\"a\": [1, 2]}}",
            note => Assert.Equal("extra", note.Title));

    [Fact]
    public async Task MissingPropertyKeepsItsDefault() =>
        await AssertReadsAsync(
            "{\"Id\": 1, \"Title\": \"short\"}",
            note =>
            {
                Assert.Equal(0, note.Count);
                Assert.Equal(0L, note.Total);
                Assert.Equal(0m, note.Price);
                Assert.Equal(Shade.Red, note.Shade);
            });

    [Fact]
    public async Task WidensWholeNumbersAndFractionsToWiderTypes() =>
        await AssertReadsAsync(
            "{\"Id\": 1, \"Total\": 7, \"Ratio\": 3, \"Price\": 4, \"Count\": 5}",
            note =>
            {
                Assert.Equal(7L, note.Total);
                Assert.Equal(3.0, note.Ratio);
                Assert.Equal(4m, note.Price);
                Assert.Equal(5, note.Count);
            });

    [Fact]
    public async Task WidensLongBeyondIntRangeIntoLong() =>
        await AssertReadsAsync(
            "{\"Id\": 1, \"Total\": 3000000000}",
            note => Assert.Equal(3_000_000_000L, note.Total));

    [Fact]
    public async Task ReadsFractionalNumbersIntoDoubleAndDecimal() =>
        await AssertReadsAsync(
            "{\"Id\": 1, \"Ratio\": 2.5, \"Price\": 19.99}",
            note =>
            {
                Assert.Equal(2.5, note.Ratio);
                Assert.Equal(19.99m, note.Price);
            });

    [Fact]
    public async Task ReadsEnumAsNameAndAsNumber()
    {
        await AssertReadsAsync(
            "{\"Id\": 1, \"Shade\": \"Green\"}",
            note => Assert.Equal(Shade.Green, note.Shade));
        await AssertReadsAsync(
            "{\"Id\": 1, \"Shade\": 2}",
            note => Assert.Equal(Shade.Blue, note.Shade));
        await AssertReadsAsync(
            "{\"Id\": 1, \"Shade\": \"blue\"}",
            note => Assert.Equal(Shade.Blue, note.Shade));
    }

    [Fact]
    public async Task TruncatedFileNamesFileLineAndColumn()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 1,\n  \"Title\": \"cut");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line", message);
        Assert.Contains("column", message);
    }

    [Fact]
    public async Task DuplicateKeyNamesTheProperty()
    {
        var message = await AssertRejectedAsync(
            "{\n  \"Id\": 1,\n  \"Title\": \"a\",\n  \"Title\": \"b\"\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 4, column 3", message);
        Assert.Contains("'Title'", message);
    }

    [Fact]
    public async Task KeysDifferingOnlyInCaseNameTheProperty()
    {
        var message = await AssertRejectedAsync(
            "{\n  \"Id\": 1,\n  \"Title\": \"a\",\n  \"title\": \"b\"\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 4", message);
        Assert.Contains("'title'", message);
    }

    [Fact]
    public async Task StringWhereIntIsExpectedNamesPropertyValueAndType()
    {
        var message = await AssertRejectedAsync(
            "{\n  \"Id\": 1,\n  \"Title\": \"a\",\n  \"Count\": \"five\"\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 4, column 3", message);
        Assert.Contains("'Count'", message);
        Assert.Contains("\"five\"", message);
        Assert.Contains("Int32", message);
    }

    [Fact]
    public async Task LongOverflowIntoIntNamesPropertyValueAndType()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 1,\n  \"Count\": 3000000000\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 3", message);
        Assert.Contains("'Count'", message);
        Assert.Contains("3000000000", message);
        Assert.Contains("Int32", message);
    }

    [Fact]
    public async Task NullForNonNullableIntNamesTheProperty()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 1,\n  \"Count\": null\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 3", message);
        Assert.Contains("'Count'", message);
        Assert.Contains("null", message);
    }

    [Fact]
    public async Task FractionalNumberForIntIsRejected()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 1,\n  \"Count\": 2.5\n}");

        Assert.Contains("'Count'", message);
        Assert.Contains("2.5", message);
    }

    [Fact]
    public async Task UnknownEnumNameIsRejected()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 1,\n  \"Shade\": \"Mauve\"\n}");

        Assert.Contains("'Shade'", message);
        Assert.Contains("Mauve", message);
    }

    [Fact]
    public async Task KeyInJsonThatDisagreesWithFileNameNamesBothValues()
    {
        var message = await AssertRejectedAsync("{\n  \"Id\": 7,\n  \"Title\": \"moved\"\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line", message);
        Assert.Contains("'7'", message);
        Assert.Contains("'1'", message);
    }

    [Fact]
    public async Task MissingKeyPropertyNamesTheProperty()
    {
        var message = await AssertRejectedAsync("{\n  \"Title\": \"no key\"\n}");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line", message);
        Assert.Contains("'Id'", message);
    }

    [Fact]
    public async Task RootThatIsNotAnObjectIsRejected()
    {
        var message = await AssertRejectedAsync("[1, 2, 3]");

        Assert.Contains(NoteFileName(1), message);
        Assert.Contains("line 1", message);
    }

    [Fact]
    public async Task EmptyFileIsRejectedWithoutQuarantine()
    {
        var message = await AssertRejectedAsync(string.Empty);

        Assert.Contains(NoteFileName(1), message);
    }

    private static string NoteFileName(int id) =>
        JsonColdStoreNameEncoder.EncodePathSegment(id.ToString()) + ".json";

    private string RecordsDirectory =>
        Path.Combine(
            _directory,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(typeof(Note).FullName!),
            "records");

    private string PlainPath(int id) => Path.Combine(RecordsDirectory, NoteFileName(id));

    private string EnvelopePath(int id) =>
        Path.Combine(RecordsDirectory, JsonColdStoreNameEncoder.EncodePathSegment(id.ToString()) + ".jcs");

    private DbContextOptions<NoteContext> Options(Action<JsonColdStoreOptionsBuilder>? configure = null)
    {
        var builder = new DbContextOptionsBuilder<NoteContext>();
        builder.UseJsonColdStoreDatabase(
            _directory,
            store =>
            {
                store.UseFsyncOnWrite(false);
                configure?.Invoke(store);
            });
        return builder.Options;
    }

    private static async Task SeedAsync(DbContextOptions<NoteContext> options, params Note[] notes)
    {
        await using var context = new NoteContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Notes.AddRange(notes);
        await context.SaveChangesAsync();
    }

    private static async Task<Note?> FindAsync(DbContextOptions<NoteContext> options, int id)
    {
        await using var context = new NoteContext(options);
        return await context.Notes.AsNoTracking().SingleOrDefaultAsync(note => note.Id == id);
    }

    private Task AssertReadsAsync(string fileText, Action<Note> assert) =>
        AssertReadsAsync(Encoding.UTF8.GetBytes(fileText), assert);

    private async Task AssertReadsAsync(byte[] fileBytes, Action<Note> assert)
    {
        var options = Options();
        await SeedAsync(options, new Note { Id = 1, Title = "seed" });
        await File.WriteAllBytesAsync(PlainPath(1), fileBytes);

        var note = await FindAsync(options, 1);

        Assert.NotNull(note);
        assert(note);
    }

    /// <summary>
    /// Replaces record 1 with hand-written content and returns the error message from
    /// reading it, after checking the file stayed in place and record 2 still reads.
    /// </summary>
    private async Task<string> AssertRejectedAsync(string fileText)
    {
        var options = Options();
        await SeedAsync(
            options,
            new Note { Id = 1, Title = "seed" },
            new Note { Id = 2, Title = "other" });
        var bytes = Encoding.UTF8.GetBytes(fileText);
        await File.WriteAllBytesAsync(PlainPath(1), bytes);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => FindAsync(options, 1));
        var invalid = Unwrap(exception);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(PlainPath(1)));
        Assert.False(
            Directory.Exists(Path.Combine(_directory, "_quarantine", "records"))
            && Directory.GetFiles(Path.Combine(_directory, "_quarantine", "records")).Length > 0);
        Assert.Equal("other", (await FindAsync(options, 2))!.Title);
        return invalid.Message;
    }

    private static InvalidDataException Unwrap(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is InvalidDataException invalid)
                return invalid;

            if (current.InnerException is null)
                break;
        }

        throw new Xunit.Sdk.XunitException(
            "Expected an InvalidDataException but got " + exception.GetType().Name + ": " + exception.Message);
    }

    private enum Shade
    {
        Red = 0,
        Green = 1,
        Blue = 2,
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public int Count { get; set; }

        public long Total { get; set; }

        public double Ratio { get; set; }

        public decimal Price { get; set; }

        public Shade Shade { get; set; }
    }

    private sealed class NoteContext(DbContextOptions<NoteContext> options) : DbContext(options)
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Note>(note =>
            {
                note.HasKey(value => value.Id);
                note.Property(value => value.Id).ValueGeneratedNever();
            });
    }
}
