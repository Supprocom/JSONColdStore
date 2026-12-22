using System.Text;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

/// <summary>
/// A compressed file that was not written with the store's key is refused before it is unpacked. The files here
/// can't be unpacked, so a refusal that names the missing key came first.
/// </summary>
public sealed class JsonColdStorePlantedFileTests
{
    private static readonly JsonColdStoreFilePath Place = JsonColdStoreFilePath.Of("entities", "a", "records", "b.jcs");

    [Fact]
    public void WithAnEncryptionKeyAFileThatIsNotEncryptedIsNotUnpacked()
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        var binding = Binding(encrypted: true, keyed: false);
        var store = Builder().UseEncryptionKey(key).UseChecksums().Build() with { Files = binding };
        var planted = Damage(JsonColdStorePayloadCodec.Encode(
            "payload"u8,
            Builder().UseCompression(JsonColdStoreCompression.Brotli).UseChecksums().Build() with { Files = binding },
            Place));

        var exception = Assert.Throws<InvalidDataException>(() => JsonColdStorePayloadCodec.Decode(planted, store, Place));

        Assert.Contains("not encrypted", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithAnEncryptionKeyAFileOfAnotherKeyIsNotUnpacked()
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        using var other = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)2, 32).ToArray());
        var binding = Binding(encrypted: true, keyed: false);
        var store = Builder().UseEncryptionKey(key).Build() with { Files = binding };
        var planted = JsonColdStorePayloadCodec.Encode(
            "payload"u8,
            Builder().UseCompression(JsonColdStoreCompression.Brotli).UseEncryptionKey(other).Build() with { Files = binding },
            Place);

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(
            () => JsonColdStorePayloadCodec.Decode(planted, store, Place));
    }

    [Theory]
    [InlineData(false, "does not contain a keyed checksum")]
    [InlineData(true, "checksum is invalid")]
    public void WithAnIntegrityKeyAFileWithoutItsChecksumIsNotUnpacked(bool otherKey, string message)
    {
        using var key = JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        using var other = JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)2, 32).ToArray());
        var binding = Binding(encrypted: false, keyed: true);
        // Checksums are not verified on reading here: the store's key alone decides.
        var store = Builder().UseIntegrityKey(key).Build() with { Files = binding };
        Assert.False(store.Integrity.VerifyOnRead);
        var writer = Builder().UseCompression(JsonColdStoreCompression.Brotli).UseChecksums();
        if (otherKey)
            writer.UseIntegrityKey(other);

        var planted = Damage(JsonColdStorePayloadCodec.Encode("payload"u8, writer.Build() with { Files = binding }, Place));

        var exception = Assert.Throws<InvalidDataException>(() => JsonColdStorePayloadCodec.Decode(planted, store, Place));

        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreFileWithoutTheKeysChecksumIsNotUnpacked(bool encryptionKey)
    {
        using var integrity = JsonColdStoreIntegrityKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        using var encryption = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Repeat((byte)1, 32).ToArray());
        var builder = Builder();
        _ = encryptionKey ? builder.UseEncryptionKey(encryption) : builder.UseIntegrityKey(integrity);
        var store = builder.Build();
        Directory.CreateDirectory(store.DatabaseDirectory);
        // It can be unpacked and its checksum is right, but what it holds is no store file.
        await File.WriteAllBytesAsync(
            Path.Combine(store.DatabaseDirectory, "_store.json"),
            JsonColdStorePayloadCodec.Encode(
                Encoding.UTF8.GetBytes(new string('a', 5000)),
                Builder().UseCompression(JsonColdStoreCompression.Brotli).UseChecksums().Build() with
                {
                    Files = new JsonColdStoreFileBinding { Format = BindingFormat },
                },
                JsonColdStoreFilePath.Of("_store.json")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonColdStoreCatalog(store).LoadAndValidateAsync());

        Assert.Contains("carries no keyed checksum", exception.Message, StringComparison.Ordinal);
    }

    private const int BindingFormat = 2;

    private static JsonColdStoreFileBinding Binding(bool encrypted, bool keyed) => new()
    {
        StoreId = Guid.NewGuid(),
        Format = BindingFormat,
        Encrypted = encrypted,
        Keyed = keyed,
    };

    private static JsonColdStoreOptionsBuilder Builder() => new(
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N")));

    // The end of the envelope is its payload.
    private static byte[] Damage(byte[] envelope)
    {
        envelope.AsSpan(envelope.Length - 4).Fill(0xFF);
        return envelope;
    }
}
