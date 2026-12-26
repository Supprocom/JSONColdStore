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
        var json = JsonColdStorePayloadCodec.IsEnvelope(bytes) ? JsonColdStorePayloadCodec.Decode(bytes, options, JsonColdStoreFilePath.In(root, path)) : bytes;
        // A manifest of a store whose files are bound is written back bound, or recovery refuses it for that.
        if (JsonColdStorePayloadCodec.BoundStoreId(bytes) is { } storeId)
            options = options with { Files = new JsonColdStoreFileBinding { StoreId = storeId, Format = JsonColdStoreFileBinding.BoundFormat } };
        var node = JsonNode.Parse(json)!;
        foreach (var operation in node["operations"]!.AsArray())
            operation!.AsObject().Remove("sha256");

        var stripped = JsonSerializer.SerializeToUtf8Bytes(node, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllBytesAsync(path, encrypted ? JsonColdStorePayloadCodec.Encode(stripped, options, JsonColdStoreFilePath.In(root, path)) : stripped);
    }
}
