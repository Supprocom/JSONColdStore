using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>What is taken from the note of a partly applied save.</summary>
public sealed class JsonColdStorePartialSaveNoteTests
{
    private const string Save = "0123456789abcdef0123456789abcdef";
    private const string OtherSave = "fedcba9876543210fedcba9876543210";

    [Theory]
    [InlineData("""{"done":null,"missing":[],"notApplied":[]}""")]
    [InlineData("""{"done":["a"],"missing":null,"notApplied":[]}""")]
    [InlineData("""{"done":["a"],"missing":["b"]}""")]
    public async Task ANoteWithoutOneOfItsListsIsReportedAsUnreadableAndRepairMovesTheSave(string lists)
    {
        var directory = await NewStoreAsync();
        SetAside(directory, Save);
        File.WriteAllText(Note(directory, "failed", Save), $$"""{"id":"{{Save}}",{{lists[1..]}}""");

        var message = await VerifyMessageAsync(directory);
        await RepairAsync(directory);

        Assert.Contains($"[{Save}] (its note can't be read", message, StringComparison.Ordinal);
        AssertHandled(directory, Save);
    }

    [Fact]
    public async Task TheSaveOfANoteIsTheOneItsFileNames()
    {
        var directory = await NewStoreAsync();
        SetAside(directory, Save);
        SetAside(directory, OtherSave);
        File.WriteAllText(
            Note(directory, "failed", Save),
            $$"""{"id":"{{OtherSave}}","done":["a"],"missing":["b"],"notApplied":[]}""");

        var message = await VerifyMessageAsync(directory);
        await RepairAsync(directory);

        Assert.Contains($"[{Save}] done: a; missing: b", message, StringComparison.Ordinal);
        Assert.DoesNotContain(OtherSave, message, StringComparison.Ordinal);
        AssertHandled(directory, Save);
        Assert.True(File.Exists(Path.Combine(Transactions(directory, "failed"), OtherSave + ".json")));
        Assert.True(Directory.Exists(Path.Combine(Transactions(directory, "failed"), OtherSave)));
    }

    private static string Transactions(string directory, string folder) =>
        Path.Combine(directory, "_transactions", folder);

    private static string Note(string directory, string folder, string save) =>
        Path.Combine(Transactions(directory, folder), save + ".note");

    // The manifest and the staged files of a save, as they lie in failed/.
    private static void SetAside(string directory, string save)
    {
        var failed = Transactions(directory, "failed");
        Directory.CreateDirectory(Path.Combine(failed, save));
        File.WriteAllText(Path.Combine(failed, save, "staged"), "x");
        File.WriteAllText(Path.Combine(failed, save + ".json"), "{}");
    }

    private static void AssertHandled(string directory, string save)
    {
        var handled = Transactions(directory, "handled");
        Assert.True(File.Exists(Note(directory, "handled", save)));
        Assert.True(File.Exists(Path.Combine(handled, save + ".json")));
        Assert.True(Directory.Exists(Path.Combine(handled, save)));
        Assert.False(File.Exists(Note(directory, "failed", save)));
    }

    private static async Task<string> VerifyMessageAsync(string directory)
    {
        await using var context = new PartialSaveContext(directory);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => context.Database.VerifyJsonColdStoreAsync());
        return exception.Message;
    }

    private static async Task RepairAsync(string directory)
    {
        await using var context = new PartialSaveContext(directory);
        _ = await context.Database.RepairJsonColdStoreAsync();
    }

    private static async Task<string> NewStoreAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using var context = new PartialSaveContext(directory);
        context.Notes.Add(new PartialSaveRecord { Id = "a" });
        await context.SaveChangesAsync();
        return directory;
    }

    private sealed class PartialSaveContext(string directory) : DbContext
    {
        public DbSet<PartialSaveRecord> Notes => Set<PartialSaveRecord>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder => builder.UseFsyncOnWrite(false));
    }

    private sealed class PartialSaveRecord
    {
        public string Id { get; set; } = "";
    }
}
