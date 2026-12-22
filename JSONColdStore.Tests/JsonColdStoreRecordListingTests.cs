using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreRecordListingTests
{
    private const string Entity = "Consumer.Event";

    [Fact]
    public async Task WithoutATransactionTheStoredRecordsAreListedOncePerRecord()
    {
        var (root, store) = await NewStoreAsync("1", "2");
        CopyUnderItsOtherNames(root, "1");

        Assert.Equal(new[] { "1", "2" }, Ids(store));
    }

    [Fact]
    public async Task ARecordWrittenInATransactionIsListedAndReadFromTheBatch()
    {
        var (_, store) = await NewStoreAsync("1");
        var batch = new JsonColdStoreJournalBatch();
        store.StageRecordWrite(batch, Entity, "1", Json("changed"));
        store.StageRecordWrite(batch, Entity, "2", Json("added"));
        store.Overlay = batch;

        Assert.Equal(new[] { "1", "2" }, Ids(store));
        Assert.Contains("changed", await ReadAsync(store, "1"));
        Assert.Contains("added", await ReadAsync(store, "2"));
    }

    [Fact]
    public async Task ARecordDeletedInATransactionIsNeitherListedNorRead()
    {
        var (root, store) = await NewStoreAsync("1", "2");
        CopyUnderItsOtherNames(root, "1");
        var batch = new JsonColdStoreJournalBatch();
        store.StageRecordDelete(batch, Entity, "1");
        store.Overlay = batch;

        Assert.Equal(new[] { "2" }, Ids(store));
        await Assert.ThrowsAsync<FileNotFoundException>(() => ReadAsync(store, "1"));
    }

    [Fact]
    public async Task WritesAndDeletesOfATransactionCountTogether()
    {
        var (_, store) = await NewStoreAsync("1", "2");
        var batch = new JsonColdStoreJournalBatch();
        store.StageRecordWrite(batch, Entity, "3", Json("added"));
        store.StageRecordDelete(batch, Entity, "3");
        store.StageRecordDelete(batch, Entity, "2");
        store.StageRecordWrite(batch, Entity, "2", Json("back"));
        store.StageRecordDelete(batch, Entity, "1");
        store.StageRecordWrite(batch, Entity, "4", Json("added"));
        store.Overlay = batch;

        Assert.Equal(new[] { "2", "4" }, Ids(store));
        Assert.Contains("back", await ReadAsync(store, "2"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => ReadAsync(store, "1"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => ReadAsync(store, "3"));

        store.Overlay = null;
        Assert.Equal(new[] { "1", "2" }, Ids(store));
        Assert.Contains("stored", await ReadAsync(store, "2"));
    }

    private static async Task<(string Root, JsonColdStoreRecordStore Store)> NewStoreAsync(params string[] ids)
    {
        var root = Path.Combine(Path.GetTempPath(), "jcs-listing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new JsonColdStoreRecordStore(new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build());
        foreach (var id in ids)
            await store.WriteRecordAsync(Entity, id, Json("stored"));

        return (root, store);
    }

    // The same record under its other extension and its encoded name, as an older writer can leave it.
    private static void CopyUnderItsOtherNames(string root, string id)
    {
        var file = Path.Combine([root, .. JsonColdStoreRecordStore.GetRecordPathSegments(Entity, id, envelope: false)]);
        var directory = Path.GetDirectoryName(file)!;
        File.Copy(file, Path.ChangeExtension(file, ".jcs"));
        var encoded = Path.Combine(directory, JsonColdStoreNameEncoder.EncodePathSegment(id) + ".json");
        if (!File.Exists(encoded))
            File.Copy(file, encoded);
    }

    private static string[] Ids(JsonColdStoreRecordStore store) =>
        store.ListRecordIds(Entity).Order(StringComparer.Ordinal).ToArray();

    private static async Task<string> ReadAsync(JsonColdStoreRecordStore store, string id) =>
        System.Text.Encoding.UTF8.GetString((await store.ReadNamedRecordAsync(Entity, id)).Payload);

    private static byte[] Json(string value) =>
        System.Text.Encoding.UTF8.GetBytes($$"""{"value":"{{value}}"}""");
}
