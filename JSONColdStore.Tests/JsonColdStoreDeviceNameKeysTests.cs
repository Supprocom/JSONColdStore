using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Keys that Windows takes for devices ("con", "nul", "com1", also with an extension) are ordinary keys: the encoded
// record name does not look like a device, and the lookup of a legacy-layout file of that name finds nothing.
public sealed class JsonColdStoreDeviceNameKeysTests
{
    private static DbContextOptions<KeyDb<KeyRow<string>>> Options(string directory)
    {
        KeyDb<KeyRow<string>>.Configure = m =>
        {
            m.Entity<KeyRow<string>>().HasKey(x => x.Key);
            m.Entity<KeyRow<string>>().Property(x => x.Key).ValueGeneratedNever();
        };
        return new DbContextOptionsBuilder<KeyDb<KeyRow<string>>>()
            .UseJsonColdStoreDatabase(directory, store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans))
            .Options;
    }

    [Theory]
    [InlineData("con")]
    [InlineData("CON")]
    [InlineData("com1")]
    [InlineData("lpt9")]
    [InlineData("nul")]
    [InlineData("con.txt")]
    [InlineData("prn")]
    [InlineData("aux")]
    [InlineData("con ")]
    [InlineData("con.")]
    [InlineData("COM\u00B9")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    public async Task ADeviceNameKeyIsSavedFoundChangedRemovedAndReadByANewContext(string key)
    {
        var options = Options(Path.Combine(Path.GetTempPath(), "jcs-device-" + Guid.NewGuid().ToString("N")));

        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new KeyRow<string> { Key = key, Val = "first" });
            await context.SaveChangesAsync();
        }

        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            var found = context.Find<KeyRow<string>>(key);
            Assert.NotNull(found);
            Assert.Equal("first", found.Val);
            found.Val = "second";
            await context.SaveChangesAsync();
        }

        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            var found = context.Find<KeyRow<string>>(key);
            Assert.NotNull(found);
            Assert.Equal("second", found.Val);
            context.Remove(found);
            await context.SaveChangesAsync();
        }

        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            Assert.Null(context.Find<KeyRow<string>>(key));
            Assert.Empty(context.Set<KeyRow<string>>().AsNoTracking().ToList());
        }
    }
}
