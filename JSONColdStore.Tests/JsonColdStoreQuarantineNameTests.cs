using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

/// <summary>A damaged record with the longest key is moved to quarantine under a name that fits.</summary>
public sealed class JsonColdStoreQuarantineNameTests
{
    [Fact]
    public async Task RepairKeepsADamagedRecordWithTheLongestKeyAndItsName()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var key = new string('k', 186);

        var damaged = "{ damaged"u8.ToArray();
        string record;
        JsonColdStoreRecordRepairResult result;
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
        {
            await session.Records.WriteRecordAsync("Entity", key, "{}"u8.ToArray());
            record = Assert.Single(Directory.GetFiles(Path.Combine(root, "entities"), "*", SearchOption.AllDirectories), path => Path.GetFileName(Path.GetDirectoryName(path)) == "records");
            await File.WriteAllBytesAsync(record, damaged);

            result = await session.Records.RepairAllRecordsAsync();
        }

        Assert.Equal(1, result.QuarantinedRecords);
        Assert.False(File.Exists(record));
        var quarantine = Path.Combine(root, "_quarantine");
        var note = Assert.Single(Directory.GetFiles(quarantine, "*.name", SearchOption.AllDirectories));
        var original = Path.GetRelativePath(root, record).Replace(Path.DirectorySeparatorChar, '/');
        Assert.Equal(original, await File.ReadAllTextAsync(note));
        var kept = Assert.Single(
            Directory.GetFiles(Path.GetDirectoryName(note)!),
            path => path != note && Path.GetFileNameWithoutExtension(path) == Path.GetFileNameWithoutExtension(note));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(kept));

        // The first writer open with a key encrypts the store. The kept file is wrapped; the note stays readable.
        var key32 = JsonColdStoreEncryptionKey.FromBytes(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var encrypted = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).UseEncryptionKey(key32).Build();
        await using (await JsonColdStoreDatabaseSession.OpenAsync(encrypted))
        {
        }

        // The note now names the record as an encrypted store does, without the key.
        var folder = original[..(original.LastIndexOf('/') + 1)];
        var noted = await File.ReadAllTextAsync(note);
        Assert.StartsWith(folder + "t_", noted, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFileNameWithoutExtension(original), noted, StringComparison.Ordinal);
        Assert.True(JsonColdStorePayloadCodec.IsEncryptedEnvelope(await File.ReadAllBytesAsync(kept)));
    }
}
