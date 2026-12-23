using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Keys that Windows takes for devices are ordinary keys.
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

    public sealed class Row
    {
        public string Id { get; set; } = "";

        public string Val { get; set; } = "";
    }

    private sealed class DeviceContext(string directory) : DbContext
    {
        public DbSet<Row> Rows => Set<Row>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
    }
}
