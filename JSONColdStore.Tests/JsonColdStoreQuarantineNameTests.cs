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

        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        await session.Records.WriteRecordAsync("Entity", key, "{}"u8.ToArray());
        var record = Assert.Single(Directory.GetFiles(Path.Combine(root, "entities"), "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "records"));
        var damaged = "{ damaged"u8.ToArray();
        await File.WriteAllBytesAsync(record, damaged);

        var result = await session.Records.RepairAllRecordsAsync();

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
    }
}
