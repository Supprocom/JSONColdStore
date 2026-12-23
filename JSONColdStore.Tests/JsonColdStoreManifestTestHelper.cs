using System.Text.Json;
using System.Text.Json.Nodes;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

internal static class JsonColdStoreManifestTestHelper
{
    // Turns a pending manifest into one as 0.2.0 wrote it: without the sha256 of its steps.
    internal static async Task StripSha256Async(string root, JsonColdStoreJournalEntry entry, JsonColdStoreOptions options, bool encrypted)
    {
        var path = Path.Combine(root, "_transactions", "pending", entry.JournalId.ToString("N") + ".json");
        var bytes = await File.ReadAllBytesAsync(path);
        var json = JsonColdStorePayloadCodec.IsEnvelope(bytes) ? JsonColdStorePayloadCodec.Decode(bytes, options) : bytes;
        var node = JsonNode.Parse(json)!;
        foreach (var operation in node["operations"]!.AsArray())
            operation!.AsObject().Remove("sha256");

        var stripped = JsonSerializer.SerializeToUtf8Bytes(node, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllBytesAsync(path, encrypted ? JsonColdStorePayloadCodec.Encode(stripped, options) : stripped);
    }
}
