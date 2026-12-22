using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Tests;

/// <summary>With RequireEncryptedStore, an index file that is not encrypted is not used.</summary>
public sealed class JsonColdStorePlainIndexTests
{
    private const string Taken = "taken@example.test";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainIndexFileIsNotUsedWhenEncryptionIsRequired(bool inTransaction)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var store = NewStore(key);
        await AddAsync(store, new Account { Id = "a", Email = Taken });
        var index = Directory.GetFiles(store.Directory, "*.json", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == "indexes");
        File.WriteAllText(index, "{\"buckets\":{}}");
        var records = RecordFiles(store);

        await using (var context = store.Context())
        {
            await using var transaction = inTransaction
                ? await context.Database.BeginTransactionAsync()
                : null;
            context.Accounts.Add(new Account { Id = "b", Email = Taken });
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await context.SaveChangesAsync();
                if (transaction is not null)
                    await transaction.CommitAsync();
            });
            Assert.Contains(Path.GetFileName(index), exception.Message);
        }

        Assert.Equal(records, RecordFiles(store));

        // A rebuild replaces the file from the records, and the unique index holds again.
        await using (var context = store.Context())
            await context.Database.RebuildJsonColdStoreIndexesAsync();
        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AddAsync(store, new Account { Id = "b", Email = Taken }));
        Assert.Contains("unique index", duplicate.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainOldLayoutIndexIsUsedOnlyWhenEncryptionIsNotRequired(bool required)
    {
        using var key = JsonColdStoreEncryptionKey.FromBytes(new byte[32]);
        var store = NewStore(required ? key : null);
        Directory.CreateDirectory(Path.Combine(store.Directory, nameof(Account)));
        File.WriteAllText(Path.Combine(store.Directory, nameof(Account), "_index_Email.json"), "{\"k\":[\"a\"]}");
        await using var context = store.Context();
        var descriptor = JsonColdStoreModelDescriptor.Create(context).FindEntity(typeof(Account));

        var lookup = await new JsonColdStoreLegacyRecordStore(Options(context))
            .LookupIndexAsync(descriptor, descriptor.Indexes.Single(), "k", "k");

        Assert.Equal(!required, lookup.UseIndex);
    }

    // ----- helpers ------------------------------------------------------------------------------

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static Store NewStore(JsonColdStoreEncryptionKey? requiredKey = null) => new(NewDirectory(), requiredKey);

    private static JsonColdStoreOptions Options(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<JsonColdStoreOptionsExtension>()!.Options;

    private static async Task AddAsync(Store store, Account account)
    {
        await using var context = store.Context();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
    }

    private static string[] RecordFiles(Store store) =>
        Directory.GetFiles(store.Directory, "*.jcs", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "records")
            .Order(StringComparer.Ordinal)
            .ToArray();

    private sealed record Store(string Directory, JsonColdStoreEncryptionKey? RequiredKey)
    {
        public SafetyContext Context() => new(Directory, RequiredKey);
    }

    private sealed class SafetyContext(string directory, JsonColdStoreEncryptionKey? requiredKey) : DbContext
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseJsonColdStoreDatabase(directory, builder =>
            {
                builder.UseFsyncOnWrite(false);
                if (requiredKey is not null)
                {
                    builder.UseEncryption(new JsonColdStoreEncryptionOptions
                    {
                        Key = requiredKey,
                        RequireEncryptedStore = true,
                    });
                }
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasIndex(account => account.Email).IsUnique();
        }
    }

    private sealed class Account
    {
        public string Id { get; set; } = "";

        public string Email { get; set; } = "";
    }
}
