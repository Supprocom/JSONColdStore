using System.Text;
using System.Text.Json;
using JSONColdStore;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreDatabaseSessionTests
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    [Fact]
    public async Task OpenAsyncCreatesMetadataAndExposesRecordStore()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseFsyncOnWrite(false)
            .Build();

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        await session.Records.WriteRecordAsync("Entity", "1", "{}"u8.ToArray());

        Assert.NotEqual(Guid.Empty, session.Metadata.StoreId);
        Assert.Equal(JsonColdStoreCatalog.CurrentFormatVersion, session.Metadata.FormatVersion);
        Assert.True(session.Records.RecordExists("Entity", "1"));
        Assert.True(File.Exists(Path.Combine(root, JsonColdStoreCatalog.StoreFileName)));
    }

    [Fact]
    public async Task OpenAsyncRunsManifestRecoveryBeforeReturning()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseFsyncOnWrite(false)
            .Build();
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Entity", "1", envelope: true);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, targetSegments, "payload"u8.ToArray(), fsync: false);
        var manifest = JsonColdStoreWriteManifest.CreateWrite(targetSegments, payloadLength: 7);
        await WriteManifestAsync(root, manifest);

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);

        Assert.Equal(1, session.RecoveryResult.CompletedManifests);
        Assert.Equal(0, session.RecoveryResult.FailedManifests);
        Assert.False(File.Exists(PendingManifestPath(root, manifest.ManifestId)));
    }

    [Fact]
    public async Task OpenAsyncWithoutWriterLockDoesNotRecoverPendingManifests()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseFsyncOnWrite(false)
            .Build();
        var targetSegments = JsonColdStoreRecordStore.GetRecordPathSegments("Entity", "1", envelope: true);
        await JsonColdStoreAtomicFileWriter.WriteAsync(root, targetSegments, "payload"u8.ToArray(), fsync: false);
        var manifest = JsonColdStoreWriteManifest.CreateDelete(targetSegments);
        await WriteManifestAsync(root, manifest);

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            options,
            acquireWriterLock: false);

        Assert.Equal(0, session.RecoveryResult.CompletedManifests);
        Assert.Equal(0, session.RecoveryResult.FailedManifests);
        Assert.True(File.Exists(PendingManifestPath(root, manifest.ManifestId)));
        Assert.True(session.Records.RecordExists("Entity", "1"));
    }

    [Fact]
    public async Task OpenAsyncDeletesOrphanedAtomicTempFilesAfterWriterLock()
    {
        var root = NewTempDirectory();
        var outsideTemp = Path.Combine(Path.GetDirectoryName(root)!, "outside.jcs.tmp-0123456789abcdef0123456789abcdef");
        var rootTemp = Path.Combine(root, "_store.json.tmp-0123456789abcdef0123456789abcdef");
        var entityDirectory = Path.Combine(root, "entities", "Entity", "records");
        var nestedTemp = Path.Combine(entityDirectory, "1.jcs.tmp-0123456789abcdef0123456789abcdef");
        var snapshotDirectory = Path.Combine(root, "_snapshots", "snapshot-1");
        var snapshotTemp = Path.Combine(snapshotDirectory, "kept.jcs.tmp-0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(entityDirectory);
        Directory.CreateDirectory(snapshotDirectory);
        await File.WriteAllTextAsync(rootTemp, "root temp");
        await File.WriteAllTextAsync(nestedTemp, "nested temp");
        await File.WriteAllTextAsync(snapshotTemp, "snapshot temp");
        await File.WriteAllTextAsync(outsideTemp, "outside temp");
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        try
        {
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);

            Assert.Equal(2, session.RecoveryResult.DeletedTemporaryFiles);
            Assert.False(File.Exists(rootTemp));
            Assert.False(File.Exists(nestedTemp));
            Assert.True(File.Exists(snapshotTemp));
            Assert.True(File.Exists(outsideTemp));
        }
        finally
        {
            if (File.Exists(outsideTemp))
                File.Delete(outsideTemp);
        }
    }

    [Fact]
    public async Task OpenAsyncWithoutWriterLockDoesNotDeleteOrphanedAtomicTempFiles()
    {
        var root = NewTempDirectory();
        var rootTemp = Path.Combine(root, "_store.json.tmp-0123456789abcdef0123456789abcdef");
        await File.WriteAllTextAsync(rootTemp, "root temp");
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            options,
            acquireWriterLock: false);

        Assert.Equal(0, session.RecoveryResult.DeletedTemporaryFiles);
        Assert.True(File.Exists(rootTemp));
    }

    [Fact]
    public async Task OpenAsyncWithoutWriterLockRejectsRecordWrites()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            options,
            acquireWriterLock: false);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.Records.WriteRecordAsync("Entity", "1", "payload"u8.ToArray()));

        Assert.Contains("writer lock", exception.Message);
    }

    [Fact]
    public async Task OpenAsyncWithoutWriterLockDoesNotQuarantineCorruptRead()
    {
        var root = NewTempDirectory();
        var writeOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseChecksums(verifyOnStartup: true, verifyOnRead: true)
            .UseFsyncOnWrite(false)
            .Build();
        var store = new JsonColdStoreRecordStore(writeOptions);
        await store.WriteRecordAsync("Entity", "1", "payload"u8.ToArray());
        await CorruptRecordAsync(root, "Entity", "1");

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(
            writeOptions,
            acquireWriterLock: false);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => session.Records.ReadRecordAsync("Entity", "1"));

        Assert.True(session.Records.RecordExists("Entity", "1"));
        Assert.False(Directory.Exists(Path.Combine(root, "_quarantine", "records")));
    }

    [Fact]
    public async Task OpenAsyncMetadataOnlyDoesNotHydrateRecords()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseChecksums(verifyOnStartup: true, verifyOnRead: true)
            .UseFsyncOnWrite(false)
            .Build();
        var store = new JsonColdStoreRecordStore(options);
        await store.WriteRecordAsync("Entity", "1", "payload"u8.ToArray());
        await CorruptRecordAsync(root, "Entity", "1");

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);

        Assert.Equal(0, session.StartupValidationResult.VerifiedRecords);
        Assert.True(session.Records.RecordExists("Entity", "1"));
    }

    [Fact]
    public async Task OpenAsyncFullHydrationVerifiesStoredRecords()
    {
        var root = NewTempDirectory();
        var writeOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseFsyncOnWrite(false)
            .Build();
        var store = new JsonColdStoreRecordStore(writeOptions);
        await store.WriteRecordAsync("Entity", "1", """{"v":1}"""u8.ToArray());
        await store.WriteRecordAsync("Entity", "2", """{"v":2}"""u8.ToArray());
        var readOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseStartupMode(JsonColdStoreStartupMode.FullHydration)
            .UseFsyncOnWrite(false)
            .Build();

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(readOptions);

        Assert.Equal(2, session.StartupValidationResult.VerifiedRecords);
    }

    [Fact]
    public async Task OpenAsyncFullHydrationRejectsReparsePointCurrentRecordsDirectory()
    {
        var root = NewTempDirectory();
        var outside = NewTempDirectory();
        var recordsDirectory = CurrentRecordsDirectory(root, "Entity");
        Directory.CreateDirectory(Path.GetDirectoryName(recordsDirectory)!);
        var outsideFile = Path.Combine(outside, "outside.jcs");
        await File.WriteAllTextAsync(outsideFile, "outside full hydration");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            recordsDirectory,
            outside,
            nameof(OpenAsyncFullHydrationRejectsReparsePointCurrentRecordsDirectory));
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseStartupMode(JsonColdStoreStartupMode.FullHydration)
            .UseFsyncOnWrite(false)
            .Build();

        var exception = await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreDatabaseSession.OpenAsync(options));

        Assert.Contains("cannot contain reparse-point child directories", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(recordsDirectory, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(outside, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("outside full hydration", await File.ReadAllTextAsync(outsideFile));
        Assert.False(Directory.Exists(Path.Combine(outside, "_quarantine")));
    }

    [Fact]
    public async Task OpenAsyncFullHydrationRejectsChecksumCorruptRecordAndMovesNothing()
    {
        var root = NewTempDirectory();
        var writeOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseChecksums()
            .UseFsyncOnWrite(false)
            .Build();
        var store = new JsonColdStoreRecordStore(writeOptions);
        await store.WriteRecordAsync("Entity", "1", "payload"u8.ToArray());
        await CorruptRecordAsync(root, "Entity", "1");
        var readOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseStartupMode(JsonColdStoreStartupMode.FullHydration)
            .UseChecksums(verifyOnStartup: true, verifyOnRead: false)
            .UseFsyncOnWrite(false)
            .Build();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => JsonColdStoreDatabaseSession.OpenAsync(readOptions));

        Assert.True(store.RecordExists("Entity", "1"));
        Assert.False(Directory.Exists(Path.Combine(root, "_quarantine")));
    }

    [Fact]
    public async Task OpenAsyncFullHydrationWithoutWriterLockDoesNotQuarantineChecksumCorruptRecord()
    {
        var root = NewTempDirectory();
        var writeOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseChecksums()
            .UseFsyncOnWrite(false)
            .Build();
        var store = new JsonColdStoreRecordStore(writeOptions);
        await store.WriteRecordAsync("Entity", "1", "payload"u8.ToArray());
        await CorruptRecordAsync(root, "Entity", "1");
        var readOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseStartupMode(JsonColdStoreStartupMode.FullHydration)
            .UseChecksums(verifyOnStartup: true, verifyOnRead: false)
            .UseFsyncOnWrite(false)
            .Build();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => JsonColdStoreDatabaseSession.OpenAsync(
                readOptions,
                acquireWriterLock: false));

        Assert.True(store.RecordExists("Entity", "1"));
        Assert.False(Directory.Exists(Path.Combine(root, "_quarantine", "records")));
    }

    [Fact]
    public async Task OpenAsyncWithAKeyEncryptsAnExistingPlaintextStoreAndWritesEncryptedRecords()
    {
        var root = NewTempDirectory();
        var plainOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseFsyncOnWrite(false)
            .Build();
        await new JsonColdStoreCatalog(plainOptions).EnsureInitializedAsync();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var encryptedOptions = new JsonColdStoreOptionsBuilder(root)
            .UseCompression(JsonColdStoreCompression.None)
            .UseEncryptionKey(key)
            .UseFsyncOnWrite(false)
            .Build();

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(encryptedOptions))
        {
            Assert.True(session.Metadata.Policy.EncryptionEnabled);
            Assert.False(session.Metadata.EncryptionPending);
            await session.Records.WriteRecordAsync(
                "Entity",
                "1",
                """{"value":"policy-encrypted"}"""u8.ToArray());
        }

        var folder = JsonColdStoreNameEncoder.EncodePathSegment("Entity");
        var recordPath = Path.Combine(
            root,
            "entities",
            folder,
            "records",
            JsonColdStoreEncryptExistingStoreTests.NamesOf(encryptedOptions, folder).Name("1") + ".jcs");
        var recordBytes = await File.ReadAllBytesAsync(recordPath);
        await using var readSession = await JsonColdStoreDatabaseSession.OpenAsync(
            encryptedOptions,
            acquireWriterLock: false);
        var read = await readSession.Records.ReadRecordAsync("Entity", "1");

        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(recordBytes));
        Assert.DoesNotContain("policy-encrypted", Encoding.UTF8.GetString(recordBytes));
        using var document = System.Text.Json.JsonDocument.Parse(read);
        Assert.Equal("policy-encrypted", document.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public async Task OpenAsyncRejectsConcurrentWriters()
    {
        var root = NewTempDirectory();
        var options = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await using var firstSession = await JsonColdStoreDatabaseSession.OpenAsync(options);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseSession.OpenAsync(options with { WriterLockTimeout = TimeSpan.Zero }));
    }

    [Fact]
    public async Task OpenAsyncReleasesWriterLockWhenStartupValidationFails()
    {
        var root = NewTempDirectory();
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var encryptedMetadata = JsonColdStoreStoreMetadata.CreateNew(
            new JsonColdStoreOptionsBuilder(root)
                .UseEncryptionKey(key)
                .UseFsyncOnWrite(false)
                .Build(),
            providerVersion: "test");
        await WriteStoreMetadataAsync(root, encryptedMetadata);
        var plaintextOptions = new JsonColdStoreOptionsBuilder(root)
            .UseFsyncOnWrite(false)
            .Build();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JsonColdStoreDatabaseSession.OpenAsync(plaintextOptions));

        using var databaseLock = await JsonColdStoreDatabaseLock.AcquireAsync(plaintextOptions);
        Assert.True(File.Exists(Path.Combine(
            root,
            JsonColdStoreDatabaseLock.LockDirectoryName,
            JsonColdStoreDatabaseLock.WriterLockFileName)));
    }

    private static async Task WriteManifestAsync(string root, JsonColdStoreWriteManifest manifest)
    {
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            root,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions),
            fsync: false);
    }

    private static async Task WriteStoreMetadataAsync(string root, JsonColdStoreStoreMetadata metadata)
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(
            Path.Combine(root, JsonColdStoreCatalog.StoreFileName),
            JsonSerializer.SerializeToUtf8Bytes(metadata, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            }));
    }

    private static string PendingManifestPath(string root, Guid manifestId) =>
        Path.Combine(root, "_transactions", "pending", manifestId.ToString("N") + ".json");

    private static async Task CorruptRecordAsync(string root, string entityName, string recordId)
    {
        var recordPath = JsonColdStorePathValidator.GetSafeChildPath(
            root,
            [.. JsonColdStoreRecordStore.GetRecordPathSegments(entityName, recordId, envelope: true)]);
        var bytes = await File.ReadAllBytesAsync(recordPath);
        bytes[^1] ^= 0x7F;
        await File.WriteAllBytesAsync(recordPath, bytes);
    }

    private static string CurrentRecordsDirectory(string root, string entityName) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            root,
            "entities",
            JsonColdStoreNameEncoder.EncodePathSegment(entityName),
            "records");

    private static string NewTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-session-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
