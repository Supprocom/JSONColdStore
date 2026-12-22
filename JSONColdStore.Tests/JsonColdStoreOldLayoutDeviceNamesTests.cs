using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// An old-layout store written on Linux can hold con.json, nul.json or con.txt.json. Those are records like any other:
// they are listed, found, changed and removed. Only Windows, where such a file can't exist, sets the names aside.
public sealed class JsonColdStoreOldLayoutDeviceNamesTests
{
    private static readonly string[] Keys = ["con", "nul", "con.txt"];

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "jcs-oldlayout-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, nameof(OldDoc));
        Directory.CreateDirectory(folder);
        foreach (var key in Keys)
            File.WriteAllText(Path.Combine(folder, key + ".json"), JsonSerializer.Serialize(new { Key = key, Val = "old " + key }));
        return root;
    }

    private static DbContextOptions<OldDocDb> Options(string root) =>
        new DbContextOptionsBuilder<OldDocDb>()
            .UseJsonColdStoreDatabase(root, store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;

    [Fact]
    public async Task OldLayoutRecordsNamedLikeDevicesAreListedFoundChangedAndRemovedOnLinux()
    {
        if (OperatingSystem.IsWindows())
            return;

        var options = Options(NewRoot());

        await using (var context = new OldDocDb(options))
        {
            var listed = context.Docs.AsNoTracking().OrderBy(d => d.Key).Select(d => d.Key).ToList();
            Assert.Equal(["con", "con.txt", "nul"], listed);
        }

        await using (var context = new OldDocDb(options))
        {
            var found = context.Docs.Find("con");
            Assert.NotNull(found);
            Assert.Equal("old con", found.Val);
            found.Val = "new con";
            await context.SaveChangesAsync();
        }

        await using (var context = new OldDocDb(options))
        {
            var removed = context.Docs.Find("nul");
            Assert.NotNull(removed);
            context.Remove(removed);
            await context.SaveChangesAsync();
        }

        await using (var context = new OldDocDb(options))
        {
            var rows = context.Docs.AsNoTracking().OrderBy(d => d.Key).ToList();
            Assert.Equal(["con", "con.txt"], rows.Select(d => d.Key));
            Assert.Equal("new con", rows[0].Val);
            Assert.Equal("old con.txt", rows[1].Val);
            Assert.Null(context.Docs.Find("nul"));
        }
    }

    public sealed class OldDoc
    {
        public string Key { get; set; } = "";

        public string Val { get; set; } = "";
    }

    public sealed class OldDocDb(DbContextOptions<OldDocDb> options) : DbContext(options)
    {
        public DbSet<OldDoc> Docs => Set<OldDoc>();

        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<OldDoc>(e =>
            {
                e.HasKey(x => x.Key);
                e.Property(x => x.Key).ValueGeneratedNever();
            });
    }
}
