using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>Where the warning about kept files ends up, in an app with and without logging.</summary>
[Collection("standard error")]
public sealed class JsonColdStoreRecoveryLogTests
{
    private const int FailedSavesKeptEventId = 63011;

    [Fact]
    public void WithoutAnyLoggingOneLineGoesToStandardErrorOncePerProcessAndFolder()
    {
        var root = NewStoreWithKeptFiles();

        var error = CaptureStandardError(() =>
        {
            Save(root, builder => { }, 1);
            Save(root, builder => { }, 2);
        });

        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => line.Contains(root, StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);
        Assert.Contains("FailedSavesKept", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void WithALoggerFactoryTheEventIsLoggedAndStandardErrorStaysEmpty()
    {
        var root = NewStoreWithKeptFiles();
        var provider = new ListProvider();
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(provider));

        var error = CaptureStandardError(() => Save(root, builder => builder.UseLoggerFactory(factory), 1));

        Assert.Contains(provider.Entries, entry => entry.Id == FailedSavesKeptEventId && entry.Level == LogLevel.Warning);
        Assert.DoesNotContain(root, error, StringComparison.Ordinal);
    }

    [Fact]
    public void WithLogToTheEventIsLoggedAndStandardErrorStaysEmpty()
    {
        var root = NewStoreWithKeptFiles();
        var lines = new List<string>();

        var error = CaptureStandardError(() => Save(root, builder => builder.LogTo(
            (id, level) => id.Id == FailedSavesKeptEventId && level == LogLevel.Warning,
            data => lines.Add(data.ToString()))));

        Assert.Single(lines);
        Assert.DoesNotContain(root, error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEventIgnoredOnPurposeIsNeitherLoggedNorWrittenToStandardError()
    {
        var root = NewStoreWithKeptFiles();
        var lines = new List<string>();

        var error = CaptureStandardError(() => Save(root, builder => builder
            .LogTo(lines.Add, LogLevel.Warning)
            .ConfigureWarnings(warnings => warnings.Ignore(new EventId(FailedSavesKeptEventId)))));

        Assert.DoesNotContain(lines, line => line.Contains("FailedSavesKept", StringComparison.Ordinal));
        Assert.DoesNotContain(root, error, StringComparison.Ordinal);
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

    private static void Save(string root, Action<DbContextOptionsBuilder<LogContext>> configure, int id = 1)
    {
        var builder = new DbContextOptionsBuilder<LogContext>();
        builder.UseJsonColdStoreDatabase(root, store => store.UseFsyncOnWrite(false));
        builder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        configure(builder);
        using var context = new LogContext(builder.Options);
        context.Items.Add(new LogItem { Id = id + 100 * Random.Shared.Next(1, 1000000) });
        context.SaveChanges();
    }

    private static string NewStoreWithKeptFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-log-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "_transactions", "failed"));
        File.WriteAllText(Path.Combine(root, "_transactions", "failed", "kept.json"), "{}");
        return root;
    }

    private sealed class ListProvider : ILoggerProvider
    {
        internal List<(int Id, LogLevel Level)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ListLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class ListLogger(List<(int Id, LogLevel Level)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (entries)
                    entries.Add((eventId.Id, logLevel));
            }
        }
    }

    private sealed class LogContext(DbContextOptions<LogContext> options) : DbContext(options)
    {
        public DbSet<LogItem> Items => Set<LogItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<LogItem>().Property(item => item.Id).ValueGeneratedNever();
    }

    private sealed class LogItem
    {
        public int Id { get; set; }
    }
}
