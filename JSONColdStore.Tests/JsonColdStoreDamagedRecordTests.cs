using System.IO.Compression;
using System.Security.Cryptography;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

/// <summary>
/// One damaged record file is named by a read and set aside by a repair, however it is damaged. When the settings
/// may be what is wrong, a repair moves nothing.
/// </summary>
public sealed class JsonColdStoreDamagedRecordTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "damaged-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ARecordThatCannotBeUnpackedIsNamedAndSetAside()
    {
        var options = Builder().UseCompression(JsonColdStoreCompression.Brotli).Build();
        var file = await SeedAsync(options);
        var bytes = await File.ReadAllBytesAsync(file);
        // No compressed content starts with this byte: the format reserves it.
        bytes[^CompressedLength(Json(1))] = 0x11;
        await File.WriteAllBytesAsync(file, bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Reader(options).ReadRecordAsync("Entity", "1"));

        Assert.Contains(Path.GetFileName(file), error.Message, StringComparison.Ordinal);
        await AssertOnlyTheFirstIsSetAsideAsync(options, file);
    }

    [Fact]
    public async Task ARecordThatCannotBeDecryptedIsNamedAndSetAside()
    {
        var options = Builder().UseEncryptionKey(Key(1)).Build();
        var file = await SeedAsync(options);
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file, bytes);

        var error = await Assert.ThrowsAnyAsync<CryptographicException>(
            () => Reader(options).ReadRecordAsync("Entity", "1"));

        Assert.Contains(Path.GetFileName(file), error.Message, StringComparison.Ordinal);
        await AssertOnlyTheFirstIsSetAsideAsync(options, file);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordThatIsNotEncryptedInAnEncryptedStoreIsSetAside(bool required)
    {
        var files = new JsonColdStoreFileBinding { StoreId = Guid.NewGuid(), Format = JsonColdStoreFileBinding.CurrentFormat, Encrypted = true };
        var options = Builder()
            .UseEncryption(new JsonColdStoreEncryptionOptions { Key = Key(1), RequireEncryptedStore = required })
            .Build() with { Files = files };
        var file = await SeedAsync(options);
        await File.WriteAllBytesAsync(
            file,
            JsonColdStorePayloadCodec.Encode(
                Json(1),
                Builder().Build() with { Files = files },
                JsonColdStoreFilePath.In(_directory, file)));

        await AssertOnlyTheFirstIsSetAsideAsync(options, file);
    }

    [Fact]
    public async Task WithAnotherEncryptionKeyARepairMovesNothing()
    {
        await SeedAsync(Builder().UseEncryptionKey(Key(1)).Build());

        await AssertNothingIsMovedAsync(Builder().UseEncryptionKey(Key(2)).Build());
    }

    [Fact]
    public async Task WithAnotherKeyIdARepairMovesNothing()
    {
        await SeedAsync(WithKeyId("first"));

        var error = await AssertNothingIsMovedAsync(WithKeyId("second"));

        Assert.Contains("another key id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithAnotherIntegrityKeyNeitherAReadNorARepairMovesAnything()
    {
        await SeedAsync(WithIntegrityKey(1));
        var options = WithIntegrityKey(2);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => new JsonColdStoreRecordStore(options).ReadRecordAsync("Entity", "1"));

        await AssertNothingIsMovedAsync(options);
    }

    private static byte[] Json(int id) => System.Text.Encoding.UTF8.GetBytes($$"""{"id":{{id}}}""");

    private static JsonColdStoreEncryptionKey Key(byte value) =>
        JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat(value, 32).ToArray());

    private static int CompressedLength(byte[] content)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            brotli.Write(content);
        return (int)output.Length;
    }

    private JsonColdStoreOptionsBuilder Builder() =>
        new JsonColdStoreOptionsBuilder(_directory).UseFsyncOnWrite(false);

    private JsonColdStoreOptions WithKeyId(string keyId) =>
        Builder().UseEncryption(new JsonColdStoreEncryptionOptions { Key = Key(1), KeyId = keyId }).Build();

    private JsonColdStoreOptions WithIntegrityKey(byte value) =>
        Builder()
            .UseChecksums(verifyOnStartup: true, verifyOnRead: true)
            .UseIntegrityKey(JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat(value, 32).ToArray()))
            .Build();

    private static JsonColdStoreRecordStore Reader(JsonColdStoreOptions options) => new(options, allowStorageMutations: false);

    // Three records; returns the file of the first.
    private async Task<string> SeedAsync(JsonColdStoreOptions options)
    {
        Directory.CreateDirectory(_directory);
        var store = new JsonColdStoreRecordStore(options);
        await store.WriteRecordAsync("Entity", "1", Json(1));
        var first = RecordFiles().Single();
        await store.WriteRecordAsync("Entity", "2", Json(2));
        await store.WriteRecordAsync("Entity", "3", Json(3));
        return first;
    }

    private string[] RecordFiles() =>
        Directory.GetFiles(Path.Combine(_directory, "entities"), "*.jcs", SearchOption.AllDirectories);

    private string[] SetAside() =>
        Directory.Exists(Path.Combine(_directory, "_quarantine"))
            ? Directory.GetFiles(Path.Combine(_directory, "_quarantine"), "*.jcs", SearchOption.AllDirectories)
            : [];

    private async Task AssertOnlyTheFirstIsSetAsideAsync(JsonColdStoreOptions options, string first)
    {
        var damaged = await File.ReadAllBytesAsync(first);
        var store = new JsonColdStoreRecordStore(options);

        var result = await store.RepairAllRecordsAsync();

        Assert.Equal(2, result.VerifiedRecords);
        Assert.Equal(1, result.QuarantinedRecords);
        Assert.False(File.Exists(first));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(Assert.Single(SetAside())));
        Assert.Equal(Json(2), await store.ReadRecordAsync("Entity", "2"));
        Assert.Equal(Json(3), await store.ReadRecordAsync("Entity", "3"));
    }

    private async Task<InvalidOperationException> AssertNothingIsMovedAsync(JsonColdStoreOptions options)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonColdStoreRecordStore(options).RepairAllRecordsAsync());

        Assert.Contains("Nothing was changed", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, RecordFiles().Length);
        Assert.Empty(SetAside());
        return error;
    }
}
