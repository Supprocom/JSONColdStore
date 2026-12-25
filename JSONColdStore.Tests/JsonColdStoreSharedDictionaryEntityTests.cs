using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A shared-type dictionary entity can't be read back, so saving one is refused before anything is written.
public sealed class JsonColdStoreSharedDictionaryEntityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingASharedDictionaryEntityIsRefusedAndWritesNothing(bool inTransaction)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-bag-tests", Guid.NewGuid().ToString("N"));
        await using var context = new BagContext(directory);
        context.Set<Dictionary<string, object>>("Bag").Add(new Dictionary<string, object> { ["Id"] = 1, ["Name"] = "a" });
        await using var transaction = inTransaction ? await context.Database.BeginTransactionAsync() : null;

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => context.SaveChangesAsync());

        Assert.Contains("'Bag'", error.Message, StringComparison.Ordinal);
        if (transaction is not null)
            await transaction.CommitAsync();
        Assert.False(
            Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.jcs", SearchOption.AllDirectories).Any());
    }

    private sealed class BagContext(string directory) : DbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Bag", entity =>
            {
                entity.IndexerProperty<int>("Id").ValueGeneratedNever();
                entity.IndexerProperty<string>("Name");
                entity.HasKey("Id");
            });

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }
}
