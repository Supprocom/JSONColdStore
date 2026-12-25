using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>
/// A key added to a store that was created without one encrypts the whole store on the first write.
/// Every test builds a plain store full of marker values, adds a key, and searches every file.
/// </summary>
public sealed class JsonColdStoreEncryptExistingStoreTests
{
    public enum Variant
    {
        Plain,
        Compressed,
        Checksummed,
        CompressedAndChecksummed,
    }

    public static TheoryData<Variant> Variants =>
        new() { Variant.Plain, Variant.Compressed, Variant.Checksummed, Variant.CompressedAndChecksummed };

    [Fact]
    public async Task TheProgramFromTheGapsReportLeavesPlainTextBehindOnlyBecauseOfTheBug()
    {
        // The 18-line program of the gaps report: a plain store, then a key, then one more record.
        var directory = NewDirectory();
        await using (var context = new StoreContext(directory, Configure(Variant.Plain)))
        {
            context.Customers.Add(NewCustomer(1));
            await context.SaveChangesAsync();
        }

        using var key = NewKey();
        await using (var context = new StoreContext(directory, Configure(Variant.Plain, key)))
        {
            context.Customers.Add(NewCustomer(2));
            await context.SaveChangesAsync();
        }

        Assert.Empty(FindMarkers(directory, Markers(1, 2)));
        Assert.DoesNotContain("\"encryptionEnabled\": false", ReadStoreMetadata(directory, key));
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task TheFirstWriteWithAKeyLeavesNoMarkerInAnyFile(Variant variant)
    {
        var store = await BuildPlainStoreAsync(variant);
        // The search must see the markers where they are plain, or "0 hits" proves nothing.
        Assert.True(FindMarkers(store.Directory, store.Markers).Count >= store.Markers.Count);

        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, [.. store.Markers, Marker("NEW")]));
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task EveryRecordReadsBackEqualAndIndexQueriesEqualScans(Variant variant)
    {
        var store = await BuildPlainStoreAsync(variant);
        var before = await ReadEverythingAsync(store.Directory, key: null, variant);

        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        var after = await ReadEverythingAsync(store.Directory, key, variant);
        var added = after.Customers.Single(customer => customer.Id == "new");
        Assert.Equal(before.Customers.OrderBy(c => c.Id), after.Customers.Where(c => c.Id != "new").OrderBy(c => c.Id));
        Assert.Equal(before.Tickets.OrderBy(t => t.Id), after.Tickets.OrderBy(t => t.Id));
        Assert.Equal(Marker("NEW"), added.Name);
        Assert.Equal(before.Legacy, after.Legacy);

        await using var context = new StoreContext(store.Directory, Configure(variant, key));
        foreach (var customer in after.Customers)
        {
            var byCity = await context.Database.ReadJsonColdStoreIndexAsync<Customer>(nameof(Customer.City), customer.City);
            var byCode = await context.Database.ReadJsonColdStoreIndexAsync<Customer>(nameof(Customer.Code), customer.Code);
            Assert.Equal(
                after.Customers.Where(c => c.City == customer.City).Select(c => c.Id).Order(),
                byCity.Select(c => c.Id).Order());
            Assert.Equal(customer.Id, Assert.Single(byCode).Id);
        }

        foreach (var ticket in after.Tickets)
        {
            var byTag = await context.Database.ReadJsonColdStoreIndexAsync<Ticket>(nameof(Ticket.Tag), ticket.Tag);
            Assert.Equal(
                after.Tickets.Where(t => t.Tag == ticket.Tag).Select(t => t.Id).Order(),
                byTag.Select(t => t.Id).Order());
        }
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task VerifyPassesAndTheHashesMatchTheFilesAfterTheConversion(Variant variant)
    {
        var store = await BuildPlainStoreAsync(variant);

        // An old-layout record that was never imported makes verify fail on 0.2.0 already; it is not what this test is about.
        Directory.Delete(Path.Combine(store.Directory, "Customer"), recursive: true);
        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        await using var context = new StoreContext(store.Directory, Configure(variant, key));
        var verification = await context.Database.VerifyJsonColdStoreAsync();
        Assert.Equal(5 + 4 + 1, verification.VerifiedRecords);

        Assert.Equal(10, AssertHashesMatchTheFiles(store.Directory, Configure(variant, key).Build(store.Directory)));
    }

    [Fact]
    public async Task TheFilesKeepTheirNamesLastWriteTimesAndDocumentedPlainFiles()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var times = store.KeptTimes.ToDictionary(pair => pair.Key, pair => File.GetLastWriteTimeUtc(pair.Key));
        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        foreach (var (path, expected) in times)
        {
            Assert.True(File.Exists(path), path);
            if (path.EndsWith(".jsonl", StringComparison.Ordinal))
            {
                var lines = File.ReadAllText(path);
                Assert.Contains("\"protected\":true", lines);
                Assert.DoesNotContain("\"protected\":false", lines);
            }
            else
            {
                Assert.True(JsonColdStorePayloadCodec.IsEnvelope(File.ReadAllBytes(path)), path);
            }

            Assert.True((File.GetLastWriteTimeUtc(path) - expected).Duration() < TimeSpan.FromSeconds(1), path);
        }

        // The writer lock files and the commit counter stay plain, as in a store that had a key from the start.
        Assert.True(File.Exists(Path.Combine(store.Directory, "_transactions", "commits.json")));
        Assert.False(JsonColdStorePayloadCodec.IsEnvelope(File.ReadAllBytes(Path.Combine(store.Directory, "_transactions", "commits.json"))));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(store.Directory, "_snapshots"), "*", SearchOption.AllDirectories))
        {
            var documented = file.Contains($"{Path.DirectorySeparatorChar}_locks{Path.DirectorySeparatorChar}")
                || file.EndsWith(".jsonl", StringComparison.Ordinal)
                || Path.GetFileName(file) == "commits.json"
                || Path.GetFileName(file) == "_snapshot.json";
            if (!documented)
                Assert.True(JsonColdStorePayloadCodec.IsEnvelope(File.ReadAllBytes(file)), file);
        }
    }

    [Fact]
    public async Task AHandBrokenPlainRecordIsKeptEncryptedAndItsReadStillNamesTheFile()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var recordsDirectory = Directory.GetDirectories(Path.Combine(store.Directory, "entities"))
            .Single(path => JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path)).EndsWith("Customer", StringComparison.Ordinal));
        var brokenPath = Path.Combine(recordsDirectory, "records", "broken.json");
        File.WriteAllText(brokenPath, $"{{\"Id\": \"broken\", \"Name\": \"{Marker("BROKEN")}\", \"City\": }}");

        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, [Marker("BROKEN")]));
        Assert.False(File.Exists(brokenPath));
        var convertedName = NamesOf(Configure(Variant.Plain, key).Build(store.Directory), Path.GetFileName(recordsDirectory))
            .Name(JsonColdStoreNameEncoder.DecodeRecordName("broken")) + ".jcs";
        var convertedPath = Path.Combine(recordsDirectory, "records", convertedName);
        Assert.True(File.Exists(convertedPath));

        await using var context = new StoreContext(store.Directory, Configure(Variant.Plain, key));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => context.Database.ReadJsonColdStoreAsync<Customer>("broken"));
        Assert.Contains(convertedName, exception.Message);
        // The text is still there, inside the envelope.
        var kept = JsonColdStorePayloadCodec.Decode(File.ReadAllBytes(convertedPath), Configure(Variant.Plain, key).Build(store.Directory), JsonColdStoreFilePath.In(store.Directory, convertedPath));
        Assert.Contains(Marker("BROKEN"), Encoding.UTF8.GetString(kept));
    }

    [Fact]
    public async Task AHandWrittenRecordWithCommentsReadsTheSameAfterTheConversion()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var recordsDirectory = Directory.GetDirectories(Path.Combine(store.Directory, "entities"))
            .Single(path => JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path)).EndsWith("Customer", StringComparison.Ordinal));
        File.WriteAllText(
            Path.Combine(recordsDirectory, "records", "edited.json"),
            "\ufeff{ // edited by hand\n \"Id\": \"edited\", \"Name\": \"n\", \"City\": \"c\", \"Code\": \"edited-code\", }\n");

        var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain);
        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);
        var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);

        Assert.Equal(
            before.Customers.Single(c => c.Id == "edited"),
            after.Customers.Single(c => c.Id == "edited"));
    }

    [Fact]
    public async Task OpeningAnEncryptedStoreWithoutTheKeyIsRefused()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        await using var context = new StoreContext(store.Directory, Configure(Variant.Plain));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Database.ReadJsonColdStoreAsync<Customer>("new"));
        context.Customers.Add(NewCustomer(9));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task RequireEncryptedStoreStillRefusesAPlainStoreBeforeAnythingIsWritten()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var before = Snapshot(store.Directory);
        using var key = NewKey();

        await using (var context = new StoreContext(
            store.Directory,
            builder => builder.UseFsyncOnWrite(false).UseEncryption(new JsonColdStoreEncryptionOptions
            {
                Key = key,
                RequireEncryptedStore = true,
            })))
        {
            context.Customers.Add(NewCustomer(9));
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Contains("requires an encrypted", exception.Message);
        }

        Assert.Equal(before, Snapshot(store.Directory));
    }

    [Fact]
    public async Task TheWarningAppearsOnceAndNotOnTheNextOpen()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();

        await AddKeyAndSaveAsync(store, key, logged: true);
        var first = LogSink.For(store.Directory);
        await using (var context = new StoreContext(store.Directory, Configure(Variant.Plain, key), logged: true))
        {
            context.Customers.Add(NewCustomer(10));
            await context.SaveChangesAsync();
        }

        var line = Assert.Single(first);
        Assert.Contains("JSONColdStore encrypted an existing plain store", line);
        Assert.Contains("Copies and backups made before may still hold plain text.", line);
        Assert.Single(LogSink.For(store.Directory));
    }

    [Fact]
    public async Task EnsureCreatedAndARebuildAlsoEncryptAndWarn()
    {
        var created = await BuildPlainStoreAsync(Variant.Plain);
        var rebuilt = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();

        await using (var context = new StoreContext(created.Directory, Configure(Variant.Plain, key), logged: true))
            await context.Database.EnsureCreatedAsync();
        await using (var context = new StoreContext(rebuilt.Directory, Configure(Variant.Plain, key), logged: true))
            await context.Database.RebuildJsonColdStoreIndexesAsync();

        Assert.Empty(FindMarkers(created.Directory, created.Markers));
        Assert.Empty(FindMarkers(rebuilt.Directory, rebuilt.Markers));
        Assert.Single(LogSink.For(created.Directory));
        Assert.Single(LogSink.For(rebuilt.Directory));
    }

    [Fact]
    public async Task ATransactionCommitAndASnapshotAlsoEncryptAndWarn()
    {
        var committed = await BuildPlainStoreAsync(Variant.Plain);
        var snapshotted = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();

        await using (var context = new StoreContext(committed.Directory, Configure(Variant.Plain, key), logged: true))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Customers.Add(NewCustomer(11));
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using (var context = new StoreContext(snapshotted.Directory, Configure(Variant.Plain, key), logged: true))
            await context.Database.CreateJsonColdStoreSnapshotAsync();

        Assert.Empty(FindMarkers(committed.Directory, committed.Markers));
        Assert.Empty(FindMarkers(snapshotted.Directory, snapshotted.Markers));
        Assert.Single(LogSink.For(committed.Directory));
        Assert.Single(LogSink.For(snapshotted.Directory));
    }

    [Fact]
    public async Task TheDiagnosticsReportTheConversion()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        await using (var context = new StoreContext(store.Directory, Configure(Variant.Plain, key)))
        {
            var pending = await context.Database.GetJsonColdStoreDiagnosticsAsync();
            Assert.Null(pending.EncryptedExistingStoreAt);
            Assert.Equal(0, pending.EncryptedExistingFileCount);
            Assert.False(pending.EncryptionPending);
        }

        var started = DateTimeOffset.UtcNow;
        await AddKeyAndSaveAsync(store, key);

        await using var after = new StoreContext(store.Directory, Configure(Variant.Plain, key));
        var diagnostics = await after.Database.GetJsonColdStoreDiagnosticsAsync();
        Assert.True(diagnostics.EncryptionEnabled);
        Assert.False(diagnostics.EncryptionPending);
        Assert.InRange(diagnostics.EncryptedExistingStoreAt!.Value, started.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.True(diagnostics.EncryptedExistingFileCount >= 10);
        Assert.Equal(0, diagnostics.PlaintextProtectedDocumentCount);
    }

    [Fact]
    public async Task AStoreCreatedWithAKeyIsUnchangedAndDoesNoExtraWork()
    {
        var directory = NewDirectory();
        using var key = NewKey();
        await using (var context = new StoreContext(directory, Configure(Variant.Plain, key), logged: true))
        {
            context.Customers.Add(NewCustomer(1));
            await context.SaveChangesAsync();
            context.Customers.Add(NewCustomer(2));
            await context.SaveChangesAsync();
        }

        Assert.Empty(LogSink.For(directory));
        var metadata = ReadStoreMetadata(directory, key);
        Assert.DoesNotContain("ncryptionPending", metadata);
        Assert.DoesNotContain("ncryptedExisting", metadata);
        // One commit per save: no conversion batch was written.
        Assert.Equal(2, await CountCommitsAsync(directory));
    }

    [Fact]
    public async Task ALostStoreMetadataFileWithAKeyConvertsTheRest()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        File.Delete(Path.Combine(store.Directory, "_store.json"));
        var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain, expectStoreFile: false);

        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, [.. store.Markers, Marker("NEW")]));
        var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);
        Assert.Equal(before.Customers.OrderBy(c => c.Id), after.Customers.Where(c => c.Id != "new").OrderBy(c => c.Id));
        Assert.False((await GetDiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    /// <summary>The record file names of the encrypted store the options point at, for one of its folders.</summary>
    internal static JsonColdStoreRecordNames NamesOf(
        JsonColdStoreOptions options,
        string folder,
        bool oldLayout = false)
    {
        var files = new JsonColdStoreFileBinding();
        files.Take(new JsonColdStoreCatalog(options).LoadAndValidateAsync().GetAwaiter().GetResult());
        var bound = options with { Files = files };
        return oldLayout
            ? JsonColdStoreRecordNames.ForOldLayout(bound, folder)
            : JsonColdStoreRecordNames.For(bound, folder);
    }

    /// <summary>A path of an encrypted store with a sealed file name turned back into the name made of the key.</summary>
    internal static string KeyNamePath(JsonColdStoreOptions options, string relative)
    {
        var parts = relative.Split('/', '\\');
        var name = Path.GetFileNameWithoutExtension(parts[^1]);
        if (!JsonColdStoreSealedNames.IsSealed(name) && !JsonColdStoreSealedNames.IsLong(name))
            return relative;

        var extension = Path.GetExtension(parts[^1]);
        if (parts.Length == 4 && parts[2] == "records")
            parts[3] = JsonColdStoreNameEncoder.EncodeRecordName(NamesOf(options, parts[1]).Id(name)) + extension;
        else if (parts.Length >= 2)
            parts[^1] = NamesOf(options, parts[^2], oldLayout: true).OldLayoutId(name) + extension;

        return string.Join('/', parts);
    }

    /// <summary>Every hashes.json is encrypted and holds, for each record file, the SHA-256 of that file's bytes.</summary>
    internal static int AssertHashesMatchTheFiles(string directory, JsonColdStoreOptions options)
    {
        var checkedHashes = 0;
        foreach (var entityDirectory in Directory.GetDirectories(Path.Combine(directory, "entities")))
        {
            var hashBytes = File.ReadAllBytes(Path.Combine(entityDirectory, "hashes.json"));
            Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(hashBytes));
            var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(
                JsonColdStorePayloadCodec.Decode(hashBytes, options, JsonColdStoreFilePath.In(directory, Path.Combine(entityDirectory, "hashes.json"))))!;
            foreach (var file in Directory.GetFiles(Path.Combine(entityDirectory, "records")))
            {
                var recordId = NamesOf(options, Path.GetFileName(entityDirectory)).Id(Path.GetFileNameWithoutExtension(file));
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))), hashes[recordId]);
                checkedHashes++;
            }

            Assert.Equal(Directory.GetFiles(Path.Combine(entityDirectory, "records")).Length, hashes.Count);
        }

        return checkedHashes;
    }

    // ----- building a plain store -------------------------------------------------------------

    internal sealed record PlainStore(string Directory, Variant Variant, IReadOnlyList<string> Markers, IReadOnlyDictionary<string, DateTime> KeptTimes);

    internal static async Task<PlainStore> BuildPlainStoreAsync(Variant variant)
    {
        var directory = NewDirectory();
        await using (var context = new StoreContext(directory, Configure(variant)))
        {
            for (var i = 1; i <= 5; i++)
                context.Customers.Add(NewCustomer(i));
            for (var i = 1; i <= 4; i++)
                context.Tickets.Add(NewTicket(i));
            await context.SaveChangesAsync();
            await context.Database.CreateJsonColdStoreSnapshotAsync();
        }

        var kept = new Dictionary<string, DateTime>();
        var old = DateTime.UtcNow.AddDays(-2);

        // A quarantined record, one kept by a repair, a failed manifest and an event log written before the key.
        kept[WritePlain(directory, ["_quarantine", "records", "20200101000000000000-aaaa-q.json"], Json("q", Marker("QUAR")), old)] = old;
        kept[WritePlain(directory, ["_quarantine", "kept", "q2.json"], Json("q2", Marker("KEPT")), old)] = old;
        kept[WritePlain(directory, ["_transactions", "failed", "bbbb.json"], $"{{\"manifestId\":\"bbbb\",\"note\":\"{Marker("FAILED")}\"}}", old)] = old;
        kept[WritePlain(
            directory,
            ["_events", "20200101.jsonl"],
            "{\"formatVersion\":1,\"protected\":false,\"event\":{\"createdAt\":\"2020-01-01T00:00:00+00:00\",\"eventType\":\"x\",\"detail\":\""
            + Marker("EVENT") + "\"}}\n",
            old)] = old;

        // The old layout: <Type>/<id>.json, a plain index shard and a key-scoped index folder.
        WritePlain(directory, ["Customer", "legacy1.json"], Json("legacy1", Marker("LEGACY")), old);
        WritePlain(directory, ["Customer", "_index_City.json"], $"{{\"{Marker("LEGIDX")}\":[\"legacy1\"]}}", old);
        WritePlain(directory, ["Customer", "_index_Other", "6f9619ff-8b86-d011-b42d-00c04fc964ff.json"], $"[\"{Marker("LEGDIR")}\"]", old);

        var markers = Markers(1, 5).Concat(TicketMarkers(1, 4))
            .Concat(new[] { "QUAR", "KEPT", "FAILED", "EVENT", "LEGACY", "LEGIDX", "LEGDIR" }.Select(Marker))
            .ToList();
        return new PlainStore(directory, variant, markers, kept);
    }

    private static string Json(string id, string name) =>
        $"{{\"Id\":\"{id}\",\"Name\":\"{name}\",\"City\":\"x\",\"Code\":\"{id}-code\"}}";

    private static string WritePlain(string directory, string[] segments, string content, DateTime lastWrite)
    {
        var path = Path.Combine(new[] { directory }.Concat(segments).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, lastWrite);
        return path;
    }

    private static async Task AddKeyAndSaveAsync(PlainStore store, JsonColdStoreEncryptionKey key, bool logged = false)
    {
        await using var context = new StoreContext(store.Directory, Configure(store.Variant, key), logged);
        context.Customers.Add(new Customer { Id = "new", Name = Marker("NEW"), City = "newcity", Code = "newcode" });
        await context.SaveChangesAsync();
    }

    // ----- reading back ------------------------------------------------------------------------

    internal sealed record Everything(List<Customer> Customers, List<Ticket> Tickets, Customer? Legacy);

    private static async Task<Everything> ReadEverythingAsync(
        string directory,
        JsonColdStoreEncryptionKey? key,
        Variant variant,
        bool expectStoreFile = true)
    {
        await using var context = new StoreContext(directory, Configure(variant, key));
        var customers = (await context.Database.ScanJsonColdStoreAsync<Customer>()).ToList();
        var tickets = (await context.Database.ScanJsonColdStoreAsync<Ticket>()).ToList();
        var legacy = await context.Database.ReadJsonColdStoreAsync<Customer>("legacy1");
        Assert.True(!expectStoreFile || File.Exists(Path.Combine(directory, "_store.json")));
        return new Everything(customers, tickets, legacy);
    }

    private static async Task<JsonColdStoreDiagnosticsResult> GetDiagnosticsAsync(string directory, JsonColdStoreEncryptionKey key)
    {
        await using var context = new StoreContext(directory, Configure(Variant.Plain, key));
        return await context.Database.GetJsonColdStoreDiagnosticsAsync();
    }

    private static string ReadStoreMetadata(string directory, JsonColdStoreEncryptionKey key)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, "_store.json"));
        if (!JsonColdStorePayloadCodec.IsEnvelope(bytes))
            return Encoding.UTF8.GetString(bytes);

        var options = new JsonColdStoreOptionsBuilder(directory).UseEncryptionKey(key).Build();
        return Encoding.UTF8.GetString(JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.Of("_store.json")));
    }

    private static async Task<int> CountCommitsAsync(string directory)
    {
        var text = await File.ReadAllTextAsync(Path.Combine(directory, "_transactions", "commits.json"));
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("commits").GetInt32();
    }

    // ----- the search for plain text -----------------------------------------------------------

    /// <summary>Every file under the folder against every marker as UTF-8, UTF-16LE and base64 at all three alignments.</summary>
    internal static List<string> FindMarkers(string directory, IEnumerable<string> markers)
    {
        var hits = new List<string>();
        var needles = markers.SelectMany(marker => Needles(marker).Select(needle => (marker, needle))).ToList();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            foreach (var (marker, needle) in needles)
            {
                if (bytes.AsSpan().IndexOf(needle) >= 0)
                    hits.Add($"{Path.GetRelativePath(directory, file)}: {marker}");
            }
        }

        return hits;
    }

    private static IEnumerable<byte[]> Needles(string marker)
    {
        var utf8 = Encoding.UTF8.GetBytes(marker);
        yield return utf8;
        yield return Encoding.Unicode.GetBytes(marker);
        for (var lead = 0; lead < 3; lead++)
        {
            var padded = new byte[lead].Concat(utf8).ToArray();
            var text = Convert.ToBase64String(padded).TrimEnd('=');
            var skip = lead == 0 ? 0 : lead + 1;
            var trailing = padded.Length % 3 == 0 ? 0 : 1;
            yield return Encoding.ASCII.GetBytes(text[skip..^trailing]);
        }
    }

    internal static Dictionary<string, string> Snapshot(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}_locks{Path.DirectorySeparatorChar}"))
            .ToDictionary(
                file => Path.GetRelativePath(directory, file),
                file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    [Fact]
    public async Task TheEventLogGetsOneLineForTheConversion()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        var options = Configure(Variant.Plain, key).Build(store.Directory);
        var eventTypes = Directory.GetFiles(Path.Combine(store.Directory, "_events"), "*.jsonl")
            .SelectMany(path => File.ReadAllLines(path).Select(text => (File: Path.GetFileName(path), Text: text)))
            .Where(entry => entry.Text.Length > 0)
            .Select(entry => (entry.File, Line: JsonDocument.Parse(entry.Text).RootElement))
            .Select(entry => entry.Line.GetProperty("protected").GetBoolean()
                ? JsonDocument.Parse(JsonColdStorePayloadCodec.Decode(
                    Convert.FromBase64String(entry.Line.GetProperty("payload").GetString()!),
                    options, JsonColdStoreFilePath.Of("_events", entry.File))).RootElement.GetProperty("eventType").GetString()
                : entry.Line.GetProperty("event").GetProperty("eventType").GetString())
            .ToList();

        Assert.Equal(1, eventTypes.Count(type => type == "store.encrypted-existing"));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(store.Directory, "_events"), "*.jsonl").SelectMany(File.ReadAllLines),
            line => line.Contains("\"protected\":false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASnapshotWithoutItsStoreMetadataIsConvertedToo()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var snapshot = Directory.GetDirectories(Path.Combine(store.Directory, "_snapshots")).Single();
        File.Delete(Path.Combine(snapshot, "_store.json"));
        using var key = NewKey();

        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, store.Markers));
        Assert.True(JsonColdStorePayloadCodec.IsEnvelope(File.ReadAllBytes(Path.Combine(snapshot, "_store.json"))));
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(Path.Combine(snapshot, "_model.json"))));
    }

    [Fact]
    public async Task AnIncompleteSnapshotFolderOfAPlainStoreIsDeletedWhenTheKeyIsAdded()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var snapshot = Directory.GetDirectories(Path.Combine(store.Directory, "_snapshots")).Single();
        var incomplete = Path.Combine(store.Directory, "_snapshots", ".incomplete-20000101000000000000000-x");
        CopyDirectory(snapshot, incomplete);
        File.Delete(Path.Combine(incomplete, "_snapshot.json"));
        Assert.NotEmpty(FindMarkers(incomplete, store.Markers));
        using var key = NewKey();

        await AddKeyAndSaveAsync(store, key);

        Assert.False(Directory.Exists(incomplete));
        Assert.Empty(FindMarkers(store.Directory, store.Markers));
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    // ----- batches, cancellation and interruptions ---------------------------------------------

    private sealed class SimulatedCrash : Exception;

    /// <summary>Opens a writer session on the store with the conversion settings and closes it again.</summary>
    private static async Task OpenAsync(
        PlainStore store,
        JsonColdStoreEncryptionKey key,
        JsonColdStoreEncryptionConversionSettings settings,
        CancellationToken cancellationToken = default)
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            Configure(store.Variant, key).Build(store.Directory),
            acquireWriterLock: true,
            cancellationToken,
            settings,
            ["Customer", "Ticket", "Note"]);
    }

    /// <summary>The names and decoded contents of the records, indexes and the model: what a batch size must not change.</summary>
    private static SortedDictionary<string, string> ReadDecoded(string directory, JsonColdStoreOptions options)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file);
            if (!(relative.StartsWith("entities", StringComparison.Ordinal) || relative == "_model.json"))
                continue;

            var bytes = File.ReadAllBytes(file);
            Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes), relative);
            var text = Encoding.UTF8.GetString(JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.In(directory, file)));
            // The hashes are of encrypted bytes, which differ by nonce; their keys are what must agree.
            // Two stores give one record two sealed names.
            result[KeyNamePath(options, relative)] = relative.EndsWith("hashes.json", StringComparison.Ordinal)
                ? string.Join(",", JsonSerializer.Deserialize<Dictionary<string, string>>(text)!.Keys.Order())
                : System.Text.RegularExpressions.Regex.Replace(text, "\"createdAt\": \"[^\"]*\"", "\"createdAt\": \"-\"");
        }

        return result;
    }

    [Fact]
    public async Task BatchSizesOneAndTwoHundredFiftySixGiveTheSameResult()
    {
        var one = await BuildPlainStoreAsync(Variant.Plain);
        var many = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        var batchesOne = 0;
        var batchesMany = 0;

        await OpenAsync(one, key, new() { BatchFiles = 1, AfterStep = step => batchesOne += step == "batch" ? 1 : 0 });
        await OpenAsync(many, key, new() { BatchFiles = 256, AfterStep = step => batchesMany += step == "batch" ? 1 : 0 });

        var options = Configure(Variant.Plain, key);
        Assert.Equal(
            ReadDecoded(many.Directory, options.Build(many.Directory)),
            ReadDecoded(one.Directory, options.Build(one.Directory)));
        Assert.Empty(FindMarkers(one.Directory, one.Markers));
        Assert.Empty(FindMarkers(many.Directory, many.Markers));
        Assert.True(batchesOne > batchesMany, $"{batchesOne} batches of one file, {batchesMany} of up to 256");
        AssertHashesMatchTheFiles(one.Directory, options.Build(one.Directory));
        AssertHashesMatchTheFiles(many.Directory, options.Build(many.Directory));
    }

    [Fact]
    public async Task ABatchEndsAtTheByteLimitToo()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        var batches = 0;

        await OpenAsync(store, key, new() { BatchBytes = 1, AfterStep = step => batches += step == "batch" ? 1 : 0 });

        Assert.True(batches >= 10, $"{batches} batches");
        Assert.Empty(FindMarkers(store.Directory, store.Markers));
    }

    [Fact]
    public async Task CancellingBetweenBatchesFailsTheOpenAndTheNextOpenFinishes()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain);
        using var key = NewKey();
        using var cancellation = new CancellationTokenSource();
        var batches = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(
            store,
            key,
            new()
            {
                BatchFiles = 1,
                AfterStep = step =>
                {
                    if (step == "batch" && ++batches == 3)
                        cancellation.Cancel();
                },
            },
            cancellation.Token));

        Assert.True((await GetDiagnosticsAsync(store.Directory, key)).EncryptionPending);
        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, [.. store.Markers, Marker("NEW")]));
        var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);
        Assert.Equal(before.Customers.OrderBy(c => c.Id), after.Customers.Where(c => c.Id != "new").OrderBy(c => c.Id));
        Assert.False((await GetDiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    [Fact]
    public async Task AStoreWithATextKeyOf186BytesIsEncryptedAlsoAfterAStop()
    {
        var directory = NewDirectory();
        var id = new string('K', 186);
        await using (var context = new StoreContext(directory, Configure(Variant.Plain)))
        {
            context.Customers.Add(new Customer { Id = id, Name = Marker("LONG"), City = "city", Code = "code" });
            context.Customers.Add(NewCustomer(1));
            await context.SaveChangesAsync();
        }

        // The longest key whose record file name fits into 255 characters. A quarantined copy is a file the
        // conversion replaces under its own name, through a temporary file.
        var record = Assert.Single(
            Directory.GetFiles(Path.Combine(directory, "entities"), "*", SearchOption.AllDirectories),
            file => Path.GetFileName(file).Length >= 254);
        var quarantined = Path.Combine(directory, "_quarantine", "records", Path.GetFileName(record));
        Directory.CreateDirectory(Path.GetDirectoryName(quarantined)!);
        File.Copy(record, quarantined);
        var store = new PlainStore(directory, Variant.Plain, [], new Dictionary<string, DateTime>());
        using var key = NewKey();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(
            store,
            key,
            new()
            {
                AfterStep = step =>
                {
                    if (step == "entities")
                        throw new OperationCanceledException("stop");
                },
            }));
        // What a process killed while it writes a file with a long name leaves behind.
        var leftover = Path.Combine(Path.GetDirectoryName(record)!, ".tmp-0123456789abcdef0123456789abcdef");
        File.WriteAllText(leftover, Marker("LEFTOVER"));

        await using (var context = new StoreContext(directory, Configure(Variant.Plain, key)))
        {
            context.Customers.Add(NewCustomer(2));
            await context.SaveChangesAsync();
            var read = await context.Database.ReadJsonColdStoreAsync<Customer>(id);
            Assert.Equal(Marker("LONG"), read!.Name);
        }

        Assert.False(File.Exists(leftover));
        Assert.Empty(FindMarkers(directory, [Marker("LONG")]));
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(File.ReadAllBytes(quarantined)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterruptedConversionIsFinishedWithAndWithoutRequireEncryptedStore(bool requireEncryptedStore)
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain);
        using var key = NewKey();
        using var cancellation = new CancellationTokenSource();
        var batches = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(
            store,
            key,
            new()
            {
                BatchFiles = 1,
                AfterStep = step =>
                {
                    if (step == "batch" && ++batches == 3)
                        cancellation.Cancel();
                },
            },
            cancellation.Token));

        await using (var context = new StoreContext(
            store.Directory,
            builder => builder.UseFsyncOnWrite(false).UseEncryption(new JsonColdStoreEncryptionOptions
            {
                Key = key,
                RequireEncryptedStore = requireEncryptedStore,
            })))
        {
            context.Customers.Add(new Customer { Id = "new", Name = Marker("NEW"), City = "newcity", Code = "newcode" });
            await context.SaveChangesAsync();
        }

        Assert.Empty(FindMarkers(store.Directory, [.. store.Markers, Marker("NEW")]));
        var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);
        Assert.Equal(before.Customers.OrderBy(c => c.Id), after.Customers.Where(c => c.Id != "new").OrderBy(c => c.Id));
        Assert.False((await GetDiagnosticsAsync(store.Directory, key)).EncryptionPending);
    }

    // xunit runs the tests of one class one after another, so the longest one has a class of its own.
    public sealed class Part2
    {
        [Fact]
        public Task AConversionStoppedAfterEveryBatchAndStepIsFinishedByTheNextOpen() => StopAfterEveryBatchAndStepAsync();
    }

    private static async Task StopAfterEveryBatchAndStepAsync()
    {
        var steps = new List<string>();
        var counted = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        await OpenAsync(counted, key, new() { BatchFiles = 1, AfterStep = steps.Add });
        Assert.Contains("switched", steps);
        Assert.Contains("pending-cleared", steps);
        Assert.True(steps.Count >= 20, string.Join(",", steps));

        for (var stop = 1; stop < steps.Count; stop++)
        {
            var store = await BuildPlainStoreAsync(Variant.Plain);
            var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain);
            var calls = 0;
            await Assert.ThrowsAsync<SimulatedCrash>(() => OpenAsync(
                store,
                key,
                new() { BatchFiles = 1, AfterStep = _ => { if (++calls == stop) throw new SimulatedCrash(); } }));

            // Whatever was left, a store that has the key is never opened without it ...
            await using (var context = new StoreContext(store.Directory, Configure(Variant.Plain)))
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.ReadJsonColdStoreAsync<Customer>("c1"));

            // ... and the next writer finishes the work.
            await AddKeyAndSaveAsync(store, key);

            var label = $"stopped after call {stop} ({steps[stop - 1]})";
            Assert.True(FindMarkers(store.Directory, [.. store.Markers, Marker("NEW")]).Count == 0, label);
            var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);
            Assert.True(
                before.Customers.OrderBy(c => c.Id).SequenceEqual(after.Customers.Where(c => c.Id != "new").OrderBy(c => c.Id)),
                label);
            Assert.True(before.Tickets.OrderBy(t => t.Id).SequenceEqual(after.Tickets.OrderBy(t => t.Id)), label);
            Assert.Equal(before.Legacy, after.Legacy);
            var diagnostics = await GetDiagnosticsAsync(store.Directory, key);
            Assert.False(diagnostics.EncryptionPending, label);
            Assert.Equal(0, diagnostics.PendingManifestCount);
            Assert.Equal(0, diagnostics.StagedWriteCount);
            AssertHashesMatchTheFiles(store.Directory, Configure(Variant.Plain, key).Build(store.Directory));
        }
    }

    [Fact]
    public async Task ADeadWriterMidConversionLeavesAStoreThatVersion020WouldStillReadByContent()
    {
        // 0.2.0 reads records and documents by content; this checks the half-converted layout it would meet:
        // some records encrypted, some plain, the index and hash documents in either form.
        var store = await BuildPlainStoreAsync(Variant.Plain);
        using var key = NewKey();
        var calls = 0;
        await Assert.ThrowsAsync<SimulatedCrash>(() => OpenAsync(
            store,
            key,
            new() { BatchFiles = 1, AfterStep = _ => { if (++calls == 4) throw new SimulatedCrash(); } }));

        var recordFiles = Directory.EnumerateFiles(Path.Combine(store.Directory, "entities"), "*", SearchOption.AllDirectories)
            .Where(file => file.Contains($"{Path.DirectorySeparatorChar}records{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.Contains(recordFiles, file => file.EndsWith(".jcs", StringComparison.Ordinal));
        Assert.Contains(recordFiles, file => file.EndsWith(".json", StringComparison.Ordinal));
        Assert.Contains("\"encryptionPending\": true", ReadStoreMetadata(store.Directory, key));
    }

    [Fact]
    public async Task OldLayoutRecordsAreEncryptedAndTheirPlainIndexFilesAreGoneSoTheReaderFallsBackToTheRecords()
    {
        var directory = NewDirectory();
        var guid = "6f9619ff-8b86-d011-b42d-00c04fc964ff";
        WritePlain(directory, ["Customer", "a.json"], Json("a", "oldA").Replace("\"x\"", "\"cityA\""), DateTime.UtcNow);
        WritePlain(directory, ["Customer", "b.json"], Json("b", "oldB").Replace("\"x\"", "\"cityB\""), DateTime.UtcNow);
        WritePlain(directory, ["Customer", "_index_City.json"], "{\"cityA\":[\"a\"],\"cityB\":[\"a\"]}", DateTime.UtcNow);
        WritePlain(directory, ["Customer", "_index_Code", guid + ".json"], "[\"a\"]", DateTime.UtcNow);
        using var key = NewKey();

        await using (var context = new StoreContext(directory, Configure(Variant.Plain, key)))
        {
            context.Tickets.Add(NewTicket(1));
            await context.SaveChangesAsync();
        }

        var oldNames = NamesOf(Configure(Variant.Plain, key).Build(directory), "Customer", oldLayout: true);
        foreach (var name in new[] { "a", "b" }.Select(id => oldNames.OldLayoutName(id) + ".json"))
        {
            var bytes = File.ReadAllBytes(Path.Combine(directory, "Customer", name));
            Assert.Equal(0x01, bytes[0]);
            Assert.DoesNotContain("old", Encoding.UTF8.GetString(bytes));
        }

        Assert.False(File.Exists(Path.Combine(directory, "Customer", "_index_City.json")));
        Assert.False(Directory.Exists(Path.Combine(directory, "Customer", "_index_Code")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(directory, "Customer")));
        Assert.Empty(FindMarkers(directory, ["cityA", "cityB", "oldA", "oldB"]));

        // The deleted index said cityB holds record a, which was wrong; the records decide now.
        await using var reader = new StoreContext(directory, Configure(Variant.Plain, key));
        Assert.Equal("oldA", (await reader.Database.ReadJsonColdStoreAsync<Customer>("a"))!.Name);
        var byCity = await reader.Database.ReadJsonColdStoreIndexAsync<Customer>(nameof(Customer.City), "cityB");
        Assert.Equal("b", Assert.Single(byCity).Id);
        Assert.Equal(["a", "b"], (await reader.Database.ScanJsonColdStoreAsync<Customer>()).Select(c => c.Id).Order());
    }

    [Fact]
    public async Task OneRecordUnderSeveralNamesKeepsTheContentThatIsReadFirst()
    {
        var store = await BuildPlainStoreAsync(Variant.Plain);
        var recordsDirectory = Path.Combine(
            Directory.GetDirectories(Path.Combine(store.Directory, "entities"))
                .Single(path => JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path)).EndsWith("Customer", StringComparison.Ordinal)),
            "records");
        // c1 exists as c1.json; an older .jcs copy of the same record sits beside it and is never read.
        var readFirst = Path.Combine(recordsDirectory, "c1.json");
        Assert.True(File.Exists(readFirst));
        var stale = Path.Combine(recordsDirectory, "c1.jcs");
        File.WriteAllText(stale, Json("c1", Marker("STALE")));
        var before = await ReadEverythingAsync(store.Directory, key: null, Variant.Plain);
        Assert.Equal(Marker("NAME1"), before.Customers.Single(c => c.Id == "c1").Name);

        using var key = NewKey();
        await AddKeyAndSaveAsync(store, key);

        Assert.Empty(FindMarkers(store.Directory, [Marker("STALE"), Marker("NAME1")]));
        Assert.False(File.Exists(readFirst));
        var converted = NamesOf(
                Configure(Variant.Plain, key).Build(store.Directory),
                Path.GetFileName(Path.GetDirectoryName(recordsDirectory))!)
            .Name(JsonColdStoreNameEncoder.DecodeRecordName("c1")) + ".jcs";
        Assert.True(File.Exists(Path.Combine(recordsDirectory, converted)));
        var after = await ReadEverythingAsync(store.Directory, key, Variant.Plain);
        Assert.Equal(Marker("NAME1"), after.Customers.Single(c => c.Id == "c1").Name);
        Assert.Equal(5 + 1, after.Customers.Count(c => c.Id != "legacy1"));
    }

    // ----- fixtures ----------------------------------------------------------------------------

    internal static string Marker(string name) => $"MARK{name}Z9";

    private static IEnumerable<string> Markers(int from, int to) =>
        Enumerable.Range(from, to - from + 1).SelectMany(i => new[] { $"NAME{i}", $"CITY{i}", $"CODE{i}" }.Select(Marker));

    private static IEnumerable<string> TicketMarkers(int from, int to) =>
        Enumerable.Range(from, to - from + 1).SelectMany(i => new[] { $"SUBJ{i}", $"TAG{i}" }.Select(Marker));

    internal static Customer NewCustomer(int i) =>
        new() { Id = $"c{i}", Name = Marker($"NAME{i}"), City = Marker($"CITY{i}"), Code = Marker($"CODE{i}") };

    internal static Ticket NewTicket(int i) =>
        new() { Id = i, Subject = Marker($"SUBJ{i}"), Tag = Marker($"TAG{i}") };

    internal static JsonColdStoreEncryptionKey NewKey() =>
        JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

    internal static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-encrypt-existing-tests", Guid.NewGuid().ToString("N"));

    internal static ConfiguredOptions Configure(Variant variant, JsonColdStoreEncryptionKey? key = null) =>
        new(variant, key);

    internal sealed record ConfiguredOptions(Variant Variant, JsonColdStoreEncryptionKey? Key)
    {
        public static implicit operator Action<JsonColdStoreOptionsBuilder>(ConfiguredOptions options) => options.Apply;

        internal void Apply(JsonColdStoreOptionsBuilder builder)
        {
            builder.UseFsyncOnWrite(false).UseEventLog(true, TimeSpan.FromDays(7));
            if (Variant is Variant.Compressed or Variant.CompressedAndChecksummed)
                builder.UseCompression(JsonColdStoreCompression.Brotli);
            if (Variant is Variant.Checksummed or Variant.CompressedAndChecksummed)
                builder.UseChecksums();
            if (Key is not null)
                builder.UseEncryptionKey(Key);
        }

        internal JsonColdStoreOptions Build(string directory)
        {
            var builder = new JsonColdStoreOptionsBuilder(directory);
            Apply(builder);
            return builder.Build();
        }
    }

    public sealed class Customer : IEquatable<Customer>
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public string City { get; set; } = "";

        public string Code { get; set; } = "";

        public bool Equals(Customer? other) =>
            other is not null && Id == other.Id && Name == other.Name && City == other.City && Code == other.Code;

        public override bool Equals(object? obj) => Equals(obj as Customer);

        public override int GetHashCode() => Id.GetHashCode();
    }

    public sealed class Ticket : IEquatable<Ticket>
    {
        public int Id { get; set; }

        public string Subject { get; set; } = "";

        public string Tag { get; set; } = "";

        public bool Equals(Ticket? other) =>
            other is not null && Id == other.Id && Subject == other.Subject && Tag == other.Tag;

        public override bool Equals(object? obj) => Equals(obj as Ticket);

        public override int GetHashCode() => Id;
    }

    internal sealed class StoreContext(string directory, Action<JsonColdStoreOptionsBuilder> configure, bool logged = false)
        : DbContext
    {
        public DbSet<Customer> Customers => Set<Customer>();

        public DbSet<Ticket> Tickets => Set<Ticket>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.UseJsonColdStoreDatabase(directory, configure);
            if (logged)
            {
                options.LogTo(
                    (id, level) => level >= LogLevel.Warning,
                    data => LogSink.Write(data.EventId.Id, data.ToString()));
                options.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(entity =>
            {
                entity.HasKey(customer => customer.Id);
                entity.HasIndex(customer => customer.City);
                entity.HasIndex(customer => customer.Code).IsUnique();
            });
            modelBuilder.Entity<Ticket>(entity =>
            {
                entity.HasKey(ticket => ticket.Id);
                entity.Property(ticket => ticket.Id).ValueGeneratedNever();
                entity.HasIndex(ticket => ticket.Tag);
            });
        }
    }

    /// <summary>
    /// Warnings written through EF's logger, kept per store folder because every message names it. The tests
    /// here are about the encryption warnings, so they ask by event id (63001 by default, 63002 for the
    /// folders that were not encrypted); other warnings of the store, such as kept saves, are not theirs.
    /// </summary>
    internal static class LogSink
    {
        private static readonly ConcurrentQueue<(int Id, string Line)> Lines = new();

        internal static void Write(int eventId, string line) => Lines.Enqueue((eventId, line));

        internal static List<string> For(string directory, params int[] eventIds) =>
            [.. Lines
                .Where(entry => (eventIds.Length == 0 ? entry.Id == 63001 : eventIds.Contains(entry.Id))
                    && entry.Line.Contains(directory, StringComparison.Ordinal))
                .Select(entry => entry.Line)];
    }
}
