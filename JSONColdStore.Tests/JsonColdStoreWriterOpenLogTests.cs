using System.Security.Cryptography;
using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>
/// The messages a writer sends when it opens a store go through one helper: EF's logger, or one line
/// on standard error per process, folder and kind when nobody listens.
/// </summary>
[Collection("standard error")]
public sealed class JsonColdStoreWriterOpenLogTests
{
    private const int EncryptedExistingStoreEventId = 63001;
    private const int EncryptingExistingStoreEventId = 63003;
    private const int QuarantinedFilesEventId = 63021;

    [Fact]
    public void QuarantinedFilesAreNamedThroughEfsLoggerWhenAWriterOpensTheStore()
    {
        var root = NewStoreWithQuarantine();
        var lines = new List<(int Id, LogLevel Level, string Text)>();

        var error = CaptureStandardError(() => Save(root, 1, builder => builder.LogTo(
            (id, level) => id.Id == QuarantinedFilesEventId,
            data => lines.Add((data.EventId.Id, data.LogLevel, data.ToString())))));

        var line = Assert.Single(lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("1 quarantined file ", line.Text, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(root, "_quarantine"), line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(root, error, StringComparison.Ordinal);

        // Once per process and folder through EF's logger too.
        Save(root, 2, builder => builder.LogTo(
            (id, level) => id.Id == QuarantinedFilesEventId,
            data => lines.Add((data.EventId.Id, data.LogLevel, data.ToString()))));
        Assert.Single(lines);
    }

    [Fact]
    public void WithoutAnyLoggingTheQuarantineNoticeIsOneLineOnStandardErrorPerProcessAndFolder()
    {
        var root = NewStoreWithQuarantine();

        var error = CaptureStandardError(() =>
        {
            Save(root, 1, _ => { });
            Save(root, 2, _ => { });
        });

        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(root, StringComparison.Ordinal))
            .ToArray();
        var line = Assert.Single(lines);
        Assert.Contains("QuarantinedFiles", line, StringComparison.Ordinal);
        Assert.Contains("1 quarantined file ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AStoreWithoutQuarantineSaysNothing()
    {
        var root = NewDirectory();
        var lines = new List<string>();

        var error = CaptureStandardError(() => Save(root, 1, builder => builder.LogTo(lines.Add, LogLevel.Trace)));

        Assert.DoesNotContain(lines, line => line.Contains("quarantined", StringComparison.Ordinal));
        Assert.DoesNotContain(root, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMessageBeforeAnEncryptionComesFirstAndHasNoFileCount()
    {
        var root = NewDirectory();
        Save(root, 1, _ => { });
        Save(root, 2, _ => { });
        var lines = new List<(int Id, LogLevel Level, string Text)>();
        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

        var error = CaptureStandardError(() => Save(root, 3, builder => builder.LogTo(
            (id, level) => id.Id is EncryptingExistingStoreEventId or EncryptedExistingStoreEventId,
            data => lines.Add((data.EventId.Id, data.LogLevel, data.ToString()))), key));

        Assert.Equal([EncryptingExistingStoreEventId, EncryptedExistingStoreEventId], lines.Select(line => line.Id).ToArray());
        Assert.Equal(
            $"Encrypting an existing store in {root}. This happens once.",
            lines[0].Text);
        Assert.DoesNotContain("files", lines[0].Text, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Warning, lines[0].Level);
        Assert.Contains("JSONColdStore encrypted an existing plain store", lines[1].Text, StringComparison.Ordinal);
        Assert.Contains(root, lines[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Encrypting an existing store", error, StringComparison.Ordinal);

        // Once: the next writer finds an encrypted store.
        lines.Clear();
        Save(root, 4, builder => builder.LogTo(
            (id, level) => id.Id is EncryptingExistingStoreEventId or EncryptedExistingStoreEventId,
            data => lines.Add((data.EventId.Id, data.LogLevel, data.ToString()))), key);
        Assert.Empty(lines);
    }

    [Fact]
    public void WithoutAnyLoggingX()
    {
        var root = NewDirectory();
        Save(root, 1, _ => { });
        using var key = JsonColdStoreEncryptionKey.FromBytes(RandomNumberGenerator.GetBytes(32));

        var error = CaptureStandardError(() =>
        {
            Save(root, 2, _ => { }, key);
            Save(root, 3, _ => { }, key);
        });

        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(root, StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Single(lines, line => line.Contains("EncryptingExistingStore", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("EncryptedExistingStore", StringComparison.Ordinal));
    }

    private static string CaptureStandardError(Action action)
    {
        var original = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            action();
        }
        finally
        {
            Console.SetError(original);
        }

        return writer.ToString();
    }

    private static void Save(
        string root,
        int id,
        Action<DbContextOptionsBuilder<OpenContext>> configure,
        JsonColdStoreEncryptionKey? key = null)
    {
        var builder = new DbContextOptionsBuilder<OpenContext>();
        builder.UseJsonColdStoreDatabase(root, store =>
        {
            store.UseFsyncOnWrite(false);
            if (key is not null)
                store.UseEncryptionKey(key);
        });
        configure(builder);
        using var context = new OpenContext(builder.Options);
        context.Items.Add(new OpenItem { Id = id });
        context.SaveChanges();
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "jsoncoldstore-open-log-tests", Guid.NewGuid().ToString("N"));

    private static string NewStoreWithQuarantine()
    {
        var root = NewDirectory();
        var kept = Path.Combine(root, "_quarantine", "kept", "n_SXRlbQ");
        Directory.CreateDirectory(kept);
        File.WriteAllBytes(Path.Combine(kept, "b.json"), new byte[23]);
        return root;
    }

    private sealed class OpenContext(DbContextOptions<OpenContext> options) : DbContext(options)
    {
        public DbSet<OpenItem> Items => Set<OpenItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OpenItem>().Property(item => item.Id).ValueGeneratedNever();
    }

    private sealed class OpenItem
    {
        public int Id { get; set; }
    }
}
