using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Keys that some versions of Windows take for devices ("con", "nul", "com1", also with an extension) are ordinary keys: the encoded
// record name does not look like a device, and without a legacy-layout file of that name the lookup finds nothing.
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

    // A record file of the old layout, <type>/<key>.json, whose name some versions of Windows take for a device. Where the file can be
    // opened it is a record like any other; where it can't, everything that meets it names it instead of leaving it out.
    [Theory]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("con ")]
    [InlineData("CONIN$")]
    public async Task AnOldFileWithADeviceNameIsReadOrNamedButNeverLeftOut(string key)
    {
        var directory = Path.Combine(Path.GetTempPath(), "jcs-device-" + Guid.NewGuid().ToString("N"));
        var options = Options(directory);
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(new KeyRow<string> { Key = "other", Val = "o" });
            await context.SaveChangesAsync();
        }

        var folder = Directory.CreateDirectory(Path.Combine(directory, typeof(KeyRow<string>).Name)).FullName;
        var file = Path.Combine(folder, key + ".json");
        var opens = string.Equals(Path.GetFullPath(file), file, StringComparison.Ordinal);
        // The prefix keeps Windows from looking at the name.
        var writePath = opens ? file : @"\\?\" + file;
        await File.WriteAllTextAsync(writePath, JsonSerializer.Serialize(new { Key = key, Val = "old" }));

        async Task Use(Func<KeyDb<KeyRow<string>>, Task> use)
        {
            await using var context = new KeyDb<KeyRow<string>>(options);
            if (opens)
            {
                await use(context);
                return;
            }

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => use(context));
            Assert.Contains(key + ".json", exception.ToString());
            Assert.True(File.Exists(writePath));
        }

        await Use(async context => Assert.Equal(2, (await context.Set<KeyRow<string>>().AsNoTracking().ToListAsync()).Count));
        await Use(async context => Assert.Equal("old", (await context.FindAsync<KeyRow<string>>(key))!.Val));
        if (!opens)
        {
            await Use(async context =>
            {
                context.Add(new KeyRow<string> { Key = key, Val = "added" });
                await context.SaveChangesAsync();
            });
            await Use(async context =>
            {
                context.Remove(new KeyRow<string> { Key = key });
                await context.SaveChangesAsync();
            });
            File.Delete(writePath);
        }

        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            if (opens)
                (await context.FindAsync<KeyRow<string>>(key))!.Val = "new";
            else
                context.Add(new KeyRow<string> { Key = key, Val = "new" });
            await context.SaveChangesAsync();
        }

        Assert.False(File.Exists(writePath));
        await using (var context = new KeyDb<KeyRow<string>>(options))
        {
            var rows = await context.Set<KeyRow<string>>().AsNoTracking().ToListAsync();
            Assert.Equal(["new", "o"], rows.Select(row => row.Val).Order());
        }
    }
}
