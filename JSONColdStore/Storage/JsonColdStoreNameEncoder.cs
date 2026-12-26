using System.Text;

namespace JSONColdStore.Storage;

internal static class JsonColdStoreNameEncoder
{
    private const int MaxReadableLength = 100;

    // The longest file name the file systems take: NAME_MAX on Linux and macOS, one path component on Windows.
    internal const int MaxFileNameLength = 255;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    internal static int GetRecordFileNameLength(string recordId) => EncodeRecordName(recordId).Length + ".jcs".Length;

    // A record id made of a key's exact form starts with this; the rest of it is the file name. "x_" holds the
    // exact form, "h_" its hash where the form does not fit a file name (the record holds the key).
    internal const char ExactIdMarker = '\u001E';

    private const string Base32 = "abcdefghijklmnopqrstuvwxyz234567";

    internal static string CreateExactId(string exactText)
    {
        var bytes = StrictUtf8.GetBytes(exactText);
        var stem = "x_" + ToBase32(bytes);
        if (stem.Length + ".jcs".Length > MaxFileNameLength)
            stem = "h_" + ToBase32(System.Security.Cryptography.SHA256.HashData(bytes));

        return ExactIdMarker + stem;
    }

    internal static bool IsExactId(string recordId) =>
        recordId.Length > 3 && recordId[0] == ExactIdMarker && IsExactStem(recordId.AsSpan(1));

    private static bool IsExactStem(ReadOnlySpan<char> stem) =>
        stem.Length > 2
        && (stem.StartsWith("x_") || stem.StartsWith("h_"))
        && stem[2..].IndexOfAnyExcept(Base32.AsSpan()) < 0;

    /// <summary>The exact text of a key from its record id; a name made of a hash doesn't hold it.</summary>
    internal static bool TryDecodeExactText(string recordId, out string text)
    {
        text = "";
        if (!IsExactId(recordId) || recordId[1] != 'x')
            return false;

        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var character in recordId.AsSpan(3))
        {
            buffer = ((buffer << 5) | Base32.IndexOf(character, StringComparison.Ordinal)) & 0xFFF;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
            }
        }

        text = System.Text.Encoding.UTF8.GetString([.. bytes]);
        return true;
    }

    // Lowercase letters and digits only, so that two such names never differ in case alone.
    private static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = ((buffer << 8) | value) & 0xFFF;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Base32[(buffer >> bits) & 31]);
            }
        }

        if (bits > 0)
            text.Append(Base32[(buffer << (5 - bits)) & 31]);

        return text.ToString();
    }

    /// <summary>Whether every part of a path can be the name of a file or folder.</summary>
    internal static bool FitsFileNames(IEnumerable<string> pathSegments) =>
        pathSegments.All(segment => Encoding.UTF8.GetByteCount(segment) <= MaxFileNameLength);

    internal static string EncodePathSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A path segment value is required.", nameof(value));

        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return "n_" + encoded;
    }

    /// <summary>
    /// Whether a record id can be used as its own file name. Readable names are 1-100 characters
    /// of lowercase letters, digits and '-', and are not Windows device names. Encoded names always
    /// contain '_' (the "n_" prefix), which a readable name never does, so the two cannot collide.
    /// Uppercase ids are encoded so ids differing only in case stay distinct on case-insensitive
    /// file systems; GUID ids are lowercase because they are formatted with Convert.ToString.
    /// Composite ids contain U+001F and are therefore always encoded.
    /// </summary>
    internal static bool IsReadableRecordName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxReadableLength)
            return false;

        foreach (var character in value)
        {
            if (!(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                return false;
        }

        return !IsReservedDeviceName(value);
    }

    /// <summary>Returns the readable file name for a record id, or null when it must be encoded.</summary>
    internal static string? TryGetReadableRecordName(string recordId) =>
        IsReadableRecordName(recordId) ? recordId : null;

    internal static string EncodeRecordName(string recordId) =>
        IsExactId(recordId) ? recordId[1..] : TryGetReadableRecordName(recordId) ?? EncodePathSegment(recordId);

    /// <summary>Recovers a record id from a file name stem in either form.</summary>
    internal static string DecodeRecordName(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
            throw new InvalidDataException("A record file name is required.");

        if (IsExactStem(stem))
            return ExactIdMarker + stem;

        if (stem.Contains('_'))
            return DecodePathSegment(stem);

        foreach (var character in stem)
        {
            if (!(character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                throw new InvalidDataException("The record file name contains unsupported characters.");
        }

        return stem;
    }

    internal static bool IsReservedDeviceName(string value)
    {
        if (value.Length == 3)
        {
            return value.Equals("con", StringComparison.OrdinalIgnoreCase)
                || value.Equals("prn", StringComparison.OrdinalIgnoreCase)
                || value.Equals("aux", StringComparison.OrdinalIgnoreCase)
                || value.Equals("nul", StringComparison.OrdinalIgnoreCase);
        }

        return value.Length == 4
            && value[3] is >= '0' and <= '9'
            && (value.StartsWith("com", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("lpt", StringComparison.OrdinalIgnoreCase));
    }

    internal static string DecodePathSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("An encoded path segment is required.");
        if (!value.StartsWith("n_", StringComparison.Ordinal))
            throw new InvalidDataException("The encoded path segment prefix is invalid.");

        var encoded = value[2..]
            .Replace('-', '+')
            .Replace('_', '/');
        var padding = encoded.Length % 4;
        if (padding == 1)
            throw new InvalidDataException("The encoded path segment length is invalid.");
        if (padding > 0)
            encoded = encoded.PadRight(encoded.Length + 4 - padding, '=');

        try
        {
            return StrictUtf8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("The encoded path segment is invalid.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The encoded path segment is not valid UTF-8.", ex);
        }
    }
}
