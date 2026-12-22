using System.Text;
using System.Text.Json;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Tests;

/// <summary>What a save and an opening refuse, and what they read back.</summary>
public sealed class JsonColdStoreStorageSafetyTests
{
    private const string Taken = "taken@example.test";

    // ----- Add with a stored key ----------------------------------------------------------------

    [Fact]
    public async Task AddWithAStoredKeyIsRefused()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });

        await using var context = store.Context();
        context.Accounts.Add(new Account { Id = "a", Email = "second" });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(["a:first"], await ReadAccountsAsync(store));
    }

    [Fact]
    public async Task AddWithAStoredKeyIsRefusedAtCommit()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });

        await using var context = store.Context();
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.Accounts.Add(new Account { Id = "a", Email = "second" });
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<DbUpdateException>(() => transaction.CommitAsync());
        Assert.Equal(["a:first"], await ReadAccountsAsync(store));
    }

    [Fact]
    public async Task TwoAddsThatNameOneRecordInOneSaveAreRefused()
    {
        var store = NewStore();
        await using var context = store.Context();
        // Two keys to EF, one record to the store: the parts of a composite key are joined by U+001F.
        context.Pairs.Add(new Pair { A = "x\u001Fy", B = "z" });
        context.Pairs.Add(new Pair { A = "x", B = "y\u001Fz" });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Empty(RecordFiles(store));
    }

    [Fact]
    public async Task TwoAddsThatNameOneRecordInATransactionAreRefusedAtCommit()
    {
        var store = NewStore();
        await using var context = store.Context();
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.Pairs.Add(new Pair { A = "x\u001Fy", B = "z" });
        context.Pairs.Add(new Pair { A = "x", B = "y\u001Fz" });
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<DbUpdateException>(() => transaction.CommitAsync());
        Assert.Empty(RecordFiles(store));
    }

    // ----- keys too long for a file name --------------------------------------------------------

    [Theory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("remove")]
    [InlineData("transaction")]
    public async Task AKeyTooLongForAFileNameIsRefusedBeforeAnythingIsWritten(string how)
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var before = Snapshot(store);
        var longKey = new string('k', 187);

        await using (var context = store.Context())
        {
            await using var transaction = how == "transaction"
                ? await context.Database.BeginTransactionAsync()
                : null;
            context.Accounts.Add(new Account { Id = "b", Email = "saved with it" });
            var account = new Account { Id = longKey, Email = "long" };
            if (how == "update")
                context.Accounts.Update(account);
            else if (how == "remove")
                context.Accounts.Remove(account);
            else
                context.Accounts.Add(account);

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        Assert.Equal(before, Snapshot(store));
        await AddAsync(store, new Account { Id = "c", Email = "after" });
        Assert.Equal(["a:first", "c:after"], await ReadAccountsAsync(store));
    }

    [Fact]
    public async Task TheLongestKeyThatFitsIsSaved()
    {
        var store = NewStore();
        var key = new string('k', 186);

        await AddAsync(store, new Account { Id = key, Email = "long" });

        Assert.Equal([key + ":long"], await ReadAccountsAsync(store));
    }

    [Fact]
    public async Task APendingSaveWithANameTooLongIsSetAside()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        // What a save with a long key leaves behind: its staged payload and a manifest that can't be applied.
        var target = Path.GetRelativePath(store.Directory, RecordFiles(store).Single()).Split(Path.DirectorySeparatorChar);
        target[^1] = "n_" + new string('a', 260) + ".jcs";
        var payload = Encoding.UTF8.GetBytes("{}");
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(target, payload.Length);
        await JsonColdStoreAtomicFileWriter.WriteAsync(store.Directory, manifest.StagedPathSegments!, payload, fsync: false);
        await WritePendingAsync(store, manifest);

        await AddAsync(store, new Account { Id = "b", Email = "after" });

        Assert.Equal(["a:first", "b:after"], await ReadAccountsAsync(store));
        Assert.Empty(Files(store, "_transactions/pending"));
        Assert.Equal(
            [manifest.ManifestId.ToString("N") + ".jcs", manifest.ManifestId.ToString("N") + ".json"],
            Files(store, "_transactions/failed").Select(path => Path.GetFileName(path)));
        Assert.Contains("name-too-long", string.Concat(Files(store, "_events").Select(path => File.ReadAllText(path))));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"targetPathSegments\":[]}")]
    [InlineData("{\"targetPathSegments\":[null]}")]
    [InlineData("{\"targetPathSegments\":[\"..\",\"x.jcs\"]}")]
    [InlineData("{\"targetPathSegments\":[\"entities/x\"]}")]
    [InlineData("{\"targetPathSegments\":[\"a\"],\"stagedPathSegments\":[]}")]
    public async Task ADamagedPendingSaveIsSetAsideWithItsPayload(string json)
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var id = Guid.NewGuid();
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            store.Directory,
            JsonColdStoreRecordStore.GetStagedWritePathSegments(id),
            "{}"u8.ToArray(),
            fsync: false);
        await JsonColdStoreAtomicFileWriter.WriteAsync(
            store.Directory,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(id),
            Encoding.UTF8.GetBytes(json),
            fsync: false);

        await AddAsync(store, new Account { Id = "b", Email = "after" });

        Assert.Equal(["a:first", "b:after"], await ReadAccountsAsync(store));
        Assert.Empty(Files(store, "_transactions/pending"));
        Assert.Equal(
            [id.ToString("N") + ".jcs", id.ToString("N") + ".json"],
            Files(store, "_transactions/failed").Select(path => Path.GetFileName(path)));
        Assert.Contains("damaged", string.Concat(Files(store, "_events").Select(path => File.ReadAllText(path))));
    }

    [Fact]
    public async Task APendingSaveThatCannotBeReadJustNowStaysPending()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var manifest = JsonColdStoreWriteManifest.CreateDelete(
            Path.GetRelativePath(store.Directory, RecordFiles(store).Single()).Split(Path.DirectorySeparatorChar));
        await WritePendingAsync(store, manifest);
        var pending = Files(store, "_transactions/pending").Single();

        using (new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(
                () => AddAsync(store, new Account { Id = "b", Email = "second" }));
        }

        Assert.True(File.Exists(pending));
        Assert.Empty(Files(store, "_transactions/failed"));
        await AddAsync(store, new Account { Id = "b", Email = "second" });
        Assert.Equal(["b:second"], await ReadAccountsAsync(store));
    }

    // ----- links ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("linked/keep.txt")]
    [InlineData("linked/inner/keep.txt")]
    public async Task APendingDeleteThroughALinkedFolderDeletesNothing(string target)
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var outside = NewDirectory();
        var file = Path.Combine([outside, .. target.Split('/')[1..]]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "outside");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(store.Directory, "linked"),
            outside,
            nameof(APendingDeleteThroughALinkedFolderDeletesNothing));
        await WritePendingAsync(store, JsonColdStoreWriteManifest.CreateDelete(target.Split('/')));

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => AddAsync(store, new Account { Id = "b", Email = "second" }));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task APendingWriteWithAStagedPathThroughALinkDeletesNothing()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var outside = NewDirectory();
        var file = Path.Combine(outside, "keep.jcs");
        File.WriteAllText(file, "outside");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(store.Directory, "linked"),
            outside,
            nameof(APendingWriteWithAStagedPathThroughALinkDeletesNothing));
        // With the target in place, recovery removes the staged file the manifest names.
        var target = Path.GetRelativePath(store.Directory, RecordFiles(store).Single()).Split(Path.DirectorySeparatorChar);
        var manifest = JsonColdStoreWriteManifest.CreateStagedWrite(target, 1) with
        {
            StagedPathSegments = ["linked", "keep.jcs"],
        };
        await WritePendingAsync(store, manifest);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(
            () => AddAsync(store, new Account { Id = "b", Email = "second" }));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ADeleteDoesNotGoThroughALinkedRecordsFolder()
    {
        var store = NewStore();
        await AddAsync(store, new Account { Id = "a", Email = "first" });
        var record = RecordFiles(store).Single();
        var records = Path.GetDirectoryName(record)!;
        var outside = Path.Combine(NewDirectory(), "records");
        Directory.Move(records, outside);
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            records,
            outside,
            nameof(ADeleteDoesNotGoThroughALinkedRecordsFolder));

        await using var context = store.Context();
        var account = new Account { Id = "a", Email = "first" };
        context.Accounts.Attach(account);
        context.Accounts.Remove(account);

        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => context.SaveChangesAsync());
        Assert.True(File.Exists(Path.Combine(outside, Path.GetFileName(record))));
    }

    // ----- plain index files where encryption is required ---------------------------------------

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
        var descriptor = JsonColdStoreModelDescriptor.Create(context.Model).FindEntity(typeof(Account));

        var lookup = await new JsonColdStoreLegacyRecordStore(Options(context))
            .LookupIndexAsync(descriptor, descriptor.Indexes.Single(), "k", "k");

        Assert.Equal(!required, lookup.UseIndex);
    }

    // ----- a DateTime of Kind Local at the ends of the range ------------------------------------

    [Fact]
    public async Task ATableWithALocalDateAtTheEndOfTheRangeIsRead()
    {
        var store = NewStore();
        await using var context = store.Context();
        context.Appointments.Add(new Appointment { Id = 1, At = new DateTime(2026, 12, 22) });
        context.Appointments.Add(new Appointment { Id = 2, At = new DateTime(2026, 12, 22) });
        await context.SaveChangesAsync();
        var entity = JsonColdStoreModelDescriptor.Create(context.Model).FindEntity(typeof(Appointment)).EntityName;
        // The text System.Text.Json writes for such a value in a zone east and in a zone west of UTC.
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(Options(context)))
        {
            await session.Records.WriteRecordAsync(
                entity, "1", Encoding.UTF8.GetBytes("{\"Id\":1,\"At\":\"0001-01-01T00:00:00+01:00\"}"));
            await session.Records.WriteRecordAsync(
                entity, "2", Encoding.UTF8.GetBytes("{\"Id\":2,\"At\":\"9999-12-31T23:59:59.9999999-05:00\"}"));
        }

        await using var reader = store.Context();
        var all = await reader.Database.ScanJsonColdStoreAsync<Appointment>();

        Assert.Equal(
            [(DateTime.MinValue.Ticks, DateTimeKind.Local), (DateTime.MaxValue.Ticks, DateTimeKind.Local)],
            all.OrderBy(item => item.Id).Select(item => (item.At.Ticks, item.At.Kind)));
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

    private static async Task<string[]> ReadAccountsAsync(Store store)
    {
        await using var context = store.Context();
        var accounts = await context.Database.ScanJsonColdStoreAsync<Account>();
        return accounts.Select(account => account.Id + ":" + account.Email).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] Files(Store store, string folder)
    {
        var path = Path.Combine(store.Directory, folder);
        return Directory.Exists(path) ? Directory.GetFiles(path).Order(StringComparer.Ordinal).ToArray() : [];
    }

    private static string[] RecordFiles(Store store) =>
        Directory.GetFiles(store.Directory, "*.jcs", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "records")
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>Every file of the store's records, indexes and journal, with its content.</summary>
    private static string[] Snapshot(Store store) =>
        new[] { "entities", "_transactions" }
            .Select(folder => Path.Combine(store.Directory, folder))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal)
            .Select(path => path + " " + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private static Task WritePendingAsync(Store store, JsonColdStoreWriteManifest manifest) =>
        JsonColdStoreAtomicFileWriter.WriteAsync(
            store.Directory,
            JsonColdStoreRecordStore.GetPendingManifestPathSegments(manifest.ManifestId),
            JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            fsync: false);

    private sealed record Store(string Directory, JsonColdStoreEncryptionKey? RequiredKey)
    {
        public SafetyContext Context() => new(Directory, RequiredKey);
    }

    private sealed class SafetyContext(string directory, JsonColdStoreEncryptionKey? requiredKey) : DbContext
    {
        public DbSet<Account> Accounts => Set<Account>();

        public DbSet<Pair> Pairs => Set<Pair>();

        public DbSet<Appointment> Appointments => Set<Appointment>();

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
            modelBuilder.Entity<Pair>().HasKey(pair => new { pair.A, pair.B });
            modelBuilder.Entity<Appointment>().Property(appointment => appointment.Id).ValueGeneratedNever();
        }
    }

    private sealed class Account
    {
        public string Id { get; set; } = "";

        public string Email { get; set; } = "";
    }

    private sealed class Pair
    {
        public string A { get; set; } = "";

        public string B { get; set; } = "";
    }

    private sealed class Appointment
    {
        public int Id { get; set; }

        public DateTime At { get; set; }
    }
}
