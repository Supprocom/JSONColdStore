using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace JSONColdStore.Storage;

internal static class JsonColdStorePayloadCodec
{
    private const byte Version = 1;
    private const byte BoundVersion = 2;
    private const int StoreIdLength = 16;
    private const byte CompressedFlag = 1;
    private const byte EncryptedFlag = 2;
    private const byte ChecksumFlag = 4;
    private const byte KeyedIntegrityFlag = 8;
    private const byte KnownFlags = CompressedFlag | EncryptedFlag | ChecksumFlag | KeyedIntegrityFlag;
    private const byte CompressionNone = 0;
    private const byte CompressionBrotli = 1;
    private const byte EncryptionNone = 0;
    private const byte EncryptionAes256Gcm = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int ChecksumLength = 32;
    private const int HeaderLength = 20;
    private const int AutoCompressionThresholdBytes = 4096;

    private static ReadOnlySpan<byte> Magic => "JCS1"u8;

    private static ReadOnlySpan<byte> ContextMagic => "JCS2"u8;

    private const string NotConvertedMessage =
        "The file couldn't be decrypted with the store's key and wasn't converted.";

    /// <summary>
    /// Whether the error is for a file a conversion left as it was. A read leaves it in place; Repair quarantines it.
    /// </summary>
    internal static bool IsNotConverted(InvalidDataException exception) =>
        exception.Message.StartsWith(NotConvertedMessage, StringComparison.Ordinal);

    /// <summary>Whether the bytes are an encrypted envelope that the configured key decrypts.</summary>
    internal static bool CanDecrypt(
        ReadOnlySpan<byte> encoded,
        JsonColdStoreEncryptionOptions encryption,
        JsonColdStoreFilePath file)
    {
        try
        {
            var envelope = ReadEnvelope(encoded);
            if (!envelope.Encrypted
                || (!string.IsNullOrEmpty(envelope.KeyId)
                    && !string.IsNullOrEmpty(encryption.KeyId)
                    && !string.Equals(envelope.KeyId, encryption.KeyId, StringComparison.Ordinal)))
            {
                return false;
            }

            _ = Decrypt(
                envelope.Payload.Span,
                envelope.Nonce.Span,
                envelope.Tag.Span,
                encryption.Key,
                envelope.Version == BoundVersion ? Context(envelope, file) : []);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the store's key decrypts the bytes, but they name another key id than the configured one: a setting,
    /// not damage.
    /// </summary>
    internal static bool IsOfAnotherKeyId(
        ReadOnlySpan<byte> encoded,
        JsonColdStoreOptions options,
        JsonColdStoreFilePath file)
    {
        if (options.Encryption is not { KeyId.Length: > 0 } encryption || !IsEncryptedEnvelope(encoded))
            return false;

        return !CanDecrypt(encoded, encryption, file) && CanDecrypt(encoded, encryption with { KeyId = null }, file);
    }

    internal static bool IsEnvelope(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= 4 && encoded[..4].SequenceEqual(Magic);

    /// <summary>
    /// With RequireEncryptedStore a file that is not encrypted is not one the store wrote: it is refused before it
    /// is used.
    /// </summary>
    internal static void ThrowIfNotEncryptedWhereRequired(
        ReadOnlySpan<byte> bytes,
        JsonColdStoreOptions options,
        string fileKind,
        string path)
    {
        if (options.Encryption?.RequireEncryptedStore == true && !IsEncryptedEnvelope(bytes))
        {
            throw new InvalidOperationException(
                $"The JSONColdStore {fileKind} file '{path}' is not encrypted, and the store requires encrypted "
                + "payloads. It was not used and nothing was changed. Restore it from a backup.");
        }
    }

    internal static bool HasChecksum(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= HeaderLength
        && IsEnvelope(encoded)
        && (encoded[5] & ChecksumFlag) != 0;

    /// <summary>Whether the bytes are an envelope whose header says its checksum was made with an integrity key.</summary>
    internal static bool HasKeyedChecksum(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= HeaderLength
        && IsEnvelope(encoded)
        && (encoded[5] & KeyedIntegrityFlag) != 0;

    /// <summary>
    /// Whether the key matches the keyed checksum the envelope carries, or null when the bytes are no envelope
    /// or carry no keyed checksum (so they say nothing about the key).
    /// </summary>
    internal static bool? MatchesKeyedIntegrity(
        ReadOnlySpan<byte> encoded,
        JsonColdStoreIntegrityKey key,
        JsonColdStoreFilePath file = default)
    {
        if (encoded.Length < HeaderLength || !IsEnvelope(encoded))
            return null;

        Envelope envelope;
        try
        {
            envelope = ReadEnvelope(encoded);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        if (!envelope.HasChecksum || !envelope.HasKeyedIntegrity)
            return null;

        var context = envelope.Version == BoundVersion ? Context(envelope, file) : [];

        return CryptographicOperations.FixedTimeEquals(
            ComputeIntegrityTag([.. context, .. envelope.Payload.Span], key),
            envelope.Checksum.Span);
    }

    /// <summary>Whether the bytes are an envelope whose header says the payload is encrypted.</summary>
    internal static bool IsEncryptedEnvelope(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= HeaderLength
        && IsEnvelope(encoded)
        && encoded[4] is Version or BoundVersion
        && (encoded[5] & EncryptedFlag) != 0;

    /// <summary>Whether the bytes are an envelope of a known version whose payload is not encrypted.</summary>
    internal static bool IsPlainEnvelope(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= HeaderLength
        && IsEnvelope(encoded)
        && encoded[4] is Version or BoundVersion
        && (encoded[5] & EncryptedFlag) == 0;

    internal static bool IsBoundEnvelope(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= HeaderLength + StoreIdLength
        && IsEnvelope(encoded)
        && encoded[4] == BoundVersion;

    /// <summary>The store id a bound envelope carries, or null for any other bytes.</summary>
    internal static Guid? BoundStoreId(ReadOnlySpan<byte> encoded) =>
        IsBoundEnvelope(encoded) ? new Guid(encoded.Slice(HeaderLength, StoreIdLength)) : null;

    /// <summary>A document that may still be plain, while the store's files aren't all bound.</summary>
    internal static byte[] DecodeDocument(ReadOnlySpan<byte> bytes, JsonColdStoreOptions options, JsonColdStoreFilePath file)
    {
        if (IsEnvelope(bytes))
            return Decode(bytes, options, file);

        if (options.Files is { Strict: true })
            throw new InvalidDataException($"The JSONColdStore file '{file.Value}' is plain, and the store's files are not.");

        return bytes.ToArray();
    }

    /// <summary>
    /// The envelope of a file. In a store whose files are bound it is bound to the store and to
    /// <paramref name="file"/>, its place.
    /// </summary>
    internal static byte[] Encode(
        ReadOnlySpan<byte> plaintext,
        JsonColdStoreOptions options,
        JsonColdStoreFilePath file = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var payload = plaintext.ToArray();
        byte flags = 0;
        byte compression = CompressionNone;

        if (ShouldTryCompression(options.Compression, plaintext.Length))
        {
            var compressed = CompressBrotli(payload);
            if (options.Compression == JsonColdStoreCompression.Brotli || compressed.Length < payload.Length)
            {
                payload = compressed;
                flags |= CompressedFlag;
                compression = CompressionBrotli;
            }
        }

        byte encryption = EncryptionNone;
        var keyIdBytes = Array.Empty<byte>();
        var nonce = Array.Empty<byte>();
        var tag = Array.Empty<byte>();

        if (options.Encryption is not null)
        {
            keyIdBytes = string.IsNullOrWhiteSpace(options.Encryption.KeyId)
                ? []
                : Encoding.UTF8.GetBytes(options.Encryption.KeyId);

            flags |= EncryptedFlag;
            encryption = EncryptionAes256Gcm;
        }

        if (options.Integrity.EnableChecksums)
        {
            flags |= ChecksumFlag;
            if (options.Integrity.Key is not null)
                flags |= KeyedIntegrityFlag;
        }

        var version = options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat } ? BoundVersion : Version;
        var storeId = options.Files?.StoreId ?? Guid.Empty;
        var context = version == BoundVersion
            ? Context(flags, compression, encryption, keyIdBytes, storeId, file)
            : [];
        if (options.Encryption is not null)
            (payload, nonce, tag) = Encrypt(payload, options.Encryption.Key, context);

        var checksum = options.Integrity.EnableChecksums
            ? ComputeIntegrityTag([.. context, .. payload], options.Integrity.Key)
            : [];

        return WriteEnvelope(version, storeId, flags, compression, encryption, keyIdBytes, nonce, tag, checksum, payload);
    }

    internal static byte[] Decode(
        ReadOnlySpan<byte> encoded,
        JsonColdStoreOptions options,
        JsonColdStoreFilePath file = default) =>
        Decode(encoded, options, file, allowInnerEnvelope: true);

    private static byte[] Decode(
        ReadOnlySpan<byte> encoded,
        JsonColdStoreOptions options,
        JsonColdStoreFilePath file,
        bool allowInnerEnvelope)
    {
        ArgumentNullException.ThrowIfNull(options);

        var envelope = ReadEnvelope(encoded);
        if (envelope.Encrypted && options.Encryption is null)
            throw new InvalidOperationException("An encryption key is required to read this payload.");

        if (!envelope.Encrypted && options.Encryption?.RequireEncryptedStore == true)
            throw new InvalidOperationException("The store requires encrypted payloads.");

        // Anybody can write a file with a plain checksum. In an encrypted store it is refused before it is unpacked.
        if (!envelope.Encrypted && options.Files is { Strict: true, Encrypted: true })
            throw new InvalidDataException("The payload is not encrypted, and the store's files are.");

        var bound = envelope.Version == BoundVersion;

        // A conversion leaves a file it can't decrypt as it was: older, or bound without a keyed checksum.
        if (options.Files is { Strict: true } converted
            && envelope.Encrypted
            && (!bound || (converted.Keyed && !envelope.HasKeyedIntegrity))
            && !CanDecrypt(encoded, options.Encryption!, file))
        {
            throw new InvalidDataException($"{NotConvertedMessage} File: {file.Value}");
        }

        if (!bound && options.Files is { Strict: true })
            throw new InvalidDataException("The payload is in an older file format than the store's.");

        if (bound && options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat } files
            && files.StoreId != envelope.StoreId)
        {
            throw new InvalidDataException("The payload belongs to another store.");
        }

        var context = bound ? Context(envelope, file) : [];

        // With an integrity key, a bound file has to carry a keyed checksum once the store file says they all do;
        // what the file itself says does not decide.
        var keyRequired = bound
            && options.Integrity is { EnableChecksums: true, Key: not null }
            && options.Files is null or { Keyed: true, Pending: false };
        if (keyRequired && !envelope.HasKeyedIntegrity)
            throw new InvalidDataException("The payload does not contain a keyed checksum.");

        var payload = envelope.Payload.ToArray();
        if (options.Integrity.VerifyOnRead || keyRequired)
        {
            if (!envelope.HasChecksum)
                throw new InvalidDataException("The payload does not contain a checksum.");

            var actualChecksum = envelope.HasKeyedIntegrity
                ? ComputeRequiredIntegrityTag([.. context, .. payload], options.Integrity.Key)
                : SHA256.HashData([.. context, .. payload]);
            if (!CryptographicOperations.FixedTimeEquals(actualChecksum, envelope.Checksum.Span))
                throw ChecksumMismatch(envelope.HasKeyedIntegrity);
        }

        if (envelope.Encrypted)
        {
            if (!string.IsNullOrEmpty(envelope.KeyId)
                && !string.IsNullOrEmpty(options.Encryption!.KeyId)
                && !string.Equals(envelope.KeyId, options.Encryption.KeyId, StringComparison.Ordinal))
            {
                throw new CryptographicException("The encrypted payload key id does not match the configured key.");
            }

            payload = Decrypt(payload, envelope.Nonce.Span, envelope.Tag.Span, options.Encryption!.Key, context);
        }

        if (envelope.Compressed)
            payload = DecompressBrotli(payload);

        // Encrypting a plain store keeps a file whole inside the new envelope when it cannot be decoded
        // there (a checksum that does not match the configured key, for one). JSON never starts with the
        // magic, so an envelope in the payload is that file: decode it with every check, once.
        if (allowInnerEnvelope && IsEnvelope(payload))
        {
            // The kept file is what it was before the conversion, so the older format is read here.
            var inner = options with
            {
                Encryption = options.Encryption is null
                    ? null
                    : options.Encryption with { RequireEncryptedStore = false },
                Files = null,
            };
            return Decode(payload, inner, file, allowInnerEnvelope: false);
        }

        return payload;
    }

    private const string KeyedMismatchKey = "JSONColdStore.ChecksumMismatchKeyed";

    private static InvalidDataException ChecksumMismatch(bool keyed)
    {
        var exception = new InvalidDataException("The payload checksum is invalid.");
        exception.Data[KeyedMismatchKey] = keyed;
        return exception;
    }

    /// <summary>
    /// Whether a checksum made with an integrity key doesn't match: damage and another configured key look the same.
    /// </summary>
    internal static bool IsKeyedMismatch(InvalidDataException exception) => exception.Data[KeyedMismatchKey] is true;

    private static bool ShouldTryCompression(JsonColdStoreCompression compression, int byteCount) =>
        compression switch
        {
            JsonColdStoreCompression.None => false,
            JsonColdStoreCompression.Brotli => true,
            JsonColdStoreCompression.Auto => byteCount >= AutoCompressionThresholdBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported compression mode."),
        };

    private static byte[] CompressBrotli(ReadOnlySpan<byte> input)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            brotli.Write(input);
        }

        return output.ToArray();
    }

    private static byte[] DecompressBrotli(ReadOnlySpan<byte> input)
    {
        using var source = new MemoryStream(input.ToArray());
        using var brotli = new BrotliStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        try
        {
            brotli.CopyTo(output);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("The payload's compressed content is damaged.", exception);
        }

        return output.ToArray();
    }

    private static byte[] Context(Envelope envelope, JsonColdStoreFilePath file) =>
        Context(
            envelope.Flags,
            envelope.Compressed ? CompressionBrotli : CompressionNone,
            envelope.Encrypted ? EncryptionAes256Gcm : EncryptionNone,
            Encoding.UTF8.GetBytes(envelope.KeyId),
            envelope.StoreId,
            file);

    // Everything that says what a file is and where it belongs. The key id and the path carry their lengths: the
    // checksum is over this followed by the payload, so where each field ends has to be part of it.
    private static byte[] Context(
        byte flags,
        byte compression,
        byte encryption,
        ReadOnlySpan<byte> keyId,
        Guid storeId,
        JsonColdStoreFilePath file)
    {
        if (string.IsNullOrEmpty(file.Value))
            throw new InvalidOperationException("A bound JSONColdStore file needs its path.");

        Span<byte> keyIdLength = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(keyIdLength, checked((ushort)keyId.Length));
        var path = Encoding.UTF8.GetBytes(file.Value);
        Span<byte> pathLength = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pathLength, path.Length);
        return
        [
            .. ContextMagic,
            flags,
            compression,
            encryption,
            .. keyIdLength,
            .. keyId,
            .. storeId.ToByteArray(),
            .. pathLength,
            .. path,
        ];
    }

    private static (byte[] Ciphertext, byte[] Nonce, byte[] Tag) Encrypt(
        ReadOnlySpan<byte> plaintext,
        JsonColdStoreEncryptionKey key,
        ReadOnlySpan<byte> context)
    {
        var keyBytes = key.CopyBytes();
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceLength);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagLength];
            using var aes = new AesGcm(keyBytes, TagLength);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, context);
            return (ciphertext, nonce, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static byte[] ComputeIntegrityTag(
        ReadOnlySpan<byte> payload,
        JsonColdStoreIntegrityKey? key)
    {
        if (key is null)
            return SHA256.HashData(payload);

        var keyBytes = key.CopyBytes();
        try
        {
            return HMACSHA256.HashData(keyBytes, payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static byte[] ComputeRequiredIntegrityTag(
        ReadOnlySpan<byte> payload,
        JsonColdStoreIntegrityKey? key)
    {
        if (key is null)
            throw new InvalidOperationException("An integrity key is required to verify this payload.");

        return ComputeIntegrityTag(payload, key);
    }

    private static byte[] Decrypt(
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag,
        JsonColdStoreEncryptionKey key,
        ReadOnlySpan<byte> context)
    {
        var keyBytes = key.CopyBytes();
        try
        {
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(keyBytes, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, context);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static byte[] WriteEnvelope(
        byte version,
        Guid storeId,
        byte flags,
        byte compression,
        byte encryption,
        ReadOnlySpan<byte> keyId,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag,
        ReadOnlySpan<byte> checksum,
        ReadOnlySpan<byte> payload)
    {
        if (keyId.Length > ushort.MaxValue
            || nonce.Length > ushort.MaxValue
            || tag.Length > ushort.MaxValue
            || checksum.Length > ushort.MaxValue)
        {
            throw new InvalidOperationException("Envelope metadata is too large.");
        }

        var storeIdLength = version == BoundVersion ? StoreIdLength : 0;
        var output = new byte[
            HeaderLength + storeIdLength + keyId.Length + nonce.Length + tag.Length + checksum.Length + payload.Length];
        Magic.CopyTo(output);
        output[4] = version;
        output[5] = flags;
        output[6] = compression;
        output[7] = encryption;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(8, 2), checked((ushort)keyId.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(10, 2), checked((ushort)nonce.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(12, 2), checked((ushort)tag.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(14, 2), checked((ushort)checksum.Length));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16, 4), payload.Length);

        var cursor = HeaderLength;
        if (version == BoundVersion)
            _ = storeId.TryWriteBytes(output.AsSpan(cursor));
        cursor += storeIdLength;
        keyId.CopyTo(output.AsSpan(cursor));
        cursor += keyId.Length;
        nonce.CopyTo(output.AsSpan(cursor));
        cursor += nonce.Length;
        tag.CopyTo(output.AsSpan(cursor));
        cursor += tag.Length;
        checksum.CopyTo(output.AsSpan(cursor));
        cursor += checksum.Length;
        payload.CopyTo(output.AsSpan(cursor));
        return output;
    }

    private static Envelope ReadEnvelope(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < HeaderLength || !IsEnvelope(encoded))
            throw new InvalidDataException("The payload is not a JSONColdStore envelope.");

        if (encoded[4] is not (Version or BoundVersion))
            throw new InvalidDataException($"Unsupported JSONColdStore envelope version {encoded[4]}.");

        var flags = encoded[5];
        var compression = encoded[6];
        var encryption = encoded[7];
        var keyIdLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(8, 2));
        var nonceLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(10, 2));
        var tagLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(12, 2));
        var checksumLength = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(14, 2));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(16, 4));

        if (payloadLength < 0)
            throw new InvalidDataException("Envelope payload length cannot be negative.");
        if ((flags & ~KnownFlags) != 0)
            throw new InvalidDataException("Unsupported payload envelope flags.");

        var storeIdLength = encoded[4] == BoundVersion ? StoreIdLength : 0;
        var expectedLength = HeaderLength + storeIdLength + keyIdLength + nonceLength + tagLength + checksumLength + payloadLength;
        if (encoded.Length != expectedLength)
            throw new InvalidDataException("Envelope length does not match its header.");

        var compressed = (flags & CompressedFlag) != 0;
        var encrypted = (flags & EncryptedFlag) != 0;
        var hasChecksum = (flags & ChecksumFlag) != 0;
        var hasKeyedIntegrity = (flags & KeyedIntegrityFlag) != 0;
        if (compressed && compression != CompressionBrotli)
            throw new InvalidDataException("Unsupported compression algorithm.");
        if (!compressed && compression != CompressionNone)
            throw new InvalidDataException("Compression metadata is inconsistent.");
        if (encrypted && encryption != EncryptionAes256Gcm)
            throw new InvalidDataException("Unsupported encryption algorithm.");
        if (!encrypted && encryption != EncryptionNone)
            throw new InvalidDataException("Encryption metadata is inconsistent.");
        if (encrypted && (nonceLength != NonceLength || tagLength != TagLength))
            throw new InvalidDataException("AES-GCM envelope metadata is invalid.");
        if (!encrypted && (keyIdLength != 0 || nonceLength != 0 || tagLength != 0))
            throw new InvalidDataException("Encryption metadata is inconsistent.");
        if (hasChecksum && checksumLength != ChecksumLength)
            throw new InvalidDataException("Payload checksum metadata is invalid.");
        if (!hasChecksum && checksumLength != 0)
            throw new InvalidDataException("Payload checksum metadata is inconsistent.");
        if (hasKeyedIntegrity && !hasChecksum)
            throw new InvalidDataException("Keyed integrity metadata requires a checksum.");

        var cursor = HeaderLength;
        var storeId = storeIdLength == 0 ? Guid.Empty : new Guid(encoded.Slice(cursor, storeIdLength));
        cursor += storeIdLength;
        var keyId = Encoding.UTF8.GetString(encoded.Slice(cursor, keyIdLength));
        cursor += keyIdLength;
        var nonce = encoded.Slice(cursor, nonceLength).ToArray();
        cursor += nonceLength;
        var tag = encoded.Slice(cursor, tagLength).ToArray();
        cursor += tagLength;
        var checksum = encoded.Slice(cursor, checksumLength).ToArray();
        cursor += checksumLength;
        var payload = encoded.Slice(cursor, payloadLength).ToArray();

        return new Envelope(
            encoded[4],
            flags,
            storeId,
            compressed,
            encrypted,
            hasChecksum,
            hasKeyedIntegrity,
            keyId,
            nonce,
            tag,
            checksum,
            payload);
    }

    private sealed record Envelope(
        byte Version,
        byte Flags,
        Guid StoreId,
        bool Compressed,
        bool Encrypted,
        bool HasChecksum,
        bool HasKeyedIntegrity,
        string KeyId,
        ReadOnlyMemory<byte> Nonce,
        ReadOnlyMemory<byte> Tag,
        ReadOnlyMemory<byte> Checksum,
        ReadOnlyMemory<byte> Payload);
}
