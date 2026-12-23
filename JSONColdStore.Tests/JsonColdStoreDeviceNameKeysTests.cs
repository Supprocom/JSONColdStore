using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Keys that some versions of Windows take for devices are ordinary keys.
public sealed class JsonColdStoreDeviceNameKeysTests
{
    [Theory]
    [InlineData("con")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("con.txt")]
    [InlineData("con ")]
    [InlineData("CONIN$")]
    public async Task ADeviceNameKeyIsAddedChangedAndRemoved(string key)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-device-tests", Guid.NewGuid().ToString("N"));

        await using (var context = new DeviceContext(directory))
        {
            context.Rows.Add(new Row { Id = key, Val = "first" });
            await context.SaveChangesAsync();
        }

        await using (var context = new DeviceContext(directory))
        {
            var row = await context.Rows.FindAsync(key);
            Assert.NotNull(row);
            row.Val = "second";
            await context.SaveChangesAsync();
        }

        await using (var context = new DeviceContext(directory))
        {
            var row = await context.Rows.FindAsync(key);
            Assert.Equal("second", row?.Val);
            context.Rows.Remove(row!);
            await context.SaveChangesAsync();
        }

        await using (var context = new DeviceContext(directory))
            Assert.Null(await context.Rows.FindAsync(key));
    }

    // A record file of the old layout with such a name. Where this system can open it, it is a record like any other;
    // where it can't, what meets it names it instead of leaving it out. Which of the two holds, the system says.
    [Theory]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("con ")]
    [InlineData("CONIN$")]
    public async Task AnOldFileWithADeviceNameIsReadOrNamedButNeverLeftOut(string key)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-device-tests", Guid.NewGuid().ToString("N"));
        await using (var context = new DeviceContext(directory))
        {
            context.Rows.Add(new Row { Id = "other", Val = "o" });
            await context.SaveChangesAsync();
        }

        var folder = Directory.CreateDirectory(Path.Combine(directory, nameof(Row))).FullName;
        var file = Path.Combine(folder, key + ".json");
        var opens = string.Equals(Path.GetFullPath(file), file, StringComparison.Ordinal);
        // The prefix keeps Windows from looking at the name.
        var writePath = opens ? file : @"\\?\" + file;
        await File.WriteAllTextAsync(writePath, JsonSerializer.Serialize(new { Id = key, Val = "old" }));

        async Task Use(Func<DeviceContext, Task> use)
        {
            await using var context = new DeviceContext(directory);
            if (opens)
            {
                await use(context);
                return;
            }

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => use(context));
            Assert.Contains(key + ".json", exception.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(writePath));
        }

        await Use(async context => Assert.Equal(2, (await context.Rows.AsNoTracking().ToListAsync()).Count));
        await Use(async context => Assert.Equal("old", (await context.Rows.FindAsync(key))!.Val));
        if (!opens)
        {
            await Use(async context =>
            {
                context.Rows.Add(new Row { Id = key, Val = "added" });
                await context.SaveChangesAsync();
            });
            await Use(async context =>
            {
                context.Rows.Remove(new Row { Id = key });
                await context.SaveChangesAsync();
            });
            File.Delete(writePath);
        }

        await using (var context = new DeviceContext(directory))
        {
            if (opens)
                (await context.Rows.FindAsync(key))!.Val = "new";
            else
                context.Rows.Add(new Row { Id = key, Val = "new" });
            await context.SaveChangesAsync();
        }

        Assert.False(File.Exists(writePath));
        await using (var context = new DeviceContext(directory))
        {
            var rows = await context.Rows.AsNoTracking().ToListAsync();
            Assert.Equal(["new", "o"], rows.Select(row => row.Val).Order());
        }
    }

    public sealed class Row
    {
        public string Id { get; set; } = "";

        public string Val { get; set; } = "";
    }

    private sealed class DeviceContext(string directory) : DbContext
    {
        public DbSet<Row> Rows => Set<Row>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                directory,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
    }
}
