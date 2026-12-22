using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>How the check of every record names the records that have no file.</summary>
public sealed class JsonColdStoreMissingRecordMessageTests
{
    private const string KeyStem = "record-key-kept-private-";

    [Fact]
    public async Task AMissingRecordOfASealedStoreIsNamedByItsFileAndNotByItsKey()
    {
        var directory = await NewStoreAsync();
        var file = Records(directory)[0];
        File.Delete(file);

        var message = await VerifyMessageAsync(directory);

        Assert.Contains(Path.GetFileName(file), message, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyStem, message, StringComparison.Ordinal);
        Assert.DoesNotContain(" more.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BeyondFiveMissingRecordsTheRestAreCounted()
    {
        var directory = await NewStoreAsync();
        var files = Records(directory);
        foreach (var file in files)
            File.Delete(file);

        var message = await VerifyMessageAsync(directory);

        Assert.Equal(6, files.Length);
        Assert.Equal(5, files.Count(file => message.Contains(Path.GetFileName(file), StringComparison.Ordinal)));
        Assert.Contains("and 1 more.", message, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyStem, message, StringComparison.Ordinal);
    }

    private static string[] Records(string directory) =>
        Directory.GetFiles(directory, "*.jcs", SearchOption.AllDirectories);

    private static async Task<string> VerifyMessageAsync(string directory)
    {
        await using var context = new MissingRecordContext(directory);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => context.Database.VerifyJsonColdStoreAsync());
        return exception.Message;
    }

    private static async Task<string> NewStoreAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using var context = new MissingRecordContext(directory);
        context.Notes.AddRange(Enumerable.Range(1, 6).Select(i => new MissingRecordNote { Id = KeyStem + i }));
        await context.SaveChangesAsync();
        return directory;
    }

    private sealed class MissingRecordContext(string directory) : DbContext
    {
        public DbSet<MissingRecordNote> Notes => Set<MissingRecordNote>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(
                directory,
                builder => builder
                    .UseFsyncOnWrite(false)
                    .UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(new byte[32])));
    }

    private sealed class MissingRecordNote
    {
        public string Id { get; set; } = "";
    }
}
