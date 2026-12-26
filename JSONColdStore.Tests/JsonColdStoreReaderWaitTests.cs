using System.Collections.Concurrent;
using System.Diagnostics;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace JSONColdStore.Tests;

/// <summary>A writer that saves without any pause must not starve a reader for the whole writer lock time limit.</summary>
public sealed class JsonColdStoreReaderWaitTests(ITestOutputHelper output)
{
    private const int Records = 200;
    private const int Reads = 500;
    private const int Readers = 4;

    [Fact]
    public async Task AReaderAgainstAWriterThatNeverPausesNeverFailsAndIsNeverMixed()
    {
        // On a disk, where a save waits for its files to be written: in memory the writer saves many times as often,
        // and the 500 reads take several times as long.
        var root = Path.Combine(TestRunFolder.OnDisk, "jsoncoldstore-readerwait-tests", Guid.NewGuid().ToString("N"));
        using (var seed = NewContext(root))
        {
            seed.Database.EnsureCreated();
            for (var id = 1; id <= Records; id++)
                seed.Items.Add(new WaitItem { Id = id, Name = "n" + id, Version = 0 });

            seed.SaveChanges();
        }

        var reading = true;
        var saves = 0;
        var writer = Task.Run(() =>
        {
            using var context = NewContext(root);
            var items = context.Items.OrderBy(i => i.Id).ToList();
            for (var version = 1; Volatile.Read(ref reading); version++)
            {
                foreach (var item in items)
                    item.Version = version;

                context.SaveChanges();
                saves++;
            }
        });

        var longest = TimeSpan.Zero;
        var gate = new object();
        var done = 0;
        var mixed = 0;
        var failed = new ConcurrentQueue<string>();
        // The readers run beside each other, each with a context and a thread of its own.
        var readers = Enumerable.Range(0, Readers)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    using var reader = NewContext(root);
                    for (var read = 0; read < Reads / Readers; read++)
                    {
                        var watch = Stopwatch.StartNew();
                        try
                        {
                            var versions = reader.Items.AsNoTracking().Select(i => i.Version).ToList();
                            if (versions.Count != Records || versions.Distinct().Count() != 1)
                                Interlocked.Increment(ref mixed);
                        }
                        catch (Exception exception)
                        {
                            failed.Enqueue(exception.GetType().Name + ": " + exception.Message);
                        }

                        Interlocked.Increment(ref done);
                        lock (gate)
                        {
                            if (watch.Elapsed > longest)
                                longest = watch.Elapsed;
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();
        await Task.WhenAll(readers);

        Volatile.Write(ref reading, false);
        await writer;

        output.WriteLine($"{Reads} reads of {Records} records against {saves} saves of {Records} records without a pause (fsync on): longest read {longest.TotalMilliseconds:F0} ms, mixed {mixed}, failed {failed.Count}");
        Assert.Equal(Reads, done);
        Assert.Empty(failed);
        Assert.Equal(0, mixed);
    }

    private static WaitContext NewContext(string root)
    {
        var builder = new DbContextOptionsBuilder<WaitContext>();
        builder.UseJsonColdStoreDatabase(root, store => store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));
        return new WaitContext(builder.Options);
    }

    private sealed class WaitContext(DbContextOptions<WaitContext> options) : DbContext(options)
    {
        public DbSet<WaitItem> Items => Set<WaitItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<WaitItem>().Property(item => item.Id).ValueGeneratedNever();
    }

    private sealed class WaitItem
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Version { get; set; }
    }
}
