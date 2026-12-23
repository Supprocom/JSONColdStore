using System.Text.RegularExpressions;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Encoded record names are base64, which is case-sensitive: "éa" is n_w6lh and "éG" is n_w6lH. On a folder
// that ignores case (Windows, macOS) they are one file. The folder is asked by trying it; these tests say
// "this folder ignores case" through an internal switch, the real file system is run under Wine by the CI.
public sealed class JsonColdStoreCaseInsensitiveNamesTests
{
    private const string Low = "\u00E9a";
    private const string High = "\u00E9G";

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jcs-case-" + Guid.NewGuid().ToString("N"));

    private static DbContextOptions<KeyDb<KeyRow<string>>> Options(string directory)
    {
        KeyDb<KeyRow<string>>.Configure = m =>
        {
            m.Entity<KeyRow<string>>().HasKey(x => x.Key);
            m.Entity<KeyRow<string>>().Property(x => x.Key).ValueGeneratedNever();
        };
        return new DbContextOptionsBuilder<KeyDb<KeyRow<string>>>()
            .UseJsonColdStoreDatabase(directory, store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
    }

    private static List<string> Keys(DbContextOptions<KeyDb<KeyRow<string>>> options)
    {
        using var context = new KeyDb<KeyRow<string>>(options);
        return context.Set<KeyRow<string>>().AsNoTracking().Select(row => row.Key).ToList().OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void TheTwoKeysHaveNamesThatDifferOnlyInCase()
    {
        var low = JsonColdStoreNameEncoder.EncodeRecordName(Low);
        var high = JsonColdStoreNameEncoder.EncodeRecordName(High);
        Assert.NotEqual(low, high);
        Assert.Equal(low, high, ignoreCase: true);
    }

    [Fact]
    public async Task TheFirstSaveOfANewStoreRefusesTwoKeysThatShareAFileOnAFolderThatIgnoresCase()
    {
        var options = Options(NewDirectory());
        using (JsonColdStoreKeyCheck.PretendFolderIgnoresCase())
        {
            await using var context = new KeyDb<KeyRow<string>>(options);
            context.Add(new KeyRow<string> { Key = Low, Val = "low" });
            context.Add(new KeyRow<string> { Key = High, Val = "high" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("ignores case", ex.Message);
            Assert.Contains("would share one file", ex.Message);
            Assert.Contains(Low, ex.Message);
            Assert.Contains(High, ex.Message);
            Assert.Contains("Nothing was saved", ex.Message);
        }

        Assert.Empty(Keys(options));
    }

    [Fact]
    public async Task TheSameTwoKeysAreTwoRecordsOnAFolderThatKeepsCaseAndRefusedOnOneThatIgnoresIt()
    {
        var directory = NewDirectory();
        var options = Options(directory);
        await using (var created = new KeyDb<KeyRow<string>>(options))
            await created.Database.EnsureCreatedAsync();

        var ignoresCase = JsonColdStoreKeyCheck.FolderIgnoresCase(new JsonColdStoreOptionsBuilder(directory).Build());
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            context.Add(new KeyRow<string> { Key = Low, Val = "low" });
            context.Add(new KeyRow<string> { Key = High, Val = "high" });
            if (ignoresCase)
            {
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                Assert.Contains("would share one file", ex.Message);
            }
            else
            {
                await context.SaveChangesAsync();
            }
        }

        Assert.Equal(ignoresCase ? [] : new List<string> { High, Low }, Keys(options));
    }

    [Fact]
    public async Task ATransactionWithTwoSavesRefusesThemAtCommitAndWritesNothing()
    {
        var options = Options(NewDirectory());
        using (JsonColdStoreKeyCheck.PretendFolderIgnoresCase())
        {
            await using var context = new KeyDb<KeyRow<string>>(options);
            await Assert.ThrowsAsync<DbUpdateException>(async () =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync();
                context.Add(new KeyRow<string> { Key = Low, Val = "low" });
                await context.SaveChangesAsync();
                context.Add(new KeyRow<string> { Key = High, Val = "high" });
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            });
        }

        Assert.Empty(Keys(options));
    }

    [Fact]
    public async Task AFileThatAnotherKeyHoldsIsNotFoundUpdatedOrRemovedOnAFolderThatIgnoresCase()
    {
        // The file of "éG" is opened under the name of "éa", as a folder that ignores case does.
        var directory = NewDirectory();
        var options = Options(directory);
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            context.Add(new KeyRow<string> { Key = High, Val = "high" });
            await context.SaveChangesAsync();
        }

        var highFile = JsonColdStoreNameEncoder.EncodeRecordName(High);
        var lowFile = JsonColdStoreNameEncoder.EncodeRecordName(Low);
        var file = Directory.EnumerateFiles(directory, highFile + ".*", SearchOption.AllDirectories).Single();
        File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, lowFile + Path.GetExtension(file)));

        using (JsonColdStoreKeyCheck.PretendFolderIgnoresCase())
        {
            await using (var context = new KeyDb<KeyRow<string>>(options))
                Assert.Null(context.Find<KeyRow<string>>(Low));
            await using (var context = new KeyDb<KeyRow<string>>(options))
            {
                context.Update(new KeyRow<string> { Key = Low, Val = "upd" });
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
            }

            await using (var context = new KeyDb<KeyRow<string>>(options))
            {
                context.Remove(new KeyRow<string> { Key = Low, Val = "x" });
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
            }

            await using (var context = new KeyDb<KeyRow<string>>(options))
            {
                var attached = new KeyRow<string> { Key = Low, Val = "old" };
                context.Attach(attached);
                attached.Val = "mod";
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
            }

            await using (var context = new KeyDb<KeyRow<string>>(options))
            {
                context.Add(new KeyRow<string> { Key = Low, Val = "new" });
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                Assert.Contains("would share one file", ex.Message);
                Assert.Contains(Low, ex.Message);
                Assert.Contains(High, ex.Message);
            }
        }

        // A scan names a file that is under the name of another key, so it is put back first.
        var moved = Path.Combine(Path.GetDirectoryName(file)!, lowFile + Path.GetExtension(file));
        File.Move(moved, file);
        Assert.Equal([High], Keys(options));
    }

    [Fact]
    public async Task TheFolderIsAskedWhetherItIgnoresCaseAfterTheStoreFileExists()
    {
        var directory = NewDirectory();
        var options = Options(directory);
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            context.Add(new KeyRow<string> { Key = "a", Val = "a" });
            await context.SaveChangesAsync();
        }

        var storeOptions = new JsonColdStoreOptions { DatabaseDirectory = directory };
        Assert.True(File.Exists(Path.Combine(directory, "_store.json")));
        Assert.Equal(
            File.Exists(Path.Combine(directory, "_STORE.JSON")),
            JsonColdStoreKeyCheck.FolderIgnoresCase(storeOptions));
    }

    [Fact]
    public async Task EveryNameTheStoreFormsIsAsciiWhateverTheKeyText()
    {
        var directory = NewDirectory();
        var options = Options(directory);
        string[] keys = ["äöü", "İI", "ı", "i", "😀", "a\u001Fb", "ß", "STRASSE", "straße", "Ünï/cödé\\..", "日本語"];
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            foreach (var key in keys)
                context.Add(new KeyRow<string> { Key = key, Val = key });
            await context.SaveChangesAsync();
        }

        var files = Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories).ToList();
        Assert.True(files.Count > keys.Length);
        var ascii = new Regex("^[A-Za-z0-9._-]+$");
        foreach (var path in files)
            Assert.All(Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar), segment => Assert.Matches(ascii, segment));

        foreach (var text in new[] { "äöü", "İI", "😀", "a\u001Fb", "日本語", "", "n_x" })
        {
            if (text.Length == 0)
                continue;
            Assert.Matches(ascii, JsonColdStoreNameEncoder.EncodePathSegment(text));
            Assert.Matches(ascii, JsonColdStoreNameEncoder.EncodeRecordName(text));
        }
    }
}
