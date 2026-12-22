using System.Text;
using JSONColdStore;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

/// <summary>A value converter that isn't applied yet stops the app at first use, before any file changes.</summary>
public sealed class JsonColdStoreRefusedConverterTests
{
    [Fact]
    public async Task EveryFirstUseIsRefusedAndNoFileChanges()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using (var context = new NoteContext(directory, convert: false))
        {
            context.Add(new Note { Id = 1, Text = "one" });
            await context.SaveChangesAsync();
        }

        var before = Files(directory);
        Func<DbContext, Task>[] uses =
        [
            context =>
            {
                context.Add(new Note { Id = 2, Text = "two" });
                return context.SaveChangesAsync();
            },
            context => context.Set<Note>().ToListAsync(),
            context => context.Database.EnsureCreatedAsync(),
            context => context.Database.EnsureDeletedAsync(),
            context => context.Database.BeginTransactionAsync(),
            context => context.Database.CreateJsonColdStoreSnapshotAsync(),
        ];

        foreach (var use in uses)
        {
            await using var context = new NoteContext(directory, convert: true);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => use(context));
            Assert.Contains("Note.Text", exception.Message);
        }

        Assert.Equal(before, Files(directory));
    }

    private static string[] Files(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => path + ":" + Convert.ToBase64String(File.ReadAllBytes(path)))
            .ToArray();

    private sealed class NoteContext(string directory, bool convert) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder
                .UseJsonColdStoreDatabase(directory, builder => builder.UseFsyncOnWrite(false))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, KeyFactory>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().Property(note => note.Id).ValueGeneratedNever();
            var text = modelBuilder.Entity<Note>().Property(note => note.Text);
            if (convert)
            {
                text.HasConversion(
                    value => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)),
                    value => Encoding.UTF8.GetString(Convert.FromBase64String(value)));
            }
        }

        internal bool Converts => convert;
    }

    private sealed class KeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((NoteContext)context).Converts, designTime);
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = "";
    }
}
