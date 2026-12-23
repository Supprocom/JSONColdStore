using Microsoft.EntityFrameworkCore;
using static JSONColdStore.Tests.SharedOwnedModel;

namespace JSONColdStore.Tests;

// A class owned more than once is a shared type to EF. Its records must be read as that class everywhere, not only
// through the owner; join rows and dictionary types stay dictionaries.
public sealed class JsonColdStoreSharedOwnedTypeTests : IDisposable
{
    // What 0.1.3 and Seed leave: two parcels of nine records each (the parcel and eight owned), one depot of three,
    // a tag, two join rows and a dictionary row.
    private const int SeededRecords = 25;

    private const string SeededRows =
        "P1 name1 from1(mark from1)>to1(mark to1) label1 [1stop1][1return1][1extra1][tag1]; "
        + "P2 name2 from2(mark from2)>to2(mark to2) label2 [1stop2][1return2][1extra2][tag1]; "
        + "D1 depot1(mark depot1)";

    private const string ChangedRows =
        "P1 name1 moved(mark moved)>to1(mark to1) label1 [1renamed,2added][][1extra1][tag1]; "
        + "P2 name2 from2(mark from2)>- label2 [1stop2][1return2][1extra2][]; "
        + "P3 name3 from3(mark from3)>to3(mark to3) label3 [1stop3][1return3][1extra3][]; "
        + "D1 elsewhere(mark elsewhere)";

    private readonly string _path = Directory.CreateTempSubdirectory("jcs-shared-owned-").FullName;

    public void Dispose() => Directory.Delete(_path, true);

    private Context Open(bool encrypted) =>
        new(new DbContextOptionsBuilder().UseJsonColdStoreDatabase(_path, options =>
        {
            options.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
            if (encrypted)
                options.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBytes(
                    Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
        }).Options);

    // A new store of this version, or a copy of the one the published 0.1.3 wrote.
    private void Make(bool old, bool encrypted)
    {
        if (!old)
        {
            using var context = Open(encrypted);
            Seed(context);
            return;
        }

        var source = Path.Combine(AppContext.BaseDirectory, "Stores", "owned-0.1.3-" + (encrypted ? "encrypted" : "plain"));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_path, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private string Rows(bool encrypted)
    {
        using var context = Open(encrypted);
        return Render(context);
    }

    // From.City, Parcel.Name, the join rows' TagsId and the dictionary's Colour.
    private string[] IndexFiles() =>
        Directory.EnumerateDirectories(Path.Combine(_path, "entities"))
            .Select(entity => Path.Combine(entity, "indexes"))
            .Where(Directory.Exists)
            .SelectMany(Directory.EnumerateFiles)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private async Task<int> VerifyAsync(bool encrypted)
    {
        using var context = Open(encrypted);
        return (await context.Database.VerifyJsonColdStoreAsync()).VerifiedRecords;
    }

    private async Task ChangeAsync(bool encrypted)
    {
        using (var context = Open(encrypted))
        {
            var parcels = context.Parcels.Include(x => x.Tags).ToList().OrderBy(x => x.Id).ToArray();
            parcels[0].From!.City = "moved";
            parcels[0].From!.Mark!.Text = "mark moved";
            parcels[0].Stops.Single().Name = "renamed";
            parcels[0].Stops.Add(new Stop { No = 2, Name = "added" });
            parcels[0].Returns.Clear();
            parcels[1].To = null;
            parcels[1].Tags.Clear();
            context.Depots.ToList().Single().At = new Place { City = "elsewhere", Mark = new Mark { Text = "mark elsewhere" } };
            context.Add(NewParcel(3));
            context.Bags.Update(new Dictionary<string, object> { ["Id"] = 1, ["Colour"] = "blue" });
            await context.SaveChangesAsync();
        }

        Assert.Equal(ChangedRows, Rows(encrypted));
        using var read = Open(encrypted);
        Assert.Equal(1, read.Parcels.Where(x => x.From!.City == "moved").ToList().Single().Id);
        Assert.Equal(3, read.Parcels.Where(x => x.Name == "name3").ToList().Single().Id);
    }

    public static TheoryData<bool, bool> Stores => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task VerifyRebuildAndRepairReadEveryRecord(bool old, bool encrypted)
    {
        Make(old, encrypted);
        Assert.Equal(SeededRows, Rows(encrypted));
        using (var context = Open(encrypted))
        {
            Assert.Equal(SeededRecords, await context.Database.RebuildJsonColdStoreIndexesAsync());
            Assert.Equal(0, (await context.Database.RepairJsonColdStoreAsync()).QuarantinedRecords);
        }

        Assert.Equal(SeededRecords, await VerifyAsync(encrypted));
        Assert.Equal(4, IndexFiles().Length);
        Assert.Equal(SeededRows, Rows(encrypted));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task SavesAddChangeRemoveAndReplaceOwnedObjects(bool old, bool encrypted)
    {
        Make(old, encrypted);
        Assert.Equal(SeededRows, Rows(encrypted));
        await ChangeAsync(encrypted);
        Assert.Equal(4, IndexFiles().Length);
        await VerifyAsync(encrypted);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ASaveRebuildsDeletedIndexes(bool old, bool encrypted)
    {
        Make(old, encrypted);
        Assert.Equal(SeededRows, Rows(encrypted));
        // An old store gets its one-time rebuild from the first writer.
        var indexes = IndexFiles();
        Assert.Equal(4, indexes.Length);
        foreach (var index in indexes)
            File.Delete(index);

        await ChangeAsync(encrypted);
        Assert.Equal(indexes, IndexFiles());
        await VerifyAsync(encrypted);
    }

    // Verify checks every index against the records, so a rebuild that skipped a record fails it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOneTimeRebuildOfAnOldStoreReadsEveryOwnedRecord(bool encrypted)
    {
        Make(old: true, encrypted);
        using (var context = Open(encrypted))
        {
            context.Add(new Tag { Id = 2, Name = "tag2" });
            await context.SaveChangesAsync();
        }

        Assert.Equal(4, IndexFiles().Length);
        Assert.Equal(SeededRecords + 1, await VerifyAsync(encrypted));
    }
}
