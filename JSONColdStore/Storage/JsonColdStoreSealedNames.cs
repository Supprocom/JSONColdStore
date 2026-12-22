using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace JSONColdStore.Storage;

/// <summary>
/// The record file names (without extension) of an encrypted store: they say nothing about the key to anyone who
/// doesn't hold the encryption key. A name is the same every time, so that a lookup finds the file, and differs
/// between entity folders and between stores. Uses nothing else of the library, so that other versions can take the
/// file as it is.
/// </summary>
/// <remarks>
/// <c>s_</c>: base64url of tag and ciphertext. The tag is the first 16 bytes of HMAC-SHA256 over the folder name,
/// the length of the id (4 bytes, big endian) and the id; the ciphertext is the id under AES-256-CTR with the tag as
/// the first counter block. <c>t_</c>, for an id too long to fit a file name that way: base64url of the whole
/// HMAC-SHA256. Such a name doesn't give the id back.
/// </remarks>
internal sealed class JsonColdStoreSealedNames
{
    /// <summary>The longest id, in UTF-8 bytes, whose name still holds it.</summary>
    internal const int MaxSealedIdBytes = 170;

    private const string SealedPrefix = "s_";
    private const string LongPrefix = "t_";
    private const int TagLength = 16;
    private const int BlockLength = 16;
    private const int KeyLength = 32;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly byte[] _macKey;
    private readonly byte[] _textKey;

    internal JsonColdStoreSealedNames(ReadOnlySpan<byte> encryptionKey, Guid storeId)
    {
        Span<byte> salt = stackalloc byte[16];
        storeId.TryWriteBytes(salt);
        _macKey = Derive(encryptionKey, salt, "JSONColdStore record file name tag"u8);
        _textKey = Derive(encryptionKey, salt, "JSONColdStore record file name text"u8);
    }

    internal static bool IsSealed(string name) => name.StartsWith(SealedPrefix, StringComparison.Ordinal);

    internal static bool IsLong(string name) => name.StartsWith(LongPrefix, StringComparison.Ordinal);

    internal string Name(string folder, string id)
    {
        var text = Encoding.UTF8.GetBytes(id);
        var mac = Mac(folder, text);
        if (text.Length > MaxSealedIdBytes)
            return LongPrefix + ToBase64Url(mac);

        var tag = mac.AsSpan(0, TagLength);
        return SealedPrefix + ToBase64Url([.. tag, .. Ctr(_textKey, tag, text)]);
    }

    /// <summary>
    /// The id an <c>s_</c> name holds. A name that isn't one of this store and folder is an
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    internal string ReadId(string folder, string name)
    {
        if (IsSealed(name) && TryFromBase64Url(name[2..]) is { Length: > TagLength } bytes)
        {
            var tag = bytes.AsSpan(0, TagLength);
            var text = Ctr(_textKey, tag, bytes.AsSpan(TagLength));
            // The name is compared as a whole, so that no second spelling of the base64 gives the same id.
            if (CryptographicOperations.FixedTimeEquals(Mac(folder, text).AsSpan(0, TagLength), tag)
                && string.Equals(name, SealedPrefix + ToBase64Url(bytes), StringComparison.Ordinal))
            {
                return StrictUtf8.GetString(text);
            }
        }

        throw new InvalidDataException(
            $"The record file name '{folder}/records/{name}' is not one of this store's: it was changed, or it was "
            + "copied from another store or folder.");
    }

    /// <summary>AES in counter mode, which .NET has only as blocks: the same call encrypts and decrypts.</summary>
    internal static byte[] Ctr(byte[] key, ReadOnlySpan<byte> firstCounter, ReadOnlySpan<byte> input)
    {
        var blocks = (input.Length + BlockLength - 1) / BlockLength;
        var counters = new byte[blocks * BlockLength];
        Span<byte> counter = stackalloc byte[BlockLength];
        firstCounter.CopyTo(counter);
        for (var block = 0; block < blocks; block++)
        {
            counter.CopyTo(counters.AsSpan(block * BlockLength));
            // The counter is one 128-bit big-endian number.
            for (var i = BlockLength - 1; i >= 0 && ++counter[i] == 0; i--)
            {
            }
        }

        using var aes = Aes.Create();
        aes.Key = key;
        var stream = aes.EncryptEcb(counters, PaddingMode.None);
        var output = new byte[input.Length];
        for (var i = 0; i < output.Length; i++)
            output[i] = (byte)(input[i] ^ stream[i]);

        return output;
    }

    private static byte[] Derive(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> purpose)
    {
        var derived = new byte[KeyLength];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, derived, salt, purpose);
        return derived;
    }

    // The length keeps folder and id apart: a folder name holds no zero byte, and the length starts with one.
    private byte[] Mac(string folder, ReadOnlySpan<byte> id)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, id.Length);
        byte[] message = [.. Encoding.UTF8.GetBytes(folder), .. length, .. id];
        return HMACSHA256.HashData(_macKey, message);
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? TryFromBase64Url(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        var bytes = new byte[base64.Length];
        return base64.Length % 4 != 1
            && Convert.TryFromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='), bytes, out var written)
                ? bytes[..written]
                : null;
    }
}
