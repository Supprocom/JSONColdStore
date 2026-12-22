using System.Text;
using System.Text.Json;
using JSONColdStore.Infrastructure;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// Members of the app's own classes and structs without a public setter are read back with what is stored.
public sealed class JsonColdStoreOwnMemberTests
{
    public class BasePart
    {
        public string Inherited { get; private set; } = "-";

        protected void SetInherited(string value) => Inherited = value;
    }

    public sealed class Part : BasePart
    {
        public string Private { get; private set; } = "-";

        public string Protected { get; protected set; } = "-";

        public string Internal { get; internal set; } = "-";

        public string Fixed { get; } = "-";

        public List<int> Sizes { get; } = [];

        public string Both => Private + Protected;

        public static Part Filled()
        {
            var part = new Part { Private = "p", Protected = "q", Internal = "i" };
            part.SetInherited("h");
            part.Sizes.Add(3);
            return part;
        }

        public void Rename(string name) => Private = name;
    }

    public sealed class Made(string code)
    {
        public string Code { get; } = code;

        public int Count { get; private set; }

        public static Made Of(string code, int count) => new(code) { Count = count };
    }

    public struct Point
    {
        public int X { get; private set; }

        public int Y { get; }

        public static Point At(int x) => new() { X = x };
    }

    public sealed class Thing
    {
        public int Id { get; set; }

        public Part Main { get; set; } = new();

        public List<Part> Parts { get; set; } = [];

        public Dictionary<string, Part> Named { get; set; } = [];

        public Made Made { get; set; } = Made.Of("-", 0);

        public Point Point { get; set; }
    }

    private sealed class ThingContext(string? directory, string name) : DbContext
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (directory is null)
                options.UseInMemoryDatabase(name);
            else
                options.UseJsonColdStoreDatabase(directory, store =>
                {
                    store.UseFsyncOnWrite(false);
                    store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Thing>().Property(thing => thing.Id).ValueGeneratedNever();
    }

    private static Thing Filled() => new()
    {
        Id = 1,
        Main = Part.Filled(),
        Parts = [Part.Filled()],
        Named = new() { ["x"] = Part.Filled() },
        Made = Made.Of("m", 2),
        Point = Point.At(4),
    };

    private static string Dump(Thing thing) => JsonSerializer.Serialize(thing);

    private static string NewDirectory() => Directory.CreateTempSubdirectory("jsoncoldstore-own-member-").FullName;

    [Fact]
    public void MembersWithoutAPublicSetterAreReadAsInMemoryHoldsThem()
    {
        var directory = NewDirectory();
        var inMemory = Guid.NewGuid().ToString();
        try
        {
            var results = new List<string>();
            foreach (var path in new[] { directory, null })
            {
                using (var context = new ThingContext(path, inMemory))
                {
                    context.Things.Add(Filled());
                    context.SaveChanges();
                }

                using var reader = new ThingContext(path, inMemory);
                results.Add(Dump(reader.Things.Single()));
            }

            Assert.Equal(results[1], results[0]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AChangeThroughAPrivateSetterIsSaved()
    {
        var directory = NewDirectory();
        try
        {
            using (var context = new ThingContext(directory, ""))
            {
                context.Things.Add(Filled());
                context.SaveChanges();
            }

            using (var context = new ThingContext(directory, ""))
            {
                context.Things.Single().Parts[0].Rename("renamed");
                Assert.Equal(1, context.SaveChanges());
            }

            using var reader = new ThingContext(directory, "");
            Assert.Equal("renamed", reader.Things.Single().Parts[0].Private);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ARecordAsWrittenByAnEarlierVersionIsReadWithItsValuesAndKeptByASave()
    {
        var directory = NewDirectory();
        try
        {
            string entity;
            await using (var context = new ThingContext(directory, ""))
            {
                context.Things.Add(new Thing { Id = 1 });
                await context.SaveChangesAsync();
                entity = JsonColdStoreModelDescriptor.Create(context).FindEntity(typeof(Thing)).EntityName;
            }

            // 0.2.0 wrote these members and read them as their initial values.
            var record = Encoding.UTF8.GetBytes(Dump(Filled()));
            var options = new JsonColdStoreOptionsBuilder(directory).UseFsyncOnWrite(false).Build();
            await using (var session = await JsonColdStoreDatabaseSession.OpenAsync(options))
                await session.Records.WriteRecordAsync(entity, "1", record);

            await using (var context = new ThingContext(directory, ""))
            {
                var thing = await context.Things.SingleAsync();
                Assert.Equal(Dump(Filled()), Dump(thing));
                Assert.Equal(0, await context.SaveChangesAsync());
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
