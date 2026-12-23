# JSONColdStore

JSONColdStore is an Entity Framework Core provider that stores data as JSON files in a local directory, with no database server.
It is managed code only: the NuGet package and its dependencies contain no native libraries, so there is nothing to bundle per platform.

It suits cold or append-heavy records such as logs, history, messages, events and imported user data. It supports encrypted and
compressed data at rest, indexed reads, and maintenance tools for verification, repair, diagnostics, snapshots and index rebuilds.

## Installation

```shell
dotnet add package Supprocom.JSONColdStore --version 0.2.1
```

## Example

```csharp
using JSONColdStore;
using Microsoft.EntityFrameworkCore;

await using (var db = new NotesDb())
{
    await db.Database.EnsureCreatedAsync();
    if (await db.Notes.FindAsync("first") is null)
    {
        db.Notes.Add(new Note { Id = "first", Text = "hello" });
        await db.SaveChangesAsync();
    }
}

await using (var db = new NotesDb())
{
    var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == "first");
    Console.WriteLine(note?.Text);
}

public sealed class Note
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class NotesDb : DbContext
{
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase("notes-data");
}
```

A renamed entity class doesn't see the records stored under its old name; a warning names them. A renamed or removed
property loses no value: a stored name that the model has no property for stays in the record through later saves, also in
owned types, complex properties and own classes (not inside a value that a value converter replaces: the converter says
what it becomes), and a warning names it. So the value of a removed property stays in the
file until the record is removed. To delete such a value, for example on a person's request, remove the record, save, and
add it again (snapshots, quarantined files and backups keep their copies). In a collection whose items have no `Id`, the
names of an item that changed are not carried over, and the log says so.

## Durability

- A save is all or nothing. `SaveChanges` writes each changed record to a staged file, then writes a manifest that lists them.
  The manifest is the commit point. If the process stops after it is written, the next process that opens the database for
  writing finishes the save. If the process stops before, that process removes the staged files, and nothing of the save is
  visible.
- `SaveChanges` returns after the save is committed and its files are in place.
- Each staged file and manifest is flushed to disk before it is renamed into place. `UseFsyncOnWrite(false)` turns the flush off;
  a power failure can then lose saves that had already returned.
- Files are replaced by renaming, and .NET has no way to flush a directory. After a power failure or an operating system crash, a
  save that returned shortly before can be missing.
- One process writes to a database at a time. A second writer waits for the lock and fails after a timeout.

## When not to use it

- You need ad-hoc queries. A query that would read every record fails unless it uses the primary key or an index, or you allow
  the scan explicitly.
- You publish with trimming or native AOT. A trimmed or native AOT app fails at runtime. Single-file publishing works.
- Several processes need to write to the same database at once.

## Commercial license

You can already use and fork everything for free under the AGPL-3.0.
The Supprocom Commercial License: use every Supprocom .NET library in closed-source products, while your subscription is ongoing.
Tiers, prices and checkout: https://supprocom.mkn8rn.com/

## License

JSONColdStore is available under your choice of the Supprocom Commercial License 4.0 (see the COMMERCIAL-LICENSE file) or the
AGPL-3.0-only (see the LICENSE file).
