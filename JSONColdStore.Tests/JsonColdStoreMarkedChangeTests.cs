using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A change inside an object of one's own, a list of such objects or a byte[] is not seen by SaveChanges. The release
// notes name the ways around it: mark the property as modified, or set a new value.
public sealed class JsonColdStoreMarkedChangeTests
{
    public sealed class Details
    {
        public string Text { get; set; } = "a";
        public List<string> Tags { get; set; } = ["a"];
    }

    public sealed class Note
    {
        public int Id { get; set; }
        public Details Details { get; set; } = new();
        public List<Details> History { get; set; } = [new Details()];
        public byte[] Blob { get; set; } = [1, 2, 3];
    }

    private sealed class NoteContext(string directory, string? key) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, store =>
            {
                store.UseFsyncOnWrite(false);
                store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                if (key is not null)
                    store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(key));
            });

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Note>().Property(note => note.Id).ValueGeneratedNever();
    }

    // the change, and whether SaveChanges then writes the record
    private static readonly Dictionary<string, (Action<NoteContext, Note> Change, bool Saved)> Changes = new()
    {
        ["inside an object"] = ((c, n) => n.Details.Text = "b", false),
        ["inside an object, marked"] = ((c, n) =>
        {
            n.Details.Text = "b";
            c.Entry(n).Property(x => x.Details).IsModified = true;
        }, true),
        ["a new object"] = ((c, n) => n.Details = new Details { Text = "b" }, true),
        ["inside an object in a list"] = ((c, n) => n.History[0].Tags.Add("b"), false),
        ["inside an object in a list, marked"] = ((c, n) =>
        {
            n.History[0].Tags.Add("b");
            c.Entry(n).Property(x => x.History).IsModified = true;
        }, true),
        ["an object added to a list, marked"] = ((c, n) =>
        {
            n.History.Add(new Details { Text = "b" });
            c.Entry(n).Property(x => x.History).IsModified = true;
        }, true),
        ["an element of a list replaced"] = ((c, n) => n.History[0] = new Details { Text = "b" }, false),
        ["an element of a list replaced, marked"] = ((c, n) =>
        {
            n.History[0] = new Details { Text = "b" };
            c.Entry(n).Property(x => x.History).IsModified = true;
        }, true),
        ["a new list"] = ((c, n) =>
        {
            n.History[0].Text = "b";
            n.History = n.History.ToList();
        }, true),
        ["one byte"] = ((c, n) => n.Blob[0] = 9, false),
        ["one byte, marked"] = ((c, n) =>
        {
            n.Blob[0] = 9;
            c.Entry(n).Property(x => x.Blob).IsModified = true;
        }, true),
        ["a new byte array"] = ((c, n) => n.Blob = [9, 2, 3], true),
    };

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in Changes.Keys)
        {
            data.Add(name, false);
            data.Add(name, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AMarkedOrNewValueIsSaved(string name, bool encrypted)
    {
        var directory = Directory.CreateTempSubdirectory("jsoncoldstore-marked-change-").FullName;
        var key = encrypted ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null;
        try
        {
            using (var context = new NoteContext(directory, key))
            {
                context.Notes.Add(new Note { Id = 1 });
                context.SaveChanges();
            }

            var (change, saved) = Changes[name];
            string original;
            string changed;
            using (var context = new NoteContext(directory, key))
            {
                var note = context.Notes.Single();
                original = JsonSerializer.Serialize(note);
                change(context, note);
                changed = JsonSerializer.Serialize(note);
                Assert.Equal(saved ? 1 : 0, context.SaveChanges());
            }

            using var reader = new NoteContext(directory, key);
            Assert.Equal(saved ? changed : original, JsonSerializer.Serialize(reader.Notes.Single()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
