using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace JSONColdStore.Storage;

/// <summary>
/// Reads and writes records stored as plain JSON text. Writing produces indented UTF-8
/// with "\n" line endings. Reading accepts what a text editor may have produced: a UTF-8
/// or UTF-16 byte order mark, tabs, CRLF, comments and trailing commas.
/// </summary>
internal static class JsonColdStorePlainRecord
{
    private const int MessageDetailLimit = 120;

    /// <summary>Parser settings used wherever plain record text is parsed.</summary>
    internal static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false,
    };

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Re-emits compact JSON as indented UTF-8 text with "\n" line endings.</summary>
    internal static byte[] Format(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var buffer = new ArrayBufferWriter<byte>(json.Length * 2);
        var writerOptions = new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using (var writer = new Utf8JsonWriter(buffer, writerOptions))
            document.WriteTo(writer);

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Returns the file content as UTF-8 text without a byte order mark. A file in another encoding is refused:
    /// read anyway, its letters outside ASCII would come back wrong without an error.
    /// </summary>
    internal static byte[] ToUtf8Text(byte[] bytes, string filePath)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return FromUtf16(bytes, bigEndian: false, filePath);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return FromUtf16(bytes, bigEndian: true, filePath);

        var text = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes[3..]
            : bytes;
        return Utf8.IsValid(text) ? text : throw WrongEncoding(filePath);
    }

    private static byte[] FromUtf16(byte[] bytes, bool bigEndian, string filePath)
    {
        try
        {
            var strict = new UnicodeEncoding(bigEndian, byteOrderMark: false, throwOnInvalidBytes: true);
            return Encoding.UTF8.GetBytes(strict.GetString(bytes, 2, bytes.Length - 2));
        }
        catch (DecoderFallbackException)
        {
            throw WrongEncoding(filePath);
        }
    }

    private static InvalidDataException WrongEncoding(string filePath) =>
        new($"Record file '{filePath}' isn't saved as UTF-8 (or UTF-16), so it was not read. "
            + "Save it as UTF-8. In Notepad: Save as, Encoding: UTF-8.");

    /// <summary>
    /// Checks the syntax of a plain record file and returns its UTF-8 text. Throws
    /// <see cref="InvalidDataException"/> naming the file, line and column for malformed
    /// JSON, a non-object root, or duplicate property names.
    /// </summary>
    internal static byte[] Read(byte[] fileBytes, string filePath)
    {
        var text = ToUtf8Text(fileBytes, filePath);
        try
        {
            Validate(text, filePath);
        }
        catch (JsonException ex)
        {
            throw SyntaxError(filePath, ex);
        }

        return text;
    }

    internal static InvalidDataException SyntaxError(string filePath, JsonException exception)
    {
        var line = (exception.LineNumber ?? 0) + 1;
        var column = (exception.BytePositionInLine ?? 0) + 1;
        return new InvalidDataException(
            $"Record file '{filePath}', line {line}, column {column}: invalid JSON. {Describe(exception)}",
            exception);
    }

    internal static InvalidDataException Error(
        string filePath,
        (int Line, int Column) position,
        string message) =>
        new($"Record file '{filePath}', line {position.Line}, column {position.Column}: {message}");

    /// <summary>
    /// Maps each top-level property name (case-insensitive) to its 1-based position in the
    /// text. The empty name maps to the start of the root value.
    /// </summary>
    internal static Dictionary<string, (int Line, int Column)> GetPropertyPositions(byte[] text)
    {
        var positions = new Dictionary<string, (int Line, int Column)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var reader = new Utf8JsonReader(text, ReaderOptions);
            while (reader.Read())
            {
                if (reader.CurrentDepth == 0 && !positions.ContainsKey(string.Empty))
                    positions[string.Empty] = GetPosition(text, reader.TokenStartIndex);

                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                {
                    var name = reader.GetString() ?? string.Empty;
                    positions.TryAdd(name, GetPosition(text, reader.TokenStartIndex));
                }
            }
        }
        catch (JsonException)
        {
            // The text was already validated on read; a partial map is still useful.
        }

        return positions;
    }

    internal static (int Line, int Column) GetPosition(ReadOnlySpan<byte> text, long offset)
    {
        var end = (int)Math.Min(offset, text.Length);
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < end; i++)
        {
            if (text[i] == (byte)'\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return (line, end - lineStart + 1);
    }

    /// <summary>The parser's message without its zero-based path and position suffix.</summary>
    internal static string Describe(JsonException exception)
    {
        var message = exception.Message;
        foreach (var marker in new[] { " Path:", " LineNumber:" })
        {
            var index = message.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0)
                message = message[..index];
        }

        return message.Length > MessageDetailLimit ? message[..MessageDetailLimit] : message;
    }

    /// <summary>
    /// One pass over the tokens: checks syntax, requires an object root and rejects
    /// duplicate property names. Names that differ only in case are rejected at the top
    /// level because entity properties are matched case-insensitively.
    /// </summary>
    private static void Validate(byte[] text, string filePath)
    {
        var reader = new Utf8JsonReader(text, ReaderOptions);
        var scopes = new Stack<HashSet<string>?>();
        var sawRoot = false;
        while (reader.Read())
        {
            if (!sawRoot)
            {
                sawRoot = true;
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw Error(
                        filePath,
                        GetPosition(text, reader.TokenStartIndex),
                        "the record must be a JSON object.");
                }
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    scopes.Push(new HashSet<string>(
                        scopes.Count == 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
                    break;
                case JsonTokenType.StartArray:
                    scopes.Push(null);
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    scopes.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var name = reader.GetString() ?? string.Empty;
                    if (!scopes.Peek()!.Add(name))
                    {
                        throw Error(
                            filePath,
                            GetPosition(text, reader.TokenStartIndex),
                            $"duplicate property '{name}' (property names must be unique and are matched ignoring case).");
                    }

                    break;
            }
        }

        if (!sawRoot)
            throw Error(filePath, (1, 1), "the file contains no JSON.");
    }
}
