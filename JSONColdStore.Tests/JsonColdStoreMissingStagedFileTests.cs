using System.Security.Cryptography;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using static JSONColdStore.Tests.JsonColdStoreManifestTestHelper;

namespace JSONColdStore.Tests;

/// <summary>
/// A save that counted lives in <c>_transactions/pending/</c> until every step is applied. If the content of a step is gone
/// (its staged file is missing, cut or damaged) and its target does not hold what the save meant to write, the save can't be
/// finished. A step whose staged file is missing counted as done before, so an UPDATE was lost in silence, and recovery had
/// already applied the earlier steps. Now recovery looks at the whole manifest first: with the content of a step gone nothing
/// more is applied, the manifest is set aside with its staged files, and the one exception names what is done, missing and
/// not applied. Plain and encrypted.
/// </summary>
public sealed class JsonColdStoreMissingStagedFileTests
{
    public static IEnumerable<object[]> Modes() => [[false], [true]];

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ASaveWithAnAddAnUpdateAndADeleteIsFinishedWhenEveryStagedFileIsThere(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        await StageAsync(root, options, encrypted);

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        AssertAllNew(root, encrypted);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ARecordThatIsAddedLeavesTheStoreAsItWasWhenItsStagedFileIsMissing(bool encrypted) =>
        await AssertAllOldAfterDeleting(encrypted, step: 0);

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ARecordThatIsUpdatedLeavesTheStoreAsItWasWhenItsStagedFileIsMissing(bool encrypted) =>
        await AssertAllOldAfterDeleting(encrypted, step: 1);

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task TheHashesFileLeavesTheStoreAsItWasWhenItsStagedFileIsMissing(bool encrypted) =>
        await AssertAllOldAfterDeleting(encrypted, step: 2);

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AnIndexFileLeavesTheStoreAsItWasWhenItsStagedFileIsMissing(bool encrypted) =>
        await AssertAllOldAfterDeleting(encrypted, step: 3);

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ACutStagedFileLeavesTheStoreAsItWasAndIsNamed(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        var staged = StagedFile(root, entry, step: 1);
        var bytes = await File.ReadAllBytesAsync(staged);
        await File.WriteAllBytesAsync(staged, bytes[..(bytes.Length / 2)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("cut or damaged", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing of this save is in place", error.Message, StringComparison.Ordinal);
        AssertAllOld(root, encrypted);
        AssertSetAside(root, entry);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ADamagedStagedFileLeavesTheStoreAsItWasAndIsNamed(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        var staged = StagedFile(root, entry, step: 0);
        var bytes = await File.ReadAllBytesAsync(staged);
        bytes[^2] ^= 0x55;
        await File.WriteAllBytesAsync(staged, bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("cut or damaged", error.Message, StringComparison.Ordinal);
        AssertAllOld(root, encrypted);
        AssertSetAside(root, entry);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AMissingStagedFileWhoseTargetAlreadyHoldsTheContentIsDoneWithoutAnError(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);

        // Steps 0 and 1 were applied by an earlier attempt: their staged files are moved.
        ApplyStep(root, entry, 0);
        ApplyStep(root, entry, 1);
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        AssertAllNew(root, encrypted);
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "failed")));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AManifestWithoutSha256AsWrittenBy020ReplaysAsBeforeAndAMissingStagedFileWithATargetCounts(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        await StripSha256Async(root, entry, options, encrypted);
        ApplyStep(root, entry, 0);

        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        AssertAllNew(root, encrypted);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A020ManifestWhoseLaterStagedFileIsGoneWhileAnEarlierOneIsStillThereIsIncomplete(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        await StripSha256Async(root, entry, options, encrypted);
        File.Delete(StagedFile(root, entry, step: 1));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("an earlier step's is still there", error.Message, StringComparison.Ordinal);
        AssertAllOld(root, encrypted);
        AssertSetAside(root, entry);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A020ManifestWhoseStagedFolderIsGoneAndNothingWasAppliedIsIncompleteBecauseItsRecordsAreNotWhatTheHashesSay(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        await StripSha256Async(root, entry, options, encrypted);
        Directory.Delete(Path.Combine(root, "_transactions", "staged", entry.JournalId.ToString("N")), recursive: true);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("isn't what the save's hashes.json says", error.Message, StringComparison.Ordinal);
        AssertAllOld(root, encrypted);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A020ManifestWhoseStagedFolderIsGoneAfterEveryStepWasAppliedIsFinishedNotSetAside(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        await StripSha256Async(root, entry, options, encrypted);
        var publishes = entry.Manifest.Operations.Count(operation => operation.Action == JsonColdStoreJournal.PublishAction);
        for (var step = 0; step < publishes; step++)
            ApplyStep(root, entry, step);

        // A copy of the store by a tool that leaves out empty folders: the manifest is there, the staged folder isn't.
        Directory.Delete(Path.Combine(root, "_transactions", "staged", entry.JournalId.ToString("N")), recursive: true);
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);

        AssertAllNew(root, encrypted);
        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "failed")));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A020ManifestWhoseLeadingRecordStepsAreInPlaceIsFinishedAndOneWhoseRecordIsNotWhatTheHashesSayIsIncomplete(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        await StripSha256Async(root, entry, options, encrypted);
        ApplyStep(root, entry, 0);
        ApplyStep(root, entry, 1);
        await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
            Assert.Equal(1, session.RecoveryResult.CompletedManifests);
        AssertAllNew(root, encrypted);

        var second = NewDirectory();
        var secondOptions = OptionsFor(second, encrypted);
        Seed(second, encrypted);
        var secondEntry = await StageAsync(second, secondOptions, encrypted);
        await StripSha256Async(second, secondEntry, secondOptions, encrypted);
        ApplyStep(second, secondEntry, 0);
        ApplyStep(second, secondEntry, 1);
        // The record of step 0 is replaced by other content: it is no longer what the save's hashes.json says.
        var firstTarget = TargetOf(second, secondEntry, 0);
        await File.WriteAllBytesAsync(firstTarget, [.. await File.ReadAllBytesAsync(firstTarget), (byte)' ']);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(secondOptions));

        Assert.Contains("isn't what the save's hashes.json says", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ASaveThatIsPartlyInPlaceNamesWhatIsDoneMissingAndNotAppliedAndVerifyFailsUntilARepairHandledIt(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        ApplyStep(root, entry, 0);
        ApplyStep(root, entry, 1);
        File.Delete(StagedFile(root, entry, step: 3));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("only partly in place", error.Message, StringComparison.Ordinal);
        Assert.Contains("Done: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("Not applied: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("can't be restored", error.Message, StringComparison.Ordinal);
        const string takeThem = "call RepairJsonColdStoreAsync(takeFilesAsTheyAre: true) to keep the files as they are "
            + "now, or restore the whole store from a backup";
        Assert.Equal(encrypted, error.Message.Contains(takeThem, StringComparison.Ordinal));
        AssertSetAside(root, entry);

        // The note beside the manifest is not a second save: the diagnostics count one.
        await using (var context = NewContext(root, encrypted))
        {
            var diagnostics = await context.Database.GetJsonColdStoreDiagnosticsAsync();
            Assert.Equal(1, diagnostics.FailedManifestCount);
        }

        // The next process opens, and Verify says that a save is only partly in the store.
        await using (var context = NewContext(root, encrypted))
        {
            var verify = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());
            Assert.Contains("only partly in the store", verify.Message, StringComparison.Ordinal);
            Assert.Equal(encrypted, verify.Message.Contains(takeThem, StringComparison.Ordinal));
        }

        // Repair rebuilds the indexes over what is there and keeps the save in handled/. A store with a key has
        // heads: there the plain Repair changes nothing, and the files are taken only when that is asked for.
        if (encrypted)
        {
            var before = Snapshot(root);
            await using (var context = NewContext(root, encrypted))
            {
                var refused = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.RepairJsonColdStoreAsync());
                Assert.Contains(takeThem, refused.Message, StringComparison.Ordinal);
            }

            Assert.Equal(before, Snapshot(root));
            await using (var context = NewContext(root, encrypted))
            {
                var result = await context.Database.RepairJsonColdStoreAsync(takeFilesAsTheyAre: true);
                // The list of saved files is the new one: the record that was to be deleted is one file too many, and
                // the updated record is not yet what the list says.
                var operations = entry.Manifest.Operations;
                var deleted = operations.Single(o => o.Action == JsonColdStoreJournal.DeleteAction).Target[^1];
                var updated = operations.Last(o => o.Action == JsonColdStoreJournal.PublishAction && o.Target.Contains("records")).Target[^1];
                Assert.Contains(result.AddedFiles, path => Path.GetFileName(path) == deleted);
                Assert.Contains(result.ChangedFiles, path => Path.GetFileName(path) == updated);
            }
        }
        else
        {
            await using var context = NewContext(root, encrypted);
            _ = await context.Database.RepairJsonColdStoreAsync();
        }

        await using (var context = NewContext(root, encrypted))
        {
            _ = await context.Database.VerifyJsonColdStoreAsync();
            var viaScan = context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Id + ":" + a.Name).ToList();
            var viaIndex = new List<string>();
            foreach (var name in viaScan.Select(entry => entry.Split(':')[1]).Distinct())
            {
                viaIndex.AddRange((await context.Database.ReadJsonColdStoreIndexAsync<MissingAccount>("Name", name))
                    .Select(a => a.Id + ":" + a.Name));
            }

            Assert.Equal(viaScan, viaIndex.Order().ToList());
        }

        Assert.False(Directory.Exists(Path.Combine(root, "_transactions", "failed", entry.JournalId.ToString("N"))));
        Assert.True(Directory.Exists(Path.Combine(root, "_transactions", "handled", entry.JournalId.ToString("N"))));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "handled", entry.JournalId.ToString("N") + ".note")));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "failed")));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task OneManifestHoldsEveryTargetOnceSoOnlyTheLastStepPerTargetDecidesAndTheSaveFinishesFromEveryStepOnward(bool encrypted)
    {
        // Three saves of the same record, an add and a delete of the same key, all in one batch (a transaction): the batch keeps one
        // planned file per target (JsonColdStoreJournalBatch.Set), so the manifest has each target once.
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        JsonColdStoreJournalEntry entry;
        {
            await using var context = NewContext(root, encrypted);
            await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
            var batch = new JsonColdStoreJournalBatch();
            var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context), batch);
            foreach (var name in new[] { "a-first", "a-second", "a-updated" })
                await store.WriteEntityAsync(new MissingAccount { Id = 1, Name = name }, typeof(MissingAccount));

            await store.WriteEntityAsync(new MissingAccount { Id = 4, Name = "d" }, typeof(MissingAccount));
            await store.WriteEntityAsync(new MissingAccount { Id = 5, Name = "e" }, typeof(MissingAccount));
            await store.DeleteEntityAsync(new MissingAccount { Id = 5, Name = "e" }, typeof(MissingAccount));
            await store.DeleteEntityAsync(new MissingAccount { Id = 3, Name = "c" }, typeof(MissingAccount));
            entry = await session.Records.Journal.StageAsync(batch);
        }

        var targets = entry.Manifest.Operations.Select(operation => string.Join('/', operation.Target)).ToList();
        Assert.Equal(targets.Count, targets.Distinct(StringComparer.Ordinal).Count());
        var publishes = entry.Manifest.Operations.Count(operation => operation.Action == JsonColdStoreJournal.PublishAction);

        // The state a kill leaves after k steps: the first k staged files moved. Every one of them finishes, none is set aside.
        for (var applied = 0; applied <= publishes; applied++)
        {
            var copy = NewDirectory();
            CopyTree(root, copy);
            for (var step = 0; step < applied; step++)
                ApplyStep(copy, entry, step);

            await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(OptionsFor(copy, encrypted)))
                Assert.Equal(1, session.RecoveryResult.CompletedManifests);

            Assert.False(Directory.Exists(Path.Combine(copy, "_transactions", "failed")), $"after {applied} steps");
            await using var context = NewContext(copy, encrypted);
            Assert.Equal(["1:a-updated", "2:b", "4:d"], context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Id + ":" + a.Name).ToList());
            _ = await context.Database.VerifyJsonColdStoreAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ACutNoteIsStillAPartlyInPlaceSaveNotAnErrorOfItsOwn(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        ApplyStep(root, entry, 0);
        ApplyStep(root, entry, 1);
        File.Delete(StagedFile(root, entry, step: 3));
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));
        var note = Path.Combine(root, "_transactions", "failed", entry.JournalId.ToString("N") + ".note");
        var bytes = await File.ReadAllBytesAsync(note);
        await File.WriteAllBytesAsync(note, bytes[..(bytes.Length / 2)]);

        await using var context = NewContext(root, encrypted);
        var verify = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());

        Assert.Contains("only partly in the store", verify.Message, StringComparison.Ordinal);
        Assert.Contains(entry.JournalId.ToString("N"), verify.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task AKillBetweenTheNoteAndTheSettingAsideLeavesTheManifestPendingAndTheNextStartSetsItAsideAgain(bool encrypted)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        ApplyStep(root, entry, 0);
        ApplyStep(root, entry, 1);
        File.Delete(StagedFile(root, entry, step: 3));
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        // Put the state back as a kill after the note and before the setting aside leaves it: manifest and staged files pending, note there.
        var id = entry.JournalId.ToString("N");
        var failed = Path.Combine(root, "_transactions", "failed");
        File.Move(Path.Combine(failed, id + ".json"), Path.Combine(root, "_transactions", "pending", id + ".json"));
        Directory.Move(Path.Combine(failed, id), Path.Combine(root, "_transactions", "staged", id));
        Assert.True(File.Exists(Path.Combine(failed, id + ".note")));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("only partly in place", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(File.Exists(Path.Combine(failed, id + ".json")));
        await using var context = NewContext(root, encrypted);
        var verify = await Assert.ThrowsAsync<InvalidDataException>(() => context.Database.VerifyJsonColdStoreAsync());
        Assert.Contains("only partly in the store", verify.Message, StringComparison.Ordinal);
    }

    // Every file of the store but the lock files, with its bytes.
    private static string[] Snapshot(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).StartsWith("_locks", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) + " " + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.EnumerateDirectories(from))
            CopyTree(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private static async Task AssertAllOldAfterDeleting(bool encrypted, int step)
    {
        var root = NewDirectory();
        var options = OptionsFor(root, encrypted);
        Seed(root, encrypted);
        var entry = await StageAsync(root, options, encrypted);
        File.Delete(StagedFile(root, entry, step));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(options));

        Assert.Contains("counted, but its content is gone", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing of this save is in place", error.Message, StringComparison.Ordinal);
        AssertAllOld(root, encrypted);
        AssertSetAside(root, entry);
        await using var context = NewContext(root, encrypted);
        _ = await context.Database.VerifyJsonColdStoreAsync();
    }

    private static async Task OpenAsync(JsonColdStoreOptions options)
    {
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
    }

    private static void AssertSetAside(string root, JsonColdStoreJournalEntry entry)
    {
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_transactions", "pending")));
        Assert.True(File.Exists(Path.Combine(root, "_transactions", "failed", entry.JournalId.ToString("N") + ".json")));
    }

    private static void AssertAllOld(string root, bool encrypted)
    {
        using var context = NewContext(root, encrypted);
        Assert.Equal(["1:a", "2:b", "3:c"], context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Id + ":" + a.Name).ToList());
    }

    private static void AssertAllNew(string root, bool encrypted)
    {
        using var context = NewContext(root, encrypted);
        Assert.Equal(["1:a-updated", "2:b", "4:d"], context.Accounts.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Id + ":" + a.Name).ToList());
        _ = context.Database.VerifyJsonColdStoreAsync().GetAwaiter().GetResult();
    }

    private static async Task<JsonColdStoreJournalEntry> StageAsync(string root, JsonColdStoreOptions options, bool encrypted)
    {
        await using var context = NewContext(root, encrypted);
        await using var session = await JsonColdStoreDatabaseSession.OpenAsync(options);
        var batch = new JsonColdStoreJournalBatch();
        var store = new JsonColdStoreEntityRecordStore(session, JsonColdStoreModelDescriptor.Create(context), batch);
        // One save: an add (4), an update (1) and a delete (3). Steps: 0 record 4, 1 record 1, 2 hashes.json, 3 index, 4 delete of 3.
        await store.WriteEntityAsync(new MissingAccount { Id = 4, Name = "d" }, typeof(MissingAccount));
        await store.WriteEntityAsync(new MissingAccount { Id = 1, Name = "a-updated" }, typeof(MissingAccount));
        await store.DeleteEntityAsync(new MissingAccount { Id = 3, Name = "c" }, typeof(MissingAccount));
        return await session.Records.Journal.StageAsync(batch);
    }

    private static string StagedFile(string root, JsonColdStoreJournalEntry entry, int step) =>
        Path.Combine([root, .. entry.Manifest.Operations.Where(o => o.Action == JsonColdStoreJournal.PublishAction).ElementAt(step).Staged!]);

    private static string TargetOf(string root, JsonColdStoreJournalEntry entry, int step) =>
        Path.Combine([root, .. entry.Manifest.Operations.Where(o => o.Action == JsonColdStoreJournal.PublishAction).ElementAt(step).Target]);

    private static void ApplyStep(string root, JsonColdStoreJournalEntry entry, int step) =>
        File.Move(StagedFile(root, entry, step), TargetOf(root, entry, step), overwrite: true);

    private static void Seed(string root, bool encrypted)
    {
        using var context = NewContext(root, encrypted);
        context.Database.EnsureCreated();
        context.Accounts.AddRange(
            new MissingAccount { Id = 1, Name = "a" },
            new MissingAccount { Id = 2, Name = "b" },
            new MissingAccount { Id = 3, Name = "c" });
        context.SaveChanges();
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-missing-staged-tests", Guid.NewGuid().ToString("N"));

    private static readonly byte[] KeyBytes = RandomNumberGenerator.GetBytes(32);

    private static JsonColdStoreOptions OptionsFor(string root, bool encrypted)
    {
        var builder = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false);
        if (encrypted)
            builder.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(KeyBytes));

        return builder.Build();
    }

    private static MissingContext NewContext(string root, bool encrypted)
    {
        var builder = new DbContextOptionsBuilder<MissingContext>();
        builder.UseJsonColdStoreDatabase(
            root,
            store =>
            {
                store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (encrypted)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(KeyBytes));
            });
        return new MissingContext(builder.Options);
    }

    private sealed class MissingContext(DbContextOptions<MissingContext> options) : DbContext(options)
    {
        public DbSet<MissingAccount> Accounts => Set<MissingAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<MissingAccount>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.Name);
            });
    }

    private sealed class MissingAccount
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }
}
