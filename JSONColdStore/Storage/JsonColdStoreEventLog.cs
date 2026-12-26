using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreEventLog
{
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions EventJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly bool _protectEvents;

    internal JsonColdStoreEventLog(JsonColdStoreOptions options, bool protectEvents)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protectEvents = protectEvents;
    }

    internal async Task AppendAsync(
        string eventType,
        string? entityName = null,
        string? recordId = null,
        Guid? manifestId = null,
        string? detail = null,
        CancellationToken cancellationToken = default,
        bool evenIfDisabled = false)
    {
        if (!_options.EventLog.Enabled && !evenIfDisabled)
            return;

        try
        {
            await AppendCoreAsync(
                eventType,
                entityName,
                recordId,
                manifestId,
                detail,
                cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task AppendCoreAsync(
        string eventType,
        string? entityName,
        string? recordId,
        Guid? manifestId,
        string? detail,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entry = new JsonColdStoreEventLogEntry
        {
            CreatedAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            EntityName = entityName,
            RecordIdHash = string.IsNullOrWhiteSpace(recordId)
                ? null
                : HashIdentifier(recordId),
            ManifestId = manifestId?.ToString("N"),
            Detail = detail,
        };
        var fileName = DateTimeOffset.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl";
        var line = CreateLine(entry, fileName);
        var eventsDirectory = JsonColdStoreDirectoryGuard.CreateDirectory(_options, "_events");

        var eventFile = JsonColdStorePathValidator.GetSafeChildPath(
            eventsDirectory,
            fileName);
        await using (var stream = JsonColdStoreSafeFiles.OpenOrCreate(_options.RootDirectory, eventFile, exclusive: false))
        {
            var text = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            // A new file starts with the byte order mark, as in the releases before.
            if (stream.Length == 0)
                text = [.. Encoding.UTF8.GetPreamble(), .. text];
            await stream.WriteAsync(text, cancellationToken);
        }

        PruneExpiredLogs(eventsDirectory);
    }

    /// <summary>
    /// Turns a line that was written without protection into a protected one. A line that is
    /// already protected is returned as it is, and a line that is not an event is protected whole.
    /// </summary>
    internal string ProtectExistingLine(string line, string fileName)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<JsonColdStoreEventLogLine>(line, EventJsonOptions);
            if (parsed is { Protected: true })
                return line;

            if (parsed?.Event is { } entry)
                return CreateLine(entry, fileName);
        }
        catch (JsonException)
        {
        }

        return JsonSerializer.Serialize(
            new JsonColdStoreEventLogLine
            {
                FormatVersion = FormatVersion,
                Protected = true,
                Payload = Convert.ToBase64String(
                    JsonColdStorePayloadCodec.Encode(
                        Encoding.UTF8.GetBytes(line),
                        _options,
                        JsonColdStoreFilePath.Of("_events", fileName))),
            },
            EventJsonOptions);
    }

    // A line is bound to its file, not to its number in it: that would need the file read at every append.
    private string CreateLine(JsonColdStoreEventLogEntry entry, string fileName)
    {
        if (!_protectEvents)
        {
            return JsonSerializer.Serialize(
                new JsonColdStoreEventLogLine
                {
                    FormatVersion = FormatVersion,
                    Protected = false,
                    Event = entry,
                },
                EventJsonOptions);
        }

        var eventJson = JsonSerializer.SerializeToUtf8Bytes(entry, EventJsonOptions);
        var protectedPayload = JsonColdStorePayloadCodec.Encode(
            eventJson,
            _options,
            JsonColdStoreFilePath.Of("_events", fileName));
        return JsonSerializer.Serialize(
            new JsonColdStoreEventLogLine
            {
                FormatVersion = FormatVersion,
                Protected = true,
                Payload = Convert.ToBase64String(protectedPayload),
            },
            EventJsonOptions);
    }

    private void PruneExpiredLogs(string eventsDirectory)
    {
        if (_options.EventLog.Retention < TimeSpan.Zero)
            return;

        var cutoff = DateTimeOffset.UtcNow.Subtract(_options.EventLog.Retention).UtcDateTime;
        foreach (var file in Directory.EnumerateFiles(eventsDirectory, "*.jsonl"))
        {
            try
            {
                // A link is an error here, and stays.
                if (JsonColdStoreSafeFiles.GetLastWriteTimeUtc(_options.RootDirectory, file) < cutoff)
                    JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string HashIdentifier(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

internal sealed record JsonColdStoreEventLogLine
{
    public int FormatVersion { get; init; }

    public bool Protected { get; init; }

    public JsonColdStoreEventLogEntry? Event { get; init; }

    public string? Payload { get; init; }
}

internal sealed record JsonColdStoreEventLogEntry
{
    public DateTimeOffset CreatedAt { get; init; }

    public required string EventType { get; init; }

    public string? EntityName { get; init; }

    public string? RecordIdHash { get; init; }

    public string? ManifestId { get; init; }

    public string? Detail { get; init; }
}
