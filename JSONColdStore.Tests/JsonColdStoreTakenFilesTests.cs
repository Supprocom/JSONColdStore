using System.Text;
using System.Text.Json.Nodes;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>What a repair that takes the files as they are names where an entity folder has no hashes.json.</summary>
public sealed class JsonColdStoreTakenFilesTests
{
    [Fact]
    public async Task TheRecordsOfAFolderThatNoSaveListedAreNamedAsAdded()
    {
        var directory = await NewStoreAsync();
        var records = RecordNames(Directory.GetFiles(directory, "*.jcs", SearchOption.AllDirectories));
        await RemoveFromHeadsAsync(directory, HashesKey(directory));
        File.Delete(HashesPath(directory));

        var result = await TakeFilesAsync(directory);

        Assert.Equal(3, records.Length);
        Assert.Equal(records, RecordNames(result.AddedFiles));
    }

    [Fact]
    public async Task AListedHashesFileThatIsGoneIsNamedAsMissingAndNoRecordAsAdded()
    {
        var directory = await NewStoreAsync();
        var hashes = HashesPath(directory);
        File.Delete(hashes);

        var result = await TakeFilesAsync(directory);

        Assert.Contains(hashes, result.MissingFiles);
        Assert.Empty(RecordNames(result.AddedFiles));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutReadableHeadsTheRecordsOfAFolderWithoutHashesAreNamedAsAdded(bool damaged)
    {
        var directory = await NewStoreAsync();
        var records = RecordNames(Directory.GetFiles(directory, "*.jcs", SearchOption.AllDirectories));
        var heads = Path.Combine(directory, "_heads.json");
        if (damaged)
        {
            var bytes = await File.ReadAllBytesAsync(heads);
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(heads, bytes);
        }
        else
        {
            File.Delete(heads);
        }

        File.Delete(HashesPath(directory));

        var result = await TakeFilesAsync(directory);

        Assert.Equal(records, RecordNames(result.AddedFiles));
        Assert.Contains(heads, damaged ? result.ChangedFiles : result.MissingFiles);
    }

    private static string[] RecordNames(IEnumerable<string> paths) =>
        paths.Where(path => path.EndsWith(".jcs", StringComparison.Ordinal))
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string Entity(string directory) =>
        Directory.GetDirectories(Path.Combine(directory, "entities")).Single();

    private static string HashesPath(string directory) => Path.Combine(Entity(directory), "hashes.json");

    private static string HashesKey(string directory) =>
        $"entities/{Path.GetFileName(Entity(directory))}/hashes.json";

    private static async Task RemoveFromHeadsAsync(string directory, string key)
    {
        var options = new JsonColdStoreOptionsBuilder(directory)
            .UseFsyncOnWrite(false)
            .UseEncryptionKey(Key())
            .Build();
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var path = Path.Combine(directory, "_heads.json");
        var place = JsonColdStoreFilePath.Of("_heads.json");
        var heads = JsonNode.Parse(Encoding.UTF8.GetString(
            JsonColdStorePayloadCodec.DecodeDocument(await File.ReadAllBytesAsync(path), session.Options, place)))!;

        Assert.True(heads["Files"]!.AsObject().Remove(key));
        await File.WriteAllBytesAsync(
            path,
            JsonColdStorePayloadCodec.Encode(Encoding.UTF8.GetBytes(heads.ToJsonString()), session.Options, place));
    }

    private static async Task<JsonColdStoreRepairResult> TakeFilesAsync(string directory)
    {
        await using var context = new TakenContext(directory);
        return await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
    }

    private static async Task<string> NewStoreAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using var context = new TakenContext(directory);
        context.Notes.AddRange(new TakenNote { Id = "a" }, new TakenNote { Id = "b" }, new TakenNote { Id = "c" });
        await context.SaveChangesAsync();
        return directory;
    }

    private static JsonColdStoreEncryptionKey Key() => JsonColdStoreEncryptionKey.FromBytes(new byte[32]);

    private sealed class TakenContext(string directory) : DbContext
    {
        public DbSet<TakenNote> Notes => Set<TakenNote>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(
                directory,
                builder => builder.UseFsyncOnWrite(false).UseEncryptionKey(Key()));
    }

    private sealed class TakenNote
    {
        public string Id { get; set; } = "";
    }
}
