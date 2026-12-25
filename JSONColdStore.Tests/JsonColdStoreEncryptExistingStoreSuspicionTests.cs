using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using T = JSONColdStore.Tests.JsonColdStoreEncryptExistingStoreTests;

#pragma warning disable CA1416

namespace JSONColdStore.Tests;

/// <summary>
/// Cases around the conversion of a plain store that a key was added to: folders that are not the store's,
/// unreadable files, leftovers from before the key, incomplete snapshots, a wrong integrity key.
/// Public API only, so the same file can run against 0.2.0.
/// </summary>
public sealed class JsonColdStoreEncryptExistingStoreSuspicionTests
{
    private static async Task SaveWithKeyAsync(string directory, JsonColdStoreEncryptionKey key, T.Variant variant = T.Variant.Plain, bool logged = false)
    {
        await using var context = new T.StoreContext(directory, T.Configure(variant, key), logged);
        context.Customers.Add(new T.Customer { Id = "new", Name = T.Marker("NEW"), City = "newcity", Code = "newcode" });
        await context.SaveChangesAsync();
    }

    private static async Task<JsonColdStoreDiagnosticsResult> DiagnosticsAsync(string directory, JsonColdStoreEncryptionKey key)
    {
        await using var context = new T.StoreContext(directory, T.Configure(T.Variant.Plain, key));
        return await context.Database.GetJsonColdStoreDiagnosticsAsync();
    }

    private static string WriteFile(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string CustomerRecordsDirectory(string directory) =>
        Path.Combine(
            Directory.GetDirectories(Path.Combine(directory, "entities"))
                .Single(path => JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path)).EndsWith("Customer", StringComparison.Ordinal)),
            "records");

    // ----- 1. folders that are not ours --------------------------------------------------------

    [Fact]
    public async Task FoldersThatAreNotTheModelsAreLeftAloneAndNamed()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var foreign = new[]
        {
            "Properties/launchSettings.json",
            "obj/project.assets.json",
            ".git/x.json",
            "Foreign/_index_a/y.txt",
        };
        var before = new Dictionary<string, byte[]>();
        foreach (var relative in foreign)
        {
            var path = WriteFile(store.Directory, relative, "{\"profiles\":{\"foreign\":1}}");
            before[relative] = File.ReadAllBytes(path);
        }

        using var key = T.NewKey();
        await SaveWithKeyAsync(store.Directory, key, logged: true);

        foreach (var relative in foreign)
        {
            Assert.True(File.Exists(Path.Combine(store.Directory, relative)), relative);
            Assert.Equal(before[relative], File.ReadAllBytes(Path.Combine(store.Directory, relative)));
        }

        // The folder of a type in the model is still converted, and its record's name no longer shows the key.
        var converted = Assert.Single(
            Directory.GetFiles(Path.Combine(store.Directory, "Customer"), "*.json"),
            file => !Path.GetFileName(file).StartsWith('_'));
        Assert.NotEqual("legacy1.json", Path.GetFileName(converted));
        Assert.Equal(0x01, File.ReadAllBytes(converted)[0]);
        var warning = string.Join("\n", T.LogSink.For(store.Directory, 63001, 63002));
        Assert.Contains("Not encrypted, because it doesn't belong to the model", warning);
        Assert.Contains("Properties", warning);
        Assert.Contains("obj", warning);
        Assert.DoesNotContain(".git", warning);
        Assert.DoesNotContain("Foreign", warning);
    }

    // ----- 2. an unknown folder under entities/ ------------------------------------------------

    [Fact]
    public async Task AFolderUnderEntitiesThatIsNotAnEncodedNameDoesNotBlockSavesWithoutAKey()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        WriteFile(store.Directory, "entities/Note/records/x.json", "{\"Id\":\"x\"}");

        // What 0.2.0 does with such a folder: saves work.
        await using var context = new T.StoreContext(store.Directory, T.Configure(T.Variant.Plain));
        context.Customers.Add(new T.Customer { Id = "plainnew", Name = "n", City = "c", Code = "plaincode" });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task AFolderUnderEntitiesThatIsNotAnEncodedNameIsLeftAloneAndNamedAndTheConversionFinishes()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var path = WriteFile(store.Directory, "entities/Note/records/x.json", "{\"Id\":\"x\"}");
        var before = File.ReadAllBytes(path);
        using var key = T.NewKey();

        await SaveWithKeyAsync(store.Directory, key, logged: true);

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(T.FindMarkers(store.Directory, store.Markers));
        Assert.False((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
        Assert.Contains("entities/Note", string.Join("\n", T.LogSink.For(store.Directory, 63001, 63002)));
    }

    // ----- 3. a wrong integrity key during the conversion --------------------------------------

    [Fact]
    public async Task AWrongIntegrityKeyDuringTheConversionLosesNothingForTheRightOne()
    {
        var directory = T.NewDirectory();
        var right = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var wrong = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        using var key = T.NewKey();
        NoVerifyKey = key;
        Action<JsonColdStoreOptionsBuilder> Configure(JsonColdStoreIntegrityKey integrity, bool encrypted, bool verifyOnRead = false) =>
            builder =>
            {
                builder.UseFsyncOnWrite(false).UseChecksums(verifyOnRead: verifyOnRead).UseIntegrityKey(integrity);
                if (encrypted)
                    builder.UseEncryptionKey(key);
            };

        await using (var context = new T.StoreContext(directory, Configure(right, false)))
        {
            for (var i = 1; i <= 12; i++)
                context.Customers.Add(T.NewCustomer(i));
            await context.SaveChangesAsync();
        }

        var expected = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }.Select(T.NewCustomer).OrderBy(c => c.Id).ToList();

        // The wrong integrity key: a write that goes through. Whatever it does, the records must survive for the right key.
        try
        {
            await using var context = new T.StoreContext(directory, Configure(wrong, true));
            await context.Database.RebuildJsonColdStoreIndexesAsync();
        }
        catch (Exception)
        {
            // An error is allowed here; losing records is not.
        }

        // Reading with the right integrity key and no check on read: the records are inside, whole.
        await using (var reader = new T.StoreContext(directory, ConfigureNoVerify(right)))
        {
            var read = (await reader.Database.ScanJsonColdStoreAsync<T.Customer>()).OrderBy(c => c.Id).ToList();
            Assert.Equal(expected, read);
            foreach (var customer in read)
            {
                var byCity = await reader.Database.ReadJsonColdStoreIndexAsync<T.Customer>(nameof(T.Customer.City), customer.City);
                Assert.Equal(customer.Id, Assert.Single(byCity).Id);
            }
        }

        // Reading with the wrong key and the check on: the inner checksum does not match, and that stays an error.
        await using var wrongReader = new T.StoreContext(directory, Configure(wrong, true, verifyOnRead: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => wrongReader.Database.ScanJsonColdStoreAsync<T.Customer>());
    }

    private static Action<JsonColdStoreOptionsBuilder> ConfigureNoVerify(JsonColdStoreIntegrityKey integrity) =>
        builder => builder.UseFsyncOnWrite(false).UseChecksums().UseIntegrityKey(integrity).UseEncryptionKey(NoVerifyKey!);

    private static JsonColdStoreEncryptionKey? NoVerifyKey;

    // ----- 4. files that cannot be looked at ---------------------------------------------------

    public static TheoryData<string> Unreadable => new() { "records", "quarantine", "snapshot", "record" };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task AnUnreadableFolderOrFileStopsTheConversionWithAnErrorAndTheNextWriteFinishesIt(string what)
    {
        // A file mode does not stop a privileged user; an open handle on Windows stops everybody.
        if (!OperatingSystem.IsWindows())
            Assert.False(Environment.IsPrivilegedProcess);
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var path = what switch
        {
            "records" => CustomerRecordsDirectory(store.Directory),
            "quarantine" => Path.Combine(store.Directory, "_quarantine"),
            "snapshot" => Directory.GetDirectories(Path.Combine(store.Directory, "_snapshots")).Single(),
            _ => Directory.GetFiles(CustomerRecordsDirectory(store.Directory)).OrderBy(f => f, StringComparer.Ordinal).First(),
        };
        // A record that can't be read stops the look at the records before the conversion: then nothing of the
        // store is changed. Everything else stops the conversion on its way.
        var stopsBefore = what is ("records" or "record");
        var files = FilesOf(store.Directory);
        using var key = T.NewKey();
        using (Block(path, what == "record"))
        {
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => SaveWithKeyAsync(store.Directory, key));
            Assert.Contains(Path.GetFileName(path), exception.ToString());
            var diagnostics = await DiagnosticsAsync(store.Directory, key);
            Assert.True(!stopsBefore == diagnostics.EncryptionPending, exception.ToString());
            Assert.Null(diagnostics.EncryptedExistingStoreAt);
        }

        if (stopsBefore)
            Assert.Equal(files, FilesOf(store.Directory));

        await SaveWithKeyAsync(store.Directory, key);
        Assert.Empty(T.FindMarkers(store.Directory, store.Markers));
        Assert.False((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    private static SortedDictionary<string, string> FilesOf(string directory) => new(
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, file => Convert.ToHexString(File.ReadAllBytes(file))),
        StringComparer.Ordinal);

    // Makes a folder or a file unreadable (or, with unreadable false, a folder undeletable) until it is disposed:
    // a Unix file mode on Linux and macOS, an open file inside it on Windows, where a mode means nothing.
    private static IDisposable Block(string path, bool file, bool unreadable = true)
    {
        if (OperatingSystem.IsWindows())
        {
            var held = file ? path : Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
            return new FileStream(held, FileMode.Open, FileAccess.Read, unreadable ? FileShare.None : FileShare.Read);
        }

        var original = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, !unreadable
            ? UnixFileMode.UserRead | UnixFileMode.UserExecute
            : file ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return new Restore(path, original);
    }

    private sealed class Restore(string path, UnixFileMode original) : IDisposable
    {
        public void Dispose() => File.SetUnixFileMode(path, original);
    }

    // ----- 5. plain leftovers from before the key ----------------------------------------------

    [Fact]
    public async Task LeftoversOfKilledWritesAreGoneOrEncryptedAfterTheFirstWriteWithAKey()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var recordsDirectory = CustomerRecordsDirectory(store.Directory);
        var entitySegment = Path.GetFileName(Path.GetDirectoryName(recordsDirectory)!);
        var markers = new List<string>(store.Markers);
        string M(string name) { markers.Add(T.Marker(name)); return T.Marker(name); }

        File.WriteAllText(Path.Combine(recordsDirectory, "c9.json.tmp-0123456789abcdef0123456789abcdef"), M("TMPREC"));
        WriteFile(store.Directory, "_store.json.tmp-0123456789abcdef0123456789abcdef", M("TMPROOT"));
        WriteFile(store.Directory, "_transactions/staged/0123456789abcdef0123456789abcdef/0.json", M("ORPHAN"));
        WriteFile(store.Directory, "_transactions/failed/cccc.json", M("FAILED2"));
        var journalId = "fedcba9876543210fedcba9876543210";
        WriteFile(store.Directory, $"_transactions/staged/{journalId}/0.json", $"{{\"Id\":\"p1\",\"Name\":\"{M("PENDING")}\",\"City\":\"pc\",\"Code\":\"pcode\"}}");
        WriteFile(
            store.Directory,
            $"_transactions/pending/{journalId}.json",
            $"{{\"journalId\":\"{Guid.ParseExact(journalId, "N")}\",\"createdAt\":\"2026-01-01T00:00:00+00:00\",\"operations\":[{{\"action\":\"publish\",\"target\":[\"entities\",\"{entitySegment}\",\"records\",\"p1.json\"],\"staged\":[\"_transactions\",\"staged\",\"{journalId}\",\"0.json\"]}}]}}");

        using var key = T.NewKey();
        await SaveWithKeyAsync(store.Directory, key);

        Assert.Empty(T.FindMarkers(store.Directory, markers));
    }

    // ----- 6. incomplete snapshots of 0.2.0 ----------------------------------------------------

    private static List<string> SnapshotFiles(string snapshot) =>
        JsonColdStoreDirectoryWalker.EnumerateFiles(snapshot).ToList();

    /// <summary>A copy of the snapshot as a killed copy loop leaves it: the first files whole, the next one cut off.</summary>
    private static string CutCopy(string snapshot, int whole, string suffix)
    {
        var target = snapshot + suffix;
        var files = SnapshotFiles(snapshot);
        for (var i = 0; i <= whole && i < files.Count; i++)
        {
            var relative = Path.GetRelativePath(snapshot, files[i]);
            var bytes = File.ReadAllBytes(files[i]);
            var path = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, i < whole ? bytes : bytes[..(bytes.Length / 2)]);
        }

        return target;
    }

    private static HashSet<string> Shape(string snapshot) =>
        Directory.EnumerateFiles(snapshot, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(snapshot, file).Replace('\\', '/'))
            .Where(name => !name.StartsWith("_locks/") && !name.StartsWith("_events/") && !name.StartsWith("_transactions/") && name != "_store.json")
            .Select(name => name.Contains("/records/") && name.EndsWith(".json") ? name[..^5] + ".jcs" : name)
            .ToHashSet();

    [Fact]
    public async Task IncompleteSnapshotsAreConvertedAndStayAsIncompleteAsTheyWere()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var snapshot = Directory.GetDirectories(Path.Combine(store.Directory, "_snapshots")).Single();
        var total = SnapshotFiles(snapshot).Count;
        var cuts = new List<string>();
        foreach (var whole in Enumerable.Range(0, 10).Select(i => i * total / 10).Distinct())
        {
            // A cut _store.json or commit counter cannot be opened at all; they have their own test below.
            if (SnapshotFiles(snapshot).ElementAtOrDefault(whole) is { } next
                && Path.GetFileName(next) is "_store.json" or "commits.json")
                continue;

            cuts.Add(CutCopy(snapshot, whole, $"-cut{whole}"));
        }

        var shapes = cuts.ToDictionary(cut => cut, Shape);
        using var key = T.NewKey();
        await SaveWithKeyAsync(store.Directory, key);

        Assert.Empty(T.FindMarkers(store.Directory, store.Markers));
        foreach (var cut in cuts)
        {
            var options = T.Configure(T.Variant.Plain, key).Build(cut);
            var after = Shape(cut)
                // The conversion adds these two.
                .Where(name => name != "_heads.json" && !name.EndsWith("/_old-hashes.json", StringComparison.Ordinal))
                .Select(name => T.KeyNamePath(options, name));
            // The stamps of a plain store name its records by their keys: the conversion removes them.
            var expected = string.Join("\n", shapes[cut].Where(name => !name.EndsWith("/stamps.json", StringComparison.Ordinal)).Order());
            var actual = string.Join("\n", after.Order());
            Assert.True(expected == actual, $"{Path.GetFileName(cut)}\nexpected:\n{expected}\nactual:\n{actual}");
        }
        Assert.False((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    [Theory]
    [InlineData("_store.json")]
    [InlineData("_transactions/commits.json")]
    public async Task ASnapshotThatCannotBeOpenedFailsAfterTheMainStoreIsConvertedAndSaysHowToFinish(string cutFile)
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var snapshot = Directory.GetDirectories(Path.Combine(store.Directory, "_snapshots")).Single();
        var broken = snapshot + "-broken";
        var whole = SnapshotFiles(snapshot).FindIndex(file => Path.GetRelativePath(snapshot, file).Replace('\\', '/') == cutFile);
        Assert.True(whole >= 0);
        CutCopy(snapshot, whole, "-broken");
        using var key = T.NewKey();

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => SaveWithKeyAsync(store.Directory, key));

        Assert.Contains("-broken", exception.Message);
        Assert.Contains("Repair or delete", exception.Message);
        Assert.DoesNotContain(T.FindMarkers(store.Directory, store.Markers), hit => !hit.StartsWith("_snapshots"));
        Assert.True((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);

        Directory.Delete(broken, recursive: true);
        await SaveWithKeyAsync(store.Directory, key);
        Assert.Empty(T.FindMarkers(store.Directory, store.Markers));
        Assert.False((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    // ----- 3b. refusing before the switch when the integrity key is the wrong one --------------

    private static Action<JsonColdStoreOptionsBuilder> Keyed(JsonColdStoreIntegrityKey integrity, JsonColdStoreEncryptionKey? key = null, bool verifyOnRead = false) =>
        builder =>
        {
            builder.UseFsyncOnWrite(false).UseChecksums(verifyOnRead: verifyOnRead).UseIntegrityKey(integrity);
            if (key is not null)
                builder.UseEncryptionKey(key);
        };

    private static Dictionary<string, string> FolderBytes(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}_locks{Path.DirectorySeparatorChar}"))
            .ToDictionary(file => Path.GetRelativePath(directory, file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    private static async Task<string> BuildKeyedStoreAsync(JsonColdStoreIntegrityKey right)
    {
        var directory = T.NewDirectory();
        await using var context = new T.StoreContext(directory, Keyed(right));
        for (var i = 1; i <= 12; i++)
            context.Customers.Add(T.NewCustomer(i));
        await context.SaveChangesAsync();
        return directory;
    }

    [Fact]
    public async Task AWrongIntegrityKeyRefusesTheConversionBeforeAnythingIsWrittenAndTheRightKeyConvertsAfterwards()
    {
        var right = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var wrong = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(right);
        using var key = T.NewKey();
        var before = FolderBytes(directory);

        await using (var context = new T.StoreContext(directory, Keyed(wrong, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Equal(
                "The integrity key doesn't match the one this store was written with. Nothing was changed. "
                + "Use the store's own integrity key, then add the encryption key.",
                exception.Message);
        }

        Assert.Equal(before, FolderBytes(directory));

        await using (var context = new T.StoreContext(directory, Keyed(right, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await context.SaveChangesAsync();
        }

        await using var reader = new T.StoreContext(directory, Keyed(right, key, verifyOnRead: true));
        Assert.Equal(13, (await reader.Database.ScanJsonColdStoreAsync<T.Customer>()).Count);
        Assert.Equal(13, (await reader.Database.VerifyJsonColdStoreAsync()).VerifiedRecords);
    }

    // The records match the key, so the store file is what is wrong.
    [Fact]
    public async Task ADamagedStoreFileWithTheRightIntegrityKeyIsReportedAsDamagedAndNothingIsChanged()
    {
        var right = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(right);
        var storeFile = Path.Combine(directory, "_store.json");
        var bytes = await File.ReadAllBytesAsync(storeFile);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(storeFile, bytes);
        using var key = T.NewKey();
        var before = FolderBytes(directory);

        await using (var context = new T.StoreContext(directory, Keyed(right, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await Assert.ThrowsAsync<InvalidDataException>(() => context.SaveChangesAsync());
        }

        Assert.Equal(before, FolderBytes(directory));
    }

    // This version refuses a wrong key at the store file. Earlier versions saved with one, so their stores can hold
    // a record under another key.
    private static Task AsEarlierVersionsLeaveItAsync(string directory, JsonColdStoreIntegrityKey integrity) =>
        JsonColdStoreBoundFilesTests.RewriteInTheFirstFormatAsync(
            directory,
            KeyedOptions(directory, integrity),
            storeFileEncrypted: false);

    private static JsonColdStoreOptions KeyedOptions(string directory, JsonColdStoreIntegrityKey integrity)
    {
        var builder = new JsonColdStoreOptionsBuilder(directory);
        Keyed(integrity)(builder);
        return builder.Build();
    }

    private static async Task SaveUnderAnotherKeyAsync(
        string directory,
        JsonColdStoreIntegrityKey right,
        JsonColdStoreIntegrityKey wrong,
        Func<IEnumerable<string>, string> choose)
    {
        var file = choose(Directory.GetFiles(CustomerRecordsDirectory(directory)).Order(StringComparer.Ordinal));
        var json = JsonColdStorePayloadCodec.Decode(await File.ReadAllBytesAsync(file), KeyedOptions(directory, right), default);
        await File.WriteAllBytesAsync(file, JsonColdStorePayloadCodec.Encode(json, KeyedOptions(directory, wrong), default));
    }

    private const string MissingIntegrityKeyMessage =
        "This store was written with an integrity key, and none is configured. Nothing was changed. "
        + "Configure the store's integrity key, then add the encryption key.";

    private static Action<JsonColdStoreOptionsBuilder> WithoutIntegrityKey(JsonColdStoreEncryptionKey key) =>
        builder => builder.UseFsyncOnWrite(false).UseChecksums().UseEncryptionKey(key);

    [Fact]
    public async Task AMissingIntegrityKeyRefusesTheConversionBeforeAnythingIsWrittenAndTheKeyConvertsAfterwards()
    {
        var integrity = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(integrity);
        using var key = T.NewKey();
        var before = FolderBytes(directory);

        await using (var context = new T.StoreContext(directory, WithoutIntegrityKey(key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Equal(MissingIntegrityKeyMessage, exception.Message);
        }

        Assert.Equal(before, FolderBytes(directory));

        await using (var context = new T.StoreContext(directory, Keyed(integrity, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await context.SaveChangesAsync();
        }

        await using var reader = new T.StoreContext(directory, Keyed(integrity, key, verifyOnRead: true));
        Assert.Equal(13, (await reader.Database.ScanJsonColdStoreAsync<T.Customer>()).Count);
    }

    [Fact]
    public async Task AMissingIntegrityKeyLeavesTheSnapshotsOfTheStoreAsTheyWere()
    {
        var integrity = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(integrity);
        string snapshot;
        await using (var context = new T.StoreContext(directory, Keyed(integrity)))
            snapshot = (await context.Database.CreateJsonColdStoreSnapshotAsync()).SnapshotDirectory;
        using var key = T.NewKey();
        var before = FolderBytes(directory);
        Assert.Contains(before.Keys, file => file.StartsWith("_snapshots", StringComparison.Ordinal) && file.EndsWith(".jcs", StringComparison.Ordinal));

        await using (var context = new T.StoreContext(directory, WithoutIntegrityKey(key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Equal(MissingIntegrityKeyMessage, exception.Message);
        }

        Assert.Equal(before, FolderBytes(directory));

        await using (var context = new T.StoreContext(directory, Keyed(integrity, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await context.SaveChangesAsync();
        }

        await using var restored = new T.StoreContext(snapshot, Keyed(integrity, key, verifyOnRead: true));
        Assert.Equal(12, (await restored.Database.ScanJsonColdStoreAsync<T.Customer>()).Count);
    }

    [Fact]
    public async Task AFewRecordsSavedUnderAWrongKeyDoNotStopTheConversionWhenTheFirstRecordMatches()
    {
        var right = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var wrong = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(right);
        await AsEarlierVersionsLeaveItAsync(directory, right);
        await SaveUnderAnotherKeyAsync(directory, right, wrong, records => records.Last());

        using var key = T.NewKey();
        await using (var context = new T.StoreContext(directory, Keyed(right, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await context.SaveChangesAsync();
        }

        Assert.False((await DiagnosticsAsync(directory, key)).EncryptionPending);
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("damaged")]
    public async Task TheFirstRecordUnderAWrongKeyOrDamagedDoesNotRefuseTheRightKey(string odd)
    {
        var right = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var wrong = JsonColdStoreIntegrityKey.FromBytes(RandomNumberGenerator.GetBytes(32));
        var directory = await BuildKeyedStoreAsync(right);
        if (odd == "wrong")
        {
            await AsEarlierVersionsLeaveItAsync(directory, right);
            await SaveUnderAnotherKeyAsync(directory, right, wrong, records => records.First());
        }
        else
        {
            var first = Directory.GetFiles(CustomerRecordsDirectory(directory)).OrderBy(f => f, StringComparer.Ordinal).First();
            var bytes = File.ReadAllBytes(first);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(first, bytes);
        }

        using var key = T.NewKey();
        await using (var context = new T.StoreContext(directory, Keyed(right, key)))
        {
            context.Customers.Add(T.NewCustomer(13));
            await context.SaveChangesAsync();
        }

        Assert.False((await DiagnosticsAsync(directory, key)).EncryptionPending);
    }

    [Fact]
    public async Task AnIncompleteSnapshotThatCantBeDeletedIsNamedAfterTheRestIsEncryptedAndPendingStaysTrue()
    {
        var store = await T.BuildPlainStoreAsync(T.Variant.Plain);
        var leftover = T.Marker("LEFTOVER");
        var snapshots = Path.Combine(store.Directory, "_snapshots");
        var incomplete = ".incomplete-dead";
        WriteFile(store.Directory, "_snapshots/" + incomplete + "/Customer/records/x.json", leftover);
        using var key = T.NewKey();

        using (Block(OperatingSystem.IsWindows() ? Path.Combine(snapshots, incomplete) : snapshots, file: false, unreadable: false))
        {
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => SaveWithKeyAsync(store.Directory, key));

            Assert.Contains(incomplete, exception.Message);
            Assert.Contains("Repair or delete", exception.Message);
            Assert.DoesNotContain(T.FindMarkers(store.Directory, [.. store.Markers, leftover]), hit => !hit.StartsWith(Path.Combine("_snapshots", incomplete)));
            Assert.True((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
        }

        await SaveWithKeyAsync(store.Directory, key);
        Assert.Empty(T.FindMarkers(store.Directory, [.. store.Markers, leftover]));
        Assert.False((await DiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    // ----- 7. plain files in a store that requires encryption --------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreFileWithoutEncryptionIsRefusedWithRequireEncryptedStore(bool pending)
    {
        var directory = T.NewDirectory();
        using var key = T.NewKey();
        var configure = RequiringEncryption(key);
        await SaveTwoCustomersAsync(directory, configure);
        var (source, added) = await AddPlainRecordAsync(directory);

        // The _store.json of a plain store, changed to say that it is encrypted.
        var json = File.ReadAllText(Path.Combine(source, "_store.json"))
            .Replace("\"encryptionEnabled\": false", "\"encryptionEnabled\": true");
        Assert.Contains("\"encryptionEnabled\": true", json);
        if (pending)
            json = json.Replace("\"policy\"", "\"encryptionPending\": true,\n  \"policy\"");
        File.WriteAllText(Path.Combine(directory, "_store.json"), json);
        var before = FolderBytes(CustomerRecordsDirectory(directory));

        await using (var context = new T.StoreContext(directory, configure))
        {
            context.Customers.Add(T.NewCustomer(3));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Contains("requires an encrypted", exception.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await context.Database.ReadJsonColdStoreAsync<T.Customer>("a0"));
        }

        Assert.Equal(before, FolderBytes(CustomerRecordsDirectory(directory)));
        Assert.False(JsonColdStorePayloadCodec.IsEnvelope(File.ReadAllBytes(added)));
        Assert.Equal(json, File.ReadAllText(Path.Combine(directory, "_store.json")));
    }

    [Fact]
    public async Task AMissingStoreAndModelFileStartNoConversionWithRequireEncryptedStore()
    {
        var directory = T.NewDirectory();
        using var key = T.NewKey();
        var configure = RequiringEncryption(key);
        await SaveTwoCustomersAsync(directory, configure);
        var (_, added) = await AddPlainRecordAsync(directory);

        // The first record by name says whether a folder without _store.json and _model.json was encrypted.
        Assert.Equal(
            added,
            Directory.GetFiles(CustomerRecordsDirectory(directory)).Order(StringComparer.Ordinal).First());
        File.Delete(Path.Combine(directory, "_store.json"));
        File.Delete(Path.Combine(directory, "_model.json"));
        var addedBytes = File.ReadAllBytes(added);

        // The other files are a converted store's, so without its store file nothing is opened or written.
        await using (var context = new T.StoreContext(directory, configure))
        {
            context.Customers.Add(T.NewCustomer(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await context.Database.ReadJsonColdStoreAsync<T.Customer>("c1"));
        }

        Assert.Equal(addedBytes, File.ReadAllBytes(added));
        Assert.False(File.Exists(Path.Combine(directory, "_store.json")));
    }

    private static Action<JsonColdStoreOptionsBuilder> RequiringEncryption(JsonColdStoreEncryptionKey key) =>
        builder => builder
            .UseFsyncOnWrite(false)
            .UseEncryption(new JsonColdStoreEncryptionOptions { Key = key, RequireEncryptedStore = true });

    private static async Task SaveTwoCustomersAsync(string directory, Action<JsonColdStoreOptionsBuilder> configure)
    {
        await using var context = new T.StoreContext(directory, configure);
        context.Customers.Add(T.NewCustomer(1));
        context.Customers.Add(T.NewCustomer(2));
        await context.SaveChangesAsync();
    }

    /// <summary>Copies the record of customer a0 from a plain store, the source, into the store.</summary>
    private static async Task<(string Source, string Added)> AddPlainRecordAsync(string directory)
    {
        var source = T.NewDirectory();
        await using (var context = new T.StoreContext(source, builder => builder.UseFsyncOnWrite(false)))
        {
            context.Customers.Add(new T.Customer { Id = "a0", Name = "changed", City = "x", Code = "x" });
            await context.SaveChangesAsync();
        }

        var record = Assert.Single(Directory.GetFiles(CustomerRecordsDirectory(source)));
        var added = Path.Combine(CustomerRecordsDirectory(directory), Path.GetFileName(record));
        File.Copy(record, added);
        return (source, added);
    }

    // ----- 8. a plain manifest in a store that is fully encrypted -----------------------------

    [Theory]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("per-record delete", false)]
    [InlineData("per-record delete", true)]
    [InlineData("per-record write", false)]
    [InlineData("per-record write", true)]
    public async Task APlainManifestInAnEncryptedStoreChangesNothing(string kind, bool requireEncryptedStore)
    {
        var directory = T.NewDirectory();
        using var key = T.NewKey();
        Action<JsonColdStoreOptionsBuilder> configure = builder => builder
            .UseFsyncOnWrite(false)
            .UseEncryption(new JsonColdStoreEncryptionOptions { Key = key, RequireEncryptedStore = requireEncryptedStore });
        await using (var context = new T.StoreContext(directory, configure))
        {
            context.Customers.Add(T.NewCustomer(1));
            context.Customers.Add(T.NewCustomer(2));
            await context.SaveChangesAsync();
        }

        var recordsDirectory = CustomerRecordsDirectory(directory);
        var entitySegment = Path.GetFileName(Path.GetDirectoryName(recordsDirectory)!);
        var targetFile = Path.GetFileName(Directory.GetFiles(recordsDirectory).Order(StringComparer.Ordinal).First());
        var before = FolderBytes(recordsDirectory);

        // A pending save written as plain JSON.
        var id = "fedcba9876543210fedcba9876543210";
        var guid = Guid.ParseExact(id, "N");
        const string Changed = "{\"Id\":\"c1\",\"Name\":\"changed\",\"City\":\"x\",\"Code\":\"x\"}";
        var target = new[] { "entities", entitySegment, "records", targetFile };
        object manifest;
        if (kind.EndsWith("delete", StringComparison.Ordinal))
        {
            manifest = kind == "delete"
                ? new { journalId = guid, createdAt = DateTimeOffset.UtcNow, operations = new[] { new { action = "delete", target } } }
                : new { manifestId = guid, createdAt = DateTimeOffset.UtcNow, targetPathSegments = target, payloadLength = 0, operation = 1 };
        }
        else if (kind == "write")
        {
            var staged = new[] { "_transactions", "staged", id, "0.json" };
            WriteFile(directory, string.Join('/', staged), Changed);
            manifest = new { journalId = guid, createdAt = DateTimeOffset.UtcNow, operations = new[] { new { action = "publish", target, staged } } };
        }
        else
        {
            var staged = new[] { "_transactions", "staged", id + ".jcs" };
            WriteFile(directory, string.Join('/', staged), Changed);
            manifest = new { manifestId = guid, createdAt = DateTimeOffset.UtcNow, targetPathSegments = target, payloadLength = Changed.Length, stagedPathSegments = staged, operation = 0 };
        }

        WriteFile(directory, $"_transactions/pending/{id}.json", JsonSerializer.Serialize(manifest));

        // The first start sets it aside and says so, as for any save whose description is damaged.
        await using (var context = new T.StoreContext(directory, configure))
        {
            context.Customers.Add(T.NewCustomer(3));
            await Assert.ThrowsAsync<InvalidDataException>(() => context.SaveChangesAsync());
        }

        await using (var context = new T.StoreContext(directory, configure))
        {
            context.Customers.Add(T.NewCustomer(3));
            await context.SaveChangesAsync();
        }

        var after = FolderBytes(recordsDirectory);
        foreach (var (file, hash) in before)
            Assert.Equal(hash, after[file]);
        Assert.False(File.Exists(Path.Combine(directory, "_transactions", "pending", id + ".json")));
        Assert.True(File.Exists(Path.Combine(directory, "_transactions", "failed", id + ".json")));
        await using var reader = new T.StoreContext(directory, configure);
        Assert.Equal(3, (await reader.Database.ScanJsonColdStoreAsync<T.Customer>()).Count);
    }
}
