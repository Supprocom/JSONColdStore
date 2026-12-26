using System.Runtime.InteropServices;
using JSONColdStore;
using JSONColdStore.CrashApp;
using Microsoft.EntityFrameworkCore;

// Saves in a loop for the crash tests.
//   loop <folder> [set] [pause] [warm-up folder]  saves forever, waits pause ms after each save (default 0), and prints
//       "returned <number>" after every save. With a warm-up folder it first saves to a store there, prints "warm"
//       and waits for a line on stdin before it touches the store, so that a test can start it ahead of time.
//   accounts-seed and accounts-change: see AccountsAndNotes.cs
// The tests check a store in their own process: see StoreChecks.cs
// A set is ten counter rows that always carry the same number, plus one added row named for that number.
// Every save moves a set to the next number: it changes all ten counters, adds one row and deletes one.
// The kill test loads a library that is told of every file operation. A call into "libc" looks its name up in
// libc itself and passes that library by; the program's own handle finds the loaded library first.
if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("LD_PRELOAD") is { Length: > 0 })
{
    NativeLibrary.SetDllImportResolver(
        typeof(JsonColdStoreOptions).Assembly,
        (name, _, _) => name == "libc" ? NativeLibrary.GetMainProgramHandle() : nint.Zero);
}

// token <folder> <id>  reads the note, prints "loaded", waits for a line on stdin, changes it and saves:
// prints "saved" or "conflict" (the concurrency token tests run two processes this way)
if (args.Length == 3 && args[0] == "token")
    return await TokenAsync(args[1], int.Parse(args[2]));

// readd <folder> <id>  deletes the note and adds it again
if (args.Length == 3 && args[0] == "readd")
{
    var id = int.Parse(args[2]);
    await using var db = new JSONColdStore.CrashApp.TokenContext(args[1]);
    db.Notes.Remove(await db.Notes.FindAsync(id) ?? throw new InvalidOperationException("the note is missing"));
    await db.SaveChangesAsync();
    db.Notes.Add(new JSONColdStore.CrashApp.TokenNote { Id = id, Text = "added again" });
    await db.SaveChangesAsync();
    Console.WriteLine("done");
    return 0;
}

if (args.Length < 2)
    return Fail("usage: loop <folder> [set] | accounts-seed|accounts-change <folder> ..");

var folder = args[1];

switch (args[0])
{
    case "loop":
        var set = args.Length > 2 ? int.Parse(args[2]) : 0;
        var pause = args.Length > 3 ? int.Parse(args[3]) : 0;
        if (args.Length > 4)
        {
            await LoopAsync(args[4], set, 0, saves: 3, TextWriter.Null);
            Console.WriteLine("warm");
            Console.Out.Flush();
            if (Console.ReadLine() is null)
                return 1;
        }

        return await LoopAsync(folder, set, pause, saves: int.MaxValue, Console.Out);
    case "accounts-seed":
        return await AccountsAndNotes.SeedAsync(folder);
    case "accounts-change" when args.Length == 4:
        return await AccountsAndNotes.ChangeAsync(folder, args[2], args[3] == "transaction");
    default:
        return Fail("unknown mode " + args[0]);
}

static async Task<int> TokenAsync(string folder, int id)
{
    await using var db = new JSONColdStore.CrashApp.TokenContext(folder);
    var note = await db.Notes.FindAsync(id) ?? throw new InvalidOperationException("the note is missing");
    Console.WriteLine("loaded");
    Console.Out.Flush();
    Console.ReadLine();
    note.Text = "child";
    try
    {
        await db.SaveChangesAsync();
        Console.WriteLine("saved");
    }
    catch (DbUpdateConcurrencyException)
    {
        Console.WriteLine("conflict");
    }

    return 0;
}

static int Fail(string message)
{
    Console.WriteLine(message);
    return 1;
}

static async Task<int> LoopAsync(string folder, int set, int pause, int saves, TextWriter output)
{
    await using var db = new CrashDb(folder);
    await db.Database.EnsureCreatedAsync();

    async Task<List<Row>> LoadAsync()
    {
        var loaded = new List<Row>();
        for (var i = 1; i <= Sets.CounterCount; i++)
            loaded.Add(await db.Rows.FindAsync(Sets.CounterId(set, i)) ?? throw new InvalidOperationException("a counter row is missing"));
        return loaded;
    }

    if (await db.Rows.FindAsync(Sets.CounterId(set, 1)) is null)
    {
        for (var i = 1; i <= Sets.CounterCount; i++)
            db.Rows.Add(new Row { Id = Sets.CounterId(set, i), Number = 0, Kind = "counter" });
        db.Rows.Add(new Row { Id = Sets.AddedId(set, 0), Number = 0, Kind = "added" });
        await db.SaveChangesAsync();
    }

    var counters = await LoadAsync();
    var number = counters.Max(r => r.Number);
    output.WriteLine("ready");
    output.Flush();
    for (var save = 0; save < saves; save++)
    {
        number++;
        foreach (var counter in counters)
            counter.Number = number;
        db.Rows.Add(new Row { Id = Sets.AddedId(set, number), Number = number, Kind = "added" });
        db.Rows.Remove(await db.Rows.FindAsync(Sets.AddedId(set, number - 1)) ?? throw new InvalidOperationException("the previous added row is missing"));
        await db.SaveChangesAsync();
        output.WriteLine("returned " + number);
        output.Flush();
        if (pause > 0)
            await Task.Delay(pause);
    }

    return 0;
}

internal sealed class Row
{
    public int Id { get; set; }

    public int Number { get; set; }

    public string Kind { get; set; } = "";
}

internal sealed class CrashDb(string folder) : DbContext
{
    public DbSet<Row> Rows => Set<Row>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase(folder);

    protected override void OnModelCreating(ModelBuilder model) =>
        model.Entity<Row>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).ValueGeneratedNever();
            entity.HasIndex(r => r.Number);
        });
}
