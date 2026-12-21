using JSONColdStore;
using Microsoft.EntityFrameworkCore;

using var db = new NotesDb();
var note = new Note(Guid.NewGuid(), "work", "hello");
db.Notes.Add(note);
db.SaveChanges();

var work = db.Notes.Where(n => n.Tag == "work").ToList(); // reads through the index on Tag
Console.WriteLine($"{work.Count} work note(s)");

var file = Directory.GetFiles("notes-data", $"{note.Id}.json", SearchOption.AllDirectories).Single();
Console.WriteLine(File.ReadAllText(file)); // the saved record, as plain JSON

[Index(nameof(Tag))]
record Note(Guid Id, string Tag, string Text);

class NotesDb : DbContext
{
    public DbSet<Note> Notes => Set<Note>();
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase("notes-data"); // a folder, created on the first save
}
