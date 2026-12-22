using System.Text;
using JSONColdStore;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A key added to a store that was written without one encrypts the whole store at the first write.</summary>
public sealed class JsonColdStoreAddedKeyTests
{
    private const string Marker = "MARKER";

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
    public async Task AConversionStoppedAfterAnyStepIsFinishedByTheNextWrite()
    {
        var steps = 0;
        for (var stopAt = 1; ; stopAt++)
        {
            var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
            await BuildPlainStoreAsync(store);
            var seen = 0;
            var settings = new JsonColdStoreEncryptionConversionSettings
            {
                AfterStep = _ =>
                {
                    if (++seen == stopAt)
                        throw new OperationCanceledException("stop");
                },
            };

            try
            {
                await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
                    store.Options(withKey: true),
                    legacyFolders: [nameof(Person)],
                    conversionSettings: settings);
                if (seen < stopAt)
                    break;
            }
            catch (OperationCanceledException)
            {
            }

            steps++;
            // Half done, the store is still a valid store.
            Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3"], await ReadNamesAsync(store, withKey: true));
            await AddAsync(store, withKey: true, 4);
            Assert.Empty(FilesHoldingTheMarker(store));
            Assert.Equal(["MARKER-1", "MARKER-2", "MARKER-3", "MARKER-4"], await ReadNamesAsync(store, withKey: true));
        }

        Assert.True(steps > 10, $"only {steps} points to stop at");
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
    public async Task WhileAStoreIsBeingEncryptedThereIsNoSecondWriter()
    {
        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);

        using var first = await JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: true));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: false)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: true)));
    }

    [Fact]
    public async Task AWriterThatStillHoldsTheLockKeepsItsFileWhenAnotherOneCloses()
    {
        // Without a key two writers may hold the lock together on Unix; Windows lets only one in.
        if (OperatingSystem.IsWindows())
            return;

        var store = NewStore(JsonColdStoreCompression.None, integrityKey: false);
        await BuildPlainStoreAsync(store);
        var first = await JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: false));
        using var second = await JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: false));

        first.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseLock.AcquireAsync(store.Options(withKey: true)));
    }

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

    private static async Task BuildPlainStoreAsync(Store store)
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

    private static void Write(Store store, string relativePath, string text)
    {
        var path = Path.Combine(store.Directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static async Task AddAsync(Store store, bool withKey, params int[] ids)
    {
        await using var context = store.Context(withKey);
        foreach (var id in ids)
            context.People.Add(new Person { Id = id, Name = $"{Marker}-{id}" });
        await context.SaveChangesAsync();
    }

    private static async Task<string[]> ReadNamesAsync(Store store, bool withKey)
    {
        await using var context = store.Context(withKey);
        var people = await context.Database.ScanJsonColdStoreAsync<Person>();
        // The old-layout record is read as well; it is left out so the list is the records of the current layout.
        return people.Where(person => person.Id < 9).Select(person => person.Name).Order().ToArray();
    }

    /// <summary>Files whose bytes hold the marker, plain or in an envelope that needs no key to open.</summary>
    private static string[] FilesHoldingTheMarker(Store store)
    {
        var plainOptions = new JsonColdStoreOptionsBuilder(store.Directory).Build();
        plainOptions = plainOptions with { Integrity = plainOptions.Integrity with { VerifyOnRead = false } };
        return Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                var bytes = File.ReadAllBytes(path);
                if (JsonColdStorePayloadCodec.IsEnvelope(bytes) && !JsonColdStorePayloadCodec.IsEncryptedEnvelope(bytes))
                    bytes = JsonColdStorePayloadCodec.Decode(bytes, plainOptions);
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

    private static Store NewStore(JsonColdStoreCompression compression, bool integrityKey)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new Store(
            directory,
            compression,
            integrityKey ? JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)7, 32).ToArray()) : null);
    }

    private sealed record Store(string Directory, JsonColdStoreCompression Compression, JsonColdStoreIntegrityKey? Integrity)
    {
        private void Configure(JsonColdStoreOptionsBuilder builder, bool withKey)
        {
            builder.UseFsyncOnWrite(false).UseCompression(Compression);
            if (Integrity is not null)
                builder.UseIntegrityKey(Integrity);
            if (withKey)
                builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)3, 32).ToArray()));
        }

        internal JsonColdStoreOptions Options(bool withKey)
        {
            var builder = new JsonColdStoreOptionsBuilder(Directory);
            Configure(builder, withKey);
            return builder.Build();
        }

        internal PeopleContext Context(bool withKey) =>
            new(new DbContextOptionsBuilder<PeopleContext>()
                .UseJsonColdStoreDatabase(Directory, builder => Configure(builder, withKey))
                .Options);
    }

    private sealed class PeopleContext(DbContextOptions<PeopleContext> options) : DbContext(options)
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Person>().HasIndex(person => person.Name);
    }

    private sealed class Person
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}
