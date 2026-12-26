using System.Text;
using JSONColdStore;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using static JSONColdStore.Tests.JsonColdStoreAddedKeyTests;

namespace JSONColdStore.Tests;

/// <summary>A key added to a store that was written without one encrypts the whole store at the first write.</summary>
public sealed class JsonColdStoreAddedKeyTests
{
    internal const string Marker = "MARKER";

    [Theory]
    [InlineData(JsonColdStoreCompression.None, false)]
    [InlineData(JsonColdStoreCompression.Brotli, false)]
    [InlineData(JsonColdStoreCompression.None, true)]
    public async Task TheFirstWriteWithAKeyLeavesNoMarkerInAnyFile(JsonColdStoreCompression compression, bool integrityKey)
    {
        var store = NewStore(compression, integrityKey);
        await BuildPlainStoreAsync(store);
        // The search must see the marker while it is plain, or finding nothing proves nothing.
        Assert.NotEmpty(FilesHoldingTheMarker(store));

        await AddAsync(store, withKey: true, 4);

        Assert.Empty(FilesHoldingTheMarker(store));
        Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        await using var context = store.Context(withKey: true);
        var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();
        Assert.True(diagnostics.EncryptionEnabled);
        Assert.NotNull(diagnostics.EncryptedExistingStoreAt);
        Assert.Equal(0, diagnostics.PlaintextProtectedDocumentCount);
    }

    [Fact]
    public async Task TheDiagnosticsNameTheFoldersThatStayUnencrypted()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        var other = Directory.CreateDirectory(Path.Combine(store.Directory, "Other")).FullName;
        File.WriteAllText(Path.Combine(other, "1.json"), "{}");
        Directory.CreateDirectory(Path.Combine(store.Directory, "Empty"));
        await using (var plain = store.Context(withKey: false))
            Assert.Empty((await plain.Database.GetJsonColdStoreDiagnosticsAsync()).NotEncryptedFolders);

        await AddAsync(store, withKey: true, 4);

        Assert.Equal("{}", File.ReadAllText(Path.Combine(other, "1.json")));
        await using var context = store.Context(withKey: true);
        Assert.Equal(["Other"], (await context.Database.GetJsonColdStoreDiagnosticsAsync()).NotEncryptedFolders);
        var inSnapshot = Directory.CreateDirectory(Path.Combine(store.Directory, "_snapshots", "one", "Other")).FullName;
        File.WriteAllText(Path.Combine(inSnapshot, "1.json"), "{}");
        Assert.Equal(
            ["Other", "_snapshots/one/Other"],
            (await context.Database.GetJsonColdStoreDiagnosticsAsync()).NotEncryptedFolders);
    }

    [Fact]
    public async Task APendingSaveOfThePlainStoreIsAppliedBeforeTheStoreIsEncrypted()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        var target = Directory.GetFiles(Path.Combine(store.Directory, "entities"), "*.jcs", SearchOption.AllDirectories).Order().First();
        var bytes = await File.ReadAllBytesAsync(target);
        File.Delete(target);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(
            Path.GetRelativePath(store.Directory, target).Split(Path.DirectorySeparatorChar),
            bytes.Length);
        await JsonColdStoreAtomicFileWriter.WriteAsync(store.Directory, manifest.StagedPathSegments!, bytes, fsync: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            store.Directory,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            fsync: false);

        await AddAsync(store, withKey: true, 4);

        Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        Assert.Empty(FilesHoldingTheMarker(store));
    }

    [Fact]
    public async Task AWrongIntegrityKeyChangesNothing()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: true);
        await BuildPlainStoreAsync(store);
        var before = ReadAllFiles(store);

        var wrong = store with { Integrity = JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)9, 32).ToArray()) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(wrong, withKey: true, 4));

        Assert.Equal(before, ReadAllFiles(store));
    }

    [Fact]
    public async Task ADamagedStoreFileIsReportedAsDamageUnderTheRightIntegrityKey()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: true);
        await BuildPlainStoreAsync(store);
        var storeFile = Path.Combine(store.Directory, "_store.json");
        var bytes = await File.ReadAllBytesAsync(storeFile);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(storeFile, bytes);
        var before = ReadAllFiles(store);

        await Assert.ThrowsAsync<InvalidDataException>(() => AddAsync(store, withKey: true, 4));

        Assert.Equal(before, ReadAllFiles(store));
    }

    [Fact]
    public async Task AStoreWithKeyedChecksumsIsNotEncryptedWithoutItsIntegrityKey()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: true);
        await BuildPlainStoreAsync(store);
        var before = ReadAllFiles(store);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => AddAsync(store with { Integrity = null }, withKey: true, 4));

        Assert.Equal(before, ReadAllFiles(store));
    }

    [Fact]
    public async Task ARecordWhoseChecksumDoesNotMatchStillReadsAfterTheStoreIsEncrypted()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        var record = Directory.GetFiles(Path.Combine(store.Directory, "entities"), "*.jcs", SearchOption.AllDirectories)
            .Order()
            .First();
        var bytes = await File.ReadAllBytesAsync(record);
        Assert.True(JsonColdStorePayloadCodec.HasChecksum(bytes));
        // The checksum follows the 20 bytes of the header in an envelope without encryption.
        bytes[20] ^= 1;
        await File.WriteAllBytesAsync(record, bytes);
        Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3"], await ReadNamesAsync(store, withKey: false));

        await AddAsync(store, withKey: true, 4);

        Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        Assert.Empty(FilesHoldingTheMarker(store));
    }

    [Fact]
    public async Task ASaveDuringTheEncryptionWaitsAndThenSucceedsAndOneWithoutTheKeyIsRefused()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        using var switched = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var settings = new JsonColdStoreEncryptionConversionSettings
        {
            AfterStep = step =>
            {
                if (step != "switched")
                    return;

                switched.Set();
                goOn.Wait(TimeSpan.FromSeconds(20));
            },
        };
        var converting = Task.Run(async () =>
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                store.Options(withKey: true),
                legacyFolders: [nameof(Person)],
                conversionSettings: settings);
        });
        Assert.True(switched.Wait(TimeSpan.FromSeconds(20)));

        var withKey = Task.Run(() => AddAsync(store, withKey: true, 4));
        var withoutKey = Task.Run(() => AddAsync(store, withKey: false, 5));
        await Task.Delay(TimeSpan.FromSeconds(1));
        // On Windows a second writer is refused at once, as before; on Unix it waits.
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(withKey.IsCompleted);
            Assert.False(withoutKey.IsCompleted);
        }

        goOn.Set();
        await converting;

        if (OperatingSystem.IsWindows())
            return;

        await withKey;
        await Assert.ThrowsAsync<InvalidOperationException>(() => withoutKey);
        Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        Assert.Empty(FilesHoldingTheMarker(store));
    }

    [Fact]
    public async Task ASaveBesideAnOpenTransactionWaitsAndThenNamesTheProcessThatHoldsTheLock()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await AddAsync(store, withKey: false, 1);
        await using var holder = store.Context(withKey: false);
        await using var transaction = await holder.Database.BeginTransactionAsync();

        var started = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, withKey: false, 2));

        Assert.Contains(Environment.ProcessId.ToString(), exception.Message);
        if (!OperatingSystem.IsWindows())
            Assert.True(started.Elapsed > TimeSpan.FromSeconds(29), $"gave up after {started.Elapsed}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task APlainPendingSaveInAnEncryptedStoreChangesAndDeletesNothing(bool delete, bool conversionPending)
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        if (conversionPending)
        {
            // Stopped right after the switch: the store says encrypted and pending, and no file is rewritten yet.
            await AddAsync(store, withKey: false, 1, 2);
            var settings = new JsonColdStoreEncryptionConversionSettings
            {
                AfterStep = _ => throw new OperationCanceledException("stop"),
            };
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => JsonColdStoreDatabaseSession.OpenAsync(store.Options(withKey: true), conversionSettings: settings));
        }
        else
        {
            await AddAsync(store, withKey: true, 1, 2);
        }

        var records = Directory.GetFiles(Path.Combine(store.Directory, "entities"), "*.jcs", SearchOption.AllDirectories)
            .Order()
            .ToArray();
        var before = records.Select(path => Convert.ToBase64String(File.ReadAllBytes(path))).ToArray();
        var target = Path.GetRelativePath(store.Directory, records[0]).Split(Path.DirectorySeparatorChar);
        if (delete)
        {
            await WritePendingAsync(store, JsonColdStoreWriteManifest.CreateDelete(target));
        }
        else
        {
            // A staged write whose target is missing is the case that is applied.
            target[^1] = "added.jcs";
            var added = Encoding.UTF8.GetBytes("{\"Id\":8,\"Name\":\"added\"}");
            var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(target, added.Length);
            await JsonColdStoreAtomicFileWriter.WriteAsync(store.Directory, manifest.StagedPathSegments!, added, fsync: false);
            await WritePendingAsync(store, manifest);
        }

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(store.Options(withKey: true)))
        {
        }

        var after = Directory.GetFiles(Path.Combine(store.Directory, "entities"), "*.jcs", SearchOption.AllDirectories)
            .Order()
            .ToArray();
        // Finishing a pending conversion gives the record files their sealed names.
        if (conversionPending)
        {
            Assert.Equal(records.Length, after.Length);
            Assert.Empty(after.Intersect(records));
        }
        else
        {
            Assert.Equal(records, after);
        }
        // A pending conversion rewrites the records, so then their content is compared, not their bytes.
        if (conversionPending)
            Assert.Equal(["MARKER-1", "MARKER-2"], await ReadNamesAsync(store, withKey: true));
        else
            Assert.Equal(before, records.Select(path => Convert.ToBase64String(File.ReadAllBytes(path))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreFileWithoutEncryptionIsRefusedWithRequireEncryptedStore(bool pending)
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false) with { RequireEncryptedStore = true };
        await AddAsync(store, withKey: true, 5, 6);
        var (source, added) = await AddPlainRecordAsync(store);

        // The _store.json of a plain store, changed to say that it is encrypted.
        var json = File.ReadAllText(Path.Combine(source.Directory, "_store.json"))
            .Replace("\"encryptionEnabled\": false", "\"encryptionEnabled\": true");
        Assert.Contains("\"encryptionEnabled\": true", json);
        if (pending)
            json = json.Replace("\"policy\"", "\"encryptionPending\": true,\n  \"policy\"");
        File.WriteAllText(Path.Combine(store.Directory, "_store.json"), json);
        var addedBytes = File.ReadAllBytes(added);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, withKey: true, 7));
        Assert.Contains("requires an encrypted", exception.Message);
        await using (var context = store.Context(withKey: true))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await context.Database.ReadJsonColdStoreAsync<Person>(1));
        }

        Assert.Equal(addedBytes, File.ReadAllBytes(added));
        Assert.Equal(json, File.ReadAllText(Path.Combine(store.Directory, "_store.json")));
    }

    [Fact]
    public async Task AMissingStoreAndModelFileStartNoConversionWithRequireEncryptedStore()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false) with { RequireEncryptedStore = true };
        await AddAsync(store, withKey: true, 5, 6);
        var (_, added) = await AddPlainRecordAsync(store);

        // The first record by name says whether a folder without _store.json and _model.json was encrypted.
        Assert.Equal(
            added,
            Directory.GetFiles(Path.GetDirectoryName(added)!, "*.jcs").Order(StringComparer.Ordinal).First());
        File.Delete(Path.Combine(store.Directory, "_store.json"));
        File.Delete(Path.Combine(store.Directory, "_model.json"));
        var addedBytes = File.ReadAllBytes(added);

        // The other files are a converted store's, so without its store file nothing is opened or written.
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(store, withKey: true, 7));
        await using (var context = store.Context(withKey: true))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await context.Database.ReadJsonColdStoreAsync<Person>(5));
        }

        Assert.Equal(addedBytes, File.ReadAllBytes(added));
        Assert.False(File.Exists(Path.Combine(store.Directory, "_store.json")));
    }

    /// <summary>Copies the record of person 1 from a plain store, the source, into the store.</summary>
    private static async Task<(Store Source, string Added)> AddPlainRecordAsync(Store store)
    {
        var source = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await AddAsync(source, withKey: false, 1);
        var record = Assert.Single(Directory.GetFiles(Path.Combine(source.Directory, "entities"), "*.jcs", SearchOption.AllDirectories));
        var added = Path.Combine(store.Directory, Path.GetRelativePath(source.Directory, record));
        File.Copy(record, added);
        return (source, added);
    }

    [Fact]
    public async Task AFileWithTheLongestNameIsEncryptedToo()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await AddAsync(store, withKey: false, 1);
        var name = new string('a', JsonColdStoreNameEncoder.MaxFileNameLength - ".jcs".Length) + ".jcs";
        var path = Path.Combine(store.Directory, "_quarantine", "records", name);
        Write(store, Path.Combine("_quarantine", "records", name), "{\"Name\":\"MARKER-long\"}");

        await AddAsync(store, withKey: true, 4);

        Assert.True(File.Exists(path));
        Assert.Empty(FilesHoldingTheMarker(store));
    }

    private static Task WritePendingAsync(Store store, JsonColdStoreWriteManifest manifest) =>
        JsonColdStoreAtomicFileWriter.WriteAsync(
            store.Directory,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            fsync: false);

    [Fact]
    public async Task AReaderThatOpenedBeforeTheSwitchStillReadsTheIndex()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        var entity = Path.GetFileName(Directory.GetDirectories(Path.Combine(store.Directory, "entities")).Single());
        var index = Path.GetFileNameWithoutExtension(
            Directory.GetFiles(Path.Combine(store.Directory, "entities", entity, "indexes")).Single());
        var reader = new JsonColdStoreIndexStore(store.Options(withKey: true), protectDocuments: false);

        await AddAsync(store, withKey: true, 4);

        var ids = await reader.ReadAllRecordIdsAsync(
            JsonColdStoreNameEncoder.DecodePathSegment(entity),
            JsonColdStoreNameEncoder.DecodePathSegment(index));
        Assert.Equal(4, ids.Count);
    }

    internal static async Task BuildPlainStoreAsync(Store store)
    {
        await AddAsync(store, withKey: false, 1, 2, 3);
        await using (var context = store.Context(withKey: false))
            await context.Database.CreateJsonColdStoreSnapshotAsync();

        // Files that no read looks at, and an old-layout record.
        Write(store, "_quarantine/records/old.jcs", "{\"Name\":\"MARKER-quarantined\"}");
        Write(store, "_transactions/failed/old.json", "{\"note\":\"MARKER-failed\"}");
        Write(store, "Person/9.json", "{\"Id\":9,\"Name\":\"MARKER-old-layout\"}");
        Write(store, "Person/_index_Name.json", "{\"MARKER-old-layout\":[\"9\"]}");
        Directory.CreateDirectory(Path.Combine(store.Directory, "_events"));
        File.AppendAllText(Path.Combine(store.Directory, "_events", "20991231.jsonl"), "MARKER-torn-line\n");
    }

    // A plain store built once, with the steps of its conversion as one run without a stop shows them.
    private static readonly Lazy<Task<(Store Built, string[] Steps)>> Plain = new(async () =>
    {
        var built = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(built);
        var steps = await ConvertAsync(Copy(built), stopAt: 0);
        return (built, steps);
    });

    private static Store Copy(Store built)
    {
        var copy = NewStore(built.Compression, integrityKey: false) with { Integrity = built.Integrity };
        JsonColdStoreStoreCopies.Copy(built.Directory, copy.Directory);
        return copy;
    }

    // Converts the store, stopped after the given step (0: not stopped); the steps it took.
    private static async Task<string[]> ConvertAsync(Store store, int stopAt)
    {
        var steps = new List<string>();
        var settings = new JsonColdStoreEncryptionConversionSettings
        {
            AfterStep = step =>
            {
                steps.Add(step);
                if (steps.Count == stopAt)
                    throw new OperationCanceledException("stop");
            },
        };

        try
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                store.Options(withKey: true),
                legacyFolders: [nameof(Person)],
                conversionSettings: settings);
        }
        catch (OperationCanceledException) when (stopAt > 0)
        {
        }

        return [.. steps];
    }

    // Every step of the conversion, the last one too, is a point to stop at.
    internal static async Task AtEveryStoppingPointAsync(Func<Store, Task> afterStop)
    {
        var (built, steps) = await Plain.Value;
        Assert.True(steps.Length > 10, $"only {steps.Length} points to stop at");
        await JsonColdStoreStoreCopies.AtPointsAsync(1, steps.Length, async stopAt =>
        {
            var store = Copy(built);
            Assert.Equal(steps.Take(stopAt), await ConvertAsync(store, stopAt));
            await afterStop(store);
        });
    }

    private static void Write(Store store, string relativePath, string text)
    {
        var path = Path.Combine(store.Directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    internal static async Task AddAsync(Store store, bool withKey, params int[] ids)
    {
        await using var context = store.Context(withKey);
        foreach (var id in ids)
            context.People.Add(new Person { Id = id, Name = $"{Marker}-{id}" });
        await context.SaveChangesAsync();
    }

    internal static async Task<string[]> ReadNamesAsync(Store store, bool withKey)
    {
        await using var context = store.Context(withKey);
        var people = await context.Database.ScanJsonColdStoreAsync<Person>();
        // The old-layout record is read as well; it is left out so the list is the records of the current layout.
        return people.Where(person => person.Id < 9).Select(person => person.Name).Order().ToArray();
    }

    /// <summary>Files whose bytes hold the marker, plain or in an envelope that needs no key to open.</summary>
    internal static string[] FilesHoldingTheMarker(Store store)
    {
        var plainOptions = new JsonColdStoreOptionsBuilder(store.Directory).Build();
        plainOptions = plainOptions with { Integrity = plainOptions.Integrity with { VerifyOnRead = false } };
        return Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                var bytes = File.ReadAllBytes(path);
                if (JsonColdStorePayloadCodec.IsEnvelope(bytes) && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
                    bytes = JsonColdStorePayloadCodec.Decode(
                        bytes, plainOptions, JsonColdStoreFilePath.In(store.Directory, path));
                return Encoding.UTF8.GetString(bytes).Contains(Marker, StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(store.Directory, path))
            .ToArray();
    }

    private static string[] ReadAllFiles(Store store) =>
        Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(store.Directory, path) + ":" + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    internal static Store NewStore(JsonColdStoreCompression compression, bool integrityKey)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new Store(
            directory,
            compression,
            integrityKey ? JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()) : null);
    }

    internal sealed record Store(string Directory, JsonColdStoreCompression Compression, JsonColdStoreIntegrityKey? Integrity)
    {
        public bool RequireEncryptedStore { get; init; }

        // How long a writer of a context waits for the writer lock; null is the default.
        public TimeSpan? LockWait { get; init; }

        private void Configure(JsonColdStoreOptionsBuilder builder, bool withKey)
        {
            builder.UseFsyncOnWrite(false).UseCompression(Compression);
            if (Integrity is not null)
                builder.UseIntegrityKey(Integrity);
            if (withKey)
            {
                builder.UseEncryption(new JsonColdStoreEncryptionOptions
                {
                    Key = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()),
                    RequireEncryptedStore = RequireEncryptedStore,
                });
            }
        }

        internal JsonColdStoreOptions Options(bool withKey)
        {
            var builder = new JsonColdStoreOptionsBuilder(Directory);
            Configure(builder, withKey);
            return builder.Build();
        }

        internal PeopleContext Context(bool withKey)
        {
            var builder = new DbContextOptionsBuilder<PeopleContext>()
                .UseJsonColdStoreDatabase(Directory, store => Configure(store, withKey));
            if (LockWait is { } wait)
            {
                var options = builder.Options.FindExtension<JsonColdStoreOptionsExtension>()!.Options;
                ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
                    new JsonColdStoreOptionsExtension(options with { WriterLockTimeout = wait }));
            }

            return new PeopleContext(builder.Options);
        }
    }

    internal sealed class PeopleContext(DbContextOptions<PeopleContext> options) : DbContext(options)
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Person>().Property(person => person.Id).ValueGeneratedNever();
            modelBuilder.Entity<Person>().HasIndex(person => person.Name);
        }
    }

    internal sealed class Person
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}

public sealed class JsonColdStoreAddedKeyStoppedConversionTests
{
    [Fact]
    public async Task AConversionStoppedAfterAnyStepIsFinishedByTheNextWrite() =>
        await AtEveryStoppingPointAsync(async store =>
        {
            // Half done, the store is still a valid store.
            Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3"], await ReadNamesAsync(store, withKey: true));
            await AddAsync(store, withKey: true, 4);
            Assert.Empty(FilesHoldingTheMarker(store));
            Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        });
}

public sealed class JsonColdStoreAddedKeyInterruptedConversionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterruptedConversionIsFinishedWithAndWithoutRequireEncryptedStore(bool requireEncryptedStore) =>
        await AtEveryStoppingPointAsync(async store =>
        {
            var finishing = store with { RequireEncryptedStore = requireEncryptedStore };
            await AddAsync(finishing, withKey: true, 4);
            Assert.Empty(FilesHoldingTheMarker(finishing));
            Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(finishing, withKey: true));
        });
}

public sealed class JsonColdStoreAddedKeyParallelWriterTests
{
    [Theory]
    [InlineData(false, false)]
    public Task ParallelWritersGetNoError(bool withKey, bool keyIsNew) =>
        RunAsync(withKey, keyIsNew);

    public sealed class Part2
    {
        [Theory]
        [InlineData(true, false)]
        public Task ParallelWritersGetNoError(bool withKey, bool keyIsNew) =>
            RunAsync(withKey, keyIsNew);
    }

    public sealed class Part3
    {
        [Theory]
        [InlineData(true, true)]
        public Task ParallelWritersGetNoError(bool withKey, bool keyIsNew) =>
            RunAsync(withKey, keyIsNew);
    }

    private static async Task RunAsync(bool withKey, bool keyIsNew)
    {
        // On Windows a second writer is refused at once, as before.
        if (OperatingSystem.IsWindows())
            return;

        const int writers = 8;
        const int saves = 200;
        // Eight writers take turns 1600 times; a loaded machine needs longer for that than a writer waits by default.
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false) with { LockWait = TimeSpan.FromHours(1) };
        await AddAsync(store, withKey && !keyIsNew, 1);

        await Task.WhenAll(Enumerable.Range(1, writers).Select(writer => Task.Run(async () =>
        {
            for (var save = 0; save < saves; save++)
                await AddAsync(store, withKey, (writer * 1000) + save);
        })));

        await using var context = store.Context(withKey);
        var people = await context.Database.ScanJsonColdStoreAsync<Person>();
        Assert.Equal(1 + (writers * saves), people.Count);
        if (withKey)
            Assert.Empty(FilesHoldingTheMarker(store));
    }
}
