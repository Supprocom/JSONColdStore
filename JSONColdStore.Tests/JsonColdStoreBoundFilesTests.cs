using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using static JSONColdStore.Tests.JsonColdStoreEncryptExistingStoreTests;

namespace JSONColdStore.Tests;

/// <summary>
/// In a store with a key every file is bound to the store and its place, and records and documents are what
/// the last save wrote.
/// </summary>
public sealed class JsonColdStoreBoundFilesTests
{
    private const Variant Plain = Variant.Plain;

    [Fact]
    public async Task ARecordIsNotReadFromAnotherPlace()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var records = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).ToArray();
        var first = await File.ReadAllBytesAsync(records[0]);
        var second = await File.ReadAllBytesAsync(records[1]);
        await File.WriteAllBytesAsync(records[0], second);
        await File.WriteAllBytesAsync(records[1], first);

        await AssertRefusedAsync(directory, key, context => context.Customers.ToListAsync(), records[0]);
    }

    [Theory]
    [InlineData("record")]
    [InlineData("index")]
    [InlineData("hashes")]
    public async Task AnEarlierVersionOfOneFileIsRefused(string which)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var file = which switch
        {
            "record" => Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).First(),
            "index" => CityIndex(directory),
            _ => Path.Combine(Entity(directory), "hashes.json"),
        };
        var earlier = await File.ReadAllBytesAsync(file);
        await using (var context = Open(directory, key))
        {
            foreach (var customer in await context.Customers.ToListAsync())
            {
                customer.City += "x";
                customer.Code += "x";
                customer.Name += "x";
            }

            await context.SaveChangesAsync();
        }

        await File.WriteAllBytesAsync(file, earlier);

        await AssertRefusedAsync(
            directory,
            key,
            async context =>
            {
                _ = await context.Customers.Where(customer => customer.City == Marker("CITY1") + "x").ToListAsync();
                _ = await context.Customers.ToListAsync();
            },
            Path.GetFileName(file));
    }

    [Fact]
    public async Task ADeletedRecordFileIsAnErrorAlsoInAList()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var file = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).First();
        File.Delete(file);

        await AssertRefusedAsync(directory, key, context => context.Customers.ToListAsync(), file);
    }

    [Fact]
    public async Task AnEarlierStoreFileIsRefusedWithTheMinimumFormat()
    {
        var store = await BuildPlainStoreAsync(Plain);
        var storeFile = Path.Combine(store.Directory, "_store.json");
        var earlier = await File.ReadAllBytesAsync(storeFile);
        using var key = NewKey();
        await using (var context = Open(store.Directory, key))
        {
            context.Customers.Add(NewCustomer(20));
            await context.SaveChangesAsync();
        }

        await File.WriteAllBytesAsync(storeFile, earlier);

        await using var strict = new StoreContext(store.Directory, builder =>
        {
            Configure(Plain, key).Apply(builder);
            builder.UseMinimumFileFormat(3);
        });
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => strict.Customers.ToListAsync());
        Assert.Contains("minimum file format", exception.ToString());
    }

    [Fact]
    public void AKeyedStoreTakesNoPlainChecksumAndNoFileFromAnotherPlace()
    {
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(new byte[32]);
        var binding = new JsonColdStoreFileBinding { StoreId = Guid.NewGuid(), Format = 3, Keyed = true };
        var plain = new JsonColdStoreOptionsBuilder(NewDirectory()).UseChecksums().Build() with { Files = binding };
        var keyed = new JsonColdStoreOptionsBuilder(NewDirectory()).UseIntegrityKey(integrity).Build() with { Files = binding };
        var here = JsonColdStoreFilePath.Of("entities", "a", "records", "b.jcs");
        var there = JsonColdStoreFilePath.Of("entities", "a", "records", "c.jcs");

        var saved = JsonColdStorePayloadCodec.Encode("payload"u8, keyed, here);

        Assert.Equal("payload"u8.ToArray(), JsonColdStorePayloadCodec.Decode(saved, keyed, here));
        Assert.Throws<InvalidDataException>(() => JsonColdStorePayloadCodec.Decode(saved, keyed, there));
        Assert.Throws<InvalidDataException>(() => JsonColdStorePayloadCodec.Decode(
            JsonColdStorePayloadCodec.Encode("payload"u8, plain, here), keyed, here));
    }

    [Theory]
    [InlineData("switched")]
    [InlineData("batch")]
    [InlineData("entity")]
    [InlineData("entities")]
    [InlineData("model")]
    [InlineData("failed")]
    [InlineData("quarantine")]
    [InlineData("events")]
    [InlineData("old-layout")]
    [InlineData("snapshots")]
    [InlineData("heads")]
    [InlineData("pending-cleared")]
    public async Task AConversionStoppedAfterAStepFinishesOnTheNextOpen(string stopAfter)
    {
        var store = await BuildPlainStoreAsync(Plain);
        int customers;
        await using (var plain = new StoreContext(store.Directory, Listing(null)))
            customers = (await plain.Customers.ToListAsync()).Count;
        using var key = NewKey();
        var options = Options(store.Directory, key);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                options,
                conversionSettings: new()
                {
                    BatchFiles = 1,
                    AfterStep = step =>
                    {
                        if (step == stopAfter)
                            throw new OperationCanceledException();
                    },
                });
        });

        await using var context = Open(store.Directory, key);
        context.Customers.Add(NewCustomer(20));
        await context.SaveChangesAsync();

        Assert.Equal(customers + 1, (await context.Customers.ToListAsync()).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ASaveKilledAfterAnyStepIsFinishedAtTheNextOpen(int applied)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var entityName = JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(Entity(directory)));
        JsonColdStoreJournalEntry entry;
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(directory, key)))
        {
            // A save of one record, stopped after its manifest is written.
            var batch = new JsonColdStoreJournalBatch();
            var hashes = new JsonColdStoreHashStore(session.Options, protectDocuments: true, batch);
            var recordId = session.Records.ListRecordIds(entityName).First();
            var payload = await session.Records.ReadRecordAsync(entityName, recordId);
            var hash = session.Records.StageRecordWrite(batch, entityName, recordId, payload);
            await hashes.SetAsync(entityName, recordId, hash);
            JsonColdStoreHeads.AddTo(session.Options, batch);
            entry = await session.Records.Journal.StageAsync(batch);
        }

        Assert.Equal(3, entry.Manifest.Operations.Length);
        foreach (var operation in entry.Manifest.Operations.Take(applied))
        {
            File.Move(
                Path.Combine([directory, .. operation.Staged!]),
                Path.Combine([directory, .. operation.Target]),
                overwrite: true);
        }

        await using var context = Open(directory, key);
        context.Customers.Add(NewCustomer(20));
        await context.SaveChangesAsync();

        Assert.Equal(4, (await context.Customers.ToListAsync()).Count);
    }

    [Theory]
    [InlineData("record")]
    [InlineData("heads")]
    public async Task ARepairAskedToTakeTheFilesAsTheyAreNamesWhatDiffered(string which)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var record = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).First();
        var earlier = await File.ReadAllBytesAsync(record);
        await using (var context = Open(directory, key))
        {
            foreach (var customer in await context.Customers.ToListAsync())
                customer.Name += "x";
            await context.SaveChangesAsync();
        }

        var file = which == "record" ? record : Path.Combine(directory, JsonColdStoreHeads.FileName);
        if (which == "record")
            await File.WriteAllBytesAsync(file, earlier);
        else
            File.Delete(file);

        await using var repaired = Open(directory, key);
        var result = await repaired.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        Assert.Contains(
            which == "record" ? result.ChangedFiles : result.MissingFiles,
            path => Path.GetFileName(path) == Path.GetFileName(file));
        Assert.Equal(3, (await repaired.Customers.ToListAsync()).Count);
    }

    [Fact]
    public async Task ARepairDoesNotTakeARecordFromAnotherPlace()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var records = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).ToArray();
        var other = await File.ReadAllBytesAsync(records[1]);
        await File.WriteAllBytesAsync(records[0], other);

        await using var context = Open(directory, key);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true));

        Assert.Contains(Path.GetFileName(records[0]), exception.Message);
        Assert.Equal(other, await File.ReadAllBytesAsync(records[0]));
    }

    [Fact]
    public async Task AnIntegrityKeyCanBeAddedToAConvertedStore()
    {
        using var key = NewKey();
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(new byte[32]);
        var directory = await NewStoreAsync(key);
        Action<JsonColdStoreOptionsBuilder> both = builder =>
        {
            Listing(key)(builder);
            builder.UseIntegrityKey(integrity);
        };

        await using (var context = new StoreContext(directory, both))
        {
            context.Customers.Add(NewCustomer(20));
            await context.SaveChangesAsync();
        }

        await using var again = new StoreContext(directory, both);
        Assert.Equal(4, (await again.Customers.ToListAsync()).Count);
        Assert.True(JsonColdStorePayloadCodec.HasKeyedChecksum(
            await File.ReadAllBytesAsync(Directory.GetFiles(Records(directory)).First())));
    }

    [Fact]
    public async Task AConversionWithEncryptionRequiredStopsAtAPlainFileAndChangesNothing()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(new byte[32]);
        var plain = Path.Combine(Records(directory), "byhand.json");
        await File.WriteAllTextAsync(plain, "{}");
        var storeFile = Path.Combine(directory, "_store.json");
        var before = await File.ReadAllBytesAsync(storeFile);

        await using var context = new StoreContext(directory, builder =>
        {
            Configure(Plain, key).Apply(builder);
            builder.UseEncryption(new JsonColdStoreEncryptionOptions { Key = key, RequireEncryptedStore = true });
            builder.UseIntegrityKey(integrity);
        });
        context.Customers.Add(NewCustomer(20));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("byhand.json", exception.ToString());
        Assert.Equal(before, await File.ReadAllBytesAsync(storeFile));
    }

    [Fact]
    public async Task WithoutTheStoreFileAndTheHeadsAMinimumFormatRefusesAndWritesNothing()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        File.Delete(Path.Combine(directory, "_store.json"));
        File.Delete(Path.Combine(directory, JsonColdStoreHeads.FileName));
        var before = Snapshot(directory);

        await using var context = new StoreContext(directory, builder =>
        {
            Configure(Plain, key).Apply(builder);
            builder.UseMinimumFileFormat(3);
        });
        context.Customers.Add(NewCustomer(20));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("minimum file format", exception.ToString());
        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task WithoutTheStoreFileAndTheHeadsOnlyARepairTakesTheFilesAndTheEventSaysSo()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        File.Delete(Path.Combine(directory, "_store.json"));
        File.Delete(Path.Combine(directory, JsonColdStoreHeads.FileName));

        var before = Snapshot(directory);

        await using var context = Open(directory, key);
        context.Customers.Add(NewCustomer(20));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        Assert.Contains("takeFilesAsTheyAre", exception.ToString());
        Assert.Equal(before, Snapshot(directory));

        context.ChangeTracker.Clear();
        await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
        context.Customers.Add(NewCustomer(20));
        await context.SaveChangesAsync();

        var events = Events(directory, key);
        Assert.Contains(events, text => text.Contains("store.taken-as-found", StringComparison.Ordinal));
    }

    // Every file below the folder but the locks, with its content.
    private static SortedDictionary<string, string> Snapshot(string directory) =>
        new(
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(file => !Path.GetRelativePath(directory, file).StartsWith("_locks", StringComparison.Ordinal))
                .ToDictionary(file => Path.GetRelativePath(directory, file), file => Convert.ToBase64String(File.ReadAllBytes(file))),
            StringComparer.Ordinal);

    [Theory]
    [InlineData("model", false)]
    [InlineData("model", true)]
    [InlineData("hashes", false)]
    [InlineData("hashes", true)]
    [InlineData("index", false)]
    [InlineData("index", true)]
    public async Task ARepairTakesADocumentThatWasPutBackOrRemoved(string which, bool removed)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var file = which switch
        {
            "model" => Path.Combine(directory, "_model.json"),
            "hashes" => Path.Combine(Entity(directory), "hashes.json"),
            _ => CityIndex(directory),
        };
        byte[] earlier;
        if (which == "model")
        {
            // The model doesn't change between saves: the same content, written another time, is another file.
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(directory, key));
            var place = JsonColdStoreFilePath.Of("_model.json");
            earlier = JsonColdStorePayloadCodec.Encode(
                JsonColdStorePayloadCodec.Decode(await File.ReadAllBytesAsync(file), session.Options, place),
                session.Options,
                place);
        }
        else
        {
            earlier = await File.ReadAllBytesAsync(file);
        }

        await using (var context = Open(directory, key))
        {
            foreach (var customer in await context.Customers.ToListAsync())
            {
                customer.City += "x";
                customer.Code += "x";
                customer.Name += "x";
            }

            await context.SaveChangesAsync();
        }

        if (removed)
            File.Delete(file);
        else
            await File.WriteAllBytesAsync(file, earlier);

        // A save reads each of these documents, so without the repair it stops. A removed index is the exception: it
        // is built again from the records.
        if (!(which == "index" && removed))
        await using (var context = Open(directory, key))
        {
            context.Customers.Add(NewCustomer(20));
            await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
        }

        await using var repaired = Open(directory, key);
        var result = await repaired.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);

        Assert.Contains(
            removed ? result.MissingFiles : result.ChangedFiles,
            path => Path.GetFileName(path) == Path.GetFileName(file));
        Assert.Equal(3, (await repaired.Customers.ToListAsync()).Count);
        _ = await repaired.Customers.Where(customer => customer.City == Marker("CITY1") + "x").ToListAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACounterFileThatWasPutBackOrRemovedIsRefused(bool removed)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var file = Path.Combine(directory, "_transactions", "counters.json");
        JsonColdStoreOptions options;
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(directory, key)))
        {
            options = session.Options;
            await JsonColdStoreCounters.WriteAsync(options, new Dictionary<string, ulong> { ["rowversion"] = 1 }, default);
            var earlier = await File.ReadAllBytesAsync(file);
            await JsonColdStoreCounters.WriteAsync(options, new Dictionary<string, ulong> { ["rowversion"] = 2 }, default);
            if (removed)
                File.Delete(file);
            else
                await File.WriteAllBytesAsync(file, earlier);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => JsonColdStoreCounters.ReadAsync(options, default));

        await using var context = Open(directory, key);
        var result = await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
        Assert.Contains(
            removed ? result.MissingFiles : result.ChangedFiles,
            path => Path.GetFileName(path) == "counters.json");
        await context.Database.VerifyJsonColdStoreAsync();
    }

    [Fact]
    public async Task AFileTheKeyCantDecryptStaysIsNamedAndCanBeRepaired()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        await RewriteInTheFirstFormatAsync(directory, Options(directory, key), storeFileEncrypted: true);
        var options = Options(directory, key);
        var damaged = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).First();
        var place = JsonColdStoreFilePath.In(directory, damaged);
        var bytes = JsonColdStorePayloadCodec.Encode(
            JsonColdStorePayloadCodec.Decode(await File.ReadAllBytesAsync(damaged), options, place),
            options with { Integrity = options.Integrity with { EnableChecksums = false } },
            place);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(damaged, bytes);

        await using (var context = Open(directory, key))
        {
            context.Customers.Add(NewCustomer(20));
            await context.SaveChangesAsync();
        }

        Assert.Equal(bytes, await File.ReadAllBytesAsync(damaged));
        Assert.Contains(
            Events(directory, key),
            text => text.Contains("store.kept-undecryptable-files", StringComparison.Ordinal)
                && text.Contains(Path.GetFileName(damaged), StringComparison.Ordinal));
        await using (var context = Open(directory, key))
        {
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.Customers.ToListAsync());
            Assert.Contains("wasn't converted", exception.ToString());
        }

        await using var repaired = Open(directory, key);
        var result = await repaired.Database.RepairJsonColdStoreAsync();

        Assert.Equal(1, result.QuarantinedRecords);
        Assert.False(File.Exists(damaged));
        Assert.Equal(3, (await repaired.Customers.ToListAsync()).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutTheStoreFileAKeyThatDecryptsNothingChangesNothing(bool firstFormat)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        if (firstFormat)
            await RewriteInTheFirstFormatAsync(directory, Options(directory, key), storeFileEncrypted: true);
        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        using var other = NewKey();
        await using var context = Open(directory, other);
        context.Customers.Add(NewCustomer(20));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("none of its encrypted files can be decrypted", exception.ToString());
        Assert.Equal(before, Snapshot(directory));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task WithoutTheStoreFileAWrongIntegrityKeyChangesNothing(int minimum)
    {
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(new byte[32]);
        using var other = JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        var directory = NewDirectory();
        await using (var context = new StoreContext(directory, builder => builder.UseIntegrityKey(integrity)))
        {
            context.Customers.Add(NewCustomer(1));
            await context.SaveChangesAsync();
        }

        File.Delete(Path.Combine(directory, "_store.json"));
        var before = Snapshot(directory);

        await using var wrong = new StoreContext(directory, builder =>
        {
            builder.UseIntegrityKey(other);
            builder.UseMinimumFileFormat(minimum);
        });
        wrong.Customers.Add(NewCustomer(20));

        await Assert.ThrowsAnyAsync<Exception>(() => wrong.SaveChangesAsync());
        Assert.Equal(before, Snapshot(directory));
    }

    [Fact]
    public async Task ARefusedStoreKeepsItsTemporaryFiles()
    {
        var store = await BuildPlainStoreAsync(Plain);
        var storeFile = Path.Combine(store.Directory, "_store.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllBytesAsync(storeFile))!.AsObject();
        node["fileFormat"] = 5;
        await File.WriteAllTextAsync(storeFile, node.ToJsonString());
        var orphan = Path.Combine(store.Directory, "entities", "left.json.tmp-0123456789abcdef0123456789abcdef");
        await File.WriteAllTextAsync(orphan, "{}");

        await using var context = new StoreContext(store.Directory, Configure(Plain, key: null));
        context.Customers.Add(NewCustomer(20));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());

        Assert.Contains("file format 5", exception.ToString());
        Assert.True(File.Exists(orphan));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AReaderWithoutTheStoreFileRefusesAnOldRecord(int minimum)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        var options = Options(directory, key);
        var file = Directory.GetFiles(Records(directory)).Order(StringComparer.Ordinal).First();
        var json = JsonColdStorePayloadCodec.Decode(
            await File.ReadAllBytesAsync(file),
            options,
            JsonColdStoreFilePath.In(directory, file));
        await File.WriteAllBytesAsync(file, JsonColdStorePayloadCodec.Encode(json, options, default));
        File.Delete(Path.Combine(directory, "_store.json"));
        if (minimum == 2)
            File.Delete(Path.Combine(directory, JsonColdStoreHeads.FileName));
        var before = Snapshot(directory);

        await using var context = new StoreContext(directory, builder =>
        {
            Configure(Plain, key).Apply(builder);
            builder.UseMinimumFileFormat(minimum);
        });

        await Assert.ThrowsAnyAsync<Exception>(() => context.Customers.ToListAsync());
        Assert.Equal(before, Snapshot(directory));
    }

    // The files of a store as the first format has them: no binding, and nothing of the newer format beside them.
    internal static async Task RewriteInTheFirstFormatAsync(
        string directory,
        JsonColdStoreOptions options,
        bool storeFileEncrypted)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToArray())
        {
            var bytes = await File.ReadAllBytesAsync(file);
            if (!JsonColdStorePayloadCodec.IsBoundEnvelope(bytes))
                continue;

            var name = Path.GetFileName(file);
            if (name == JsonColdStoreHeads.FileName)
            {
                File.Delete(file);
                continue;
            }

            var json = JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.In(directory, file));
            if (name == "_store.json")
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                node.Remove("fileFormat");
                node.Remove("keyedChecksums");
                json = System.Text.Encoding.UTF8.GetBytes(node.ToJsonString());
                if (!storeFileEncrypted)
                {
                    await File.WriteAllBytesAsync(file, json);
                    continue;
                }
            }

            await File.WriteAllBytesAsync(file, JsonColdStorePayloadCodec.Encode(json, options, default));
        }
    }

    // The event lines, decrypted.
    private static string[] Events(string directory, JsonColdStoreEncryptionKey key)
    {
        var options = Options(directory, key);
        return Directory.GetFiles(Path.Combine(directory, "_events"), "*.jsonl")
            .SelectMany(file => File.ReadAllLines(file).Where(line => line.Length > 0).Select(line =>
            {
                var entry = System.Text.Json.JsonDocument.Parse(line).RootElement;
                return entry.GetProperty("protected").GetBoolean()
                    ? System.Text.Encoding.UTF8.GetString(JsonColdStorePayloadCodec.Decode(
                        Convert.FromBase64String(entry.GetProperty("payload").GetString()!),
                        options,
                        JsonColdStoreFilePath.Of("_events", Path.GetFileName(file))))
                    : line;
            }))
            .ToArray();
    }

    // The files as releases before this format wrote them: the same content in the first format.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEncryptedStoreInTheFirstFormatIsConvertedByTheNextSave(bool storeFileEncrypted)
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        await RewriteInTheFirstFormatAsync(directory, Options(directory, key), storeFileEncrypted);

        // The hashes are of the files as they were before the rewrite, so they are left to the conversion.
        await using var context = Open(directory, key);
        context.Customers.Add(NewCustomer(20));
        await context.SaveChangesAsync();

        Assert.Equal(4, (await context.Customers.ToListAsync()).Count);
        Assert.True(JsonColdStorePayloadCodec.IsBoundEnvelope(
            await File.ReadAllBytesAsync(Directory.GetFiles(Records(directory)).First())));
    }

    [Fact]
    public async Task AStoreInTheFirstFormatIsNotConvertedUnderAnotherKeyId()
    {
        using var key = NewKey();
        var directory = await NewStoreAsync(key);
        await RewriteInTheFirstFormatAsync(directory, Options(directory, key), storeFileEncrypted: true);
        var options = Options(directory, key);
        var first = options with { Encryption = options.Encryption! with { KeyId = "first" } };
        foreach (var file in Directory.GetFiles(Records(directory)).Append(Path.Combine(directory, "_model.json")))
        {
            var json = JsonColdStorePayloadCodec.Decode(await File.ReadAllBytesAsync(file), options, default);
            await File.WriteAllBytesAsync(file, JsonColdStorePayloadCodec.Encode(json, first, default));
        }

        StoreContext OpenAs(string? keyId) => new(directory, builder =>
        {
            Listing(key)(builder);
            builder.UseEncryption(new JsonColdStoreEncryptionOptions { Key = key, KeyId = keyId });
        });
        var before = Snapshot(directory);

        await using (var context = OpenAs("second"))
        {
            context.Customers.Add(NewCustomer(20));
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            Assert.Contains("another key id", exception.ToString());
        }

        Assert.Equal(before, Snapshot(directory));

        await using (var context = OpenAs("first"))
        {
            context.Customers.Add(NewCustomer(20));
            await context.SaveChangesAsync();
        }

        await using var reopened = OpenAs(null);
        Assert.Equal(4, (await reopened.Customers.ToListAsync()).Count);
        await reopened.Database.VerifyJsonColdStoreAsync();
    }

    private static StoreContext Open(string directory, JsonColdStoreEncryptionKey key) =>
        new(directory, Listing(key));

    // These tests read whole sets.
    private static Action<JsonColdStoreOptionsBuilder> Listing(JsonColdStoreEncryptionKey? key) => builder =>
    {
        Configure(Plain, key).Apply(builder);
        builder.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
    };

    private static JsonColdStoreOptions Options(string directory, JsonColdStoreEncryptionKey key) =>
        Configure(Plain, key).Build(directory);

    private static async Task<string> NewStoreAsync(JsonColdStoreEncryptionKey key)
    {
        var directory = NewDirectory();
        await using var context = Open(directory, key);
        for (var i = 1; i <= 3; i++)
            context.Customers.Add(NewCustomer(i));
        await context.SaveChangesAsync();
        return directory;
    }

    // The index that the query on City reads.
    private static string CityIndex(string directory) =>
        Directory.GetFiles(Path.Combine(Entity(directory), "indexes")).Single(file =>
            JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileNameWithoutExtension(file)) == "City");

    private static string Entity(string directory) =>
        Directory.GetDirectories(Path.Combine(directory, "entities")).Single();

    private static string Records(string directory) => Path.Combine(Entity(directory), "records");

    private static async Task AssertRefusedAsync(
        string directory,
        JsonColdStoreEncryptionKey key,
        Func<StoreContext, Task> read,
        string named)
    {
        await using var context = Open(directory, key);
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => read(context));
        Assert.Contains(Path.GetFileName(named), exception.ToString());
    }
}
