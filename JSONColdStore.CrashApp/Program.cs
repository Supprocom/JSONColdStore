using System.Runtime.InteropServices;
using JSONColdStore;
using Microsoft.EntityFrameworkCore;

// Saves in a loop for the crash tests.
//   loop <folder> [set] [pause]  saves forever, waits pause ms after each save (default 0), and prints "returned <number>" after every save
//   check <folder> [set..] opens the store for writing and exits 0 only when every named set is consistent
//   accounts-seed, accounts-change and accounts-check: see AccountsAndNotes.cs
// A set is ten counter rows that always carry the same number, plus one added row named for that number.
// Every save moves a set to the next number: it changes all ten counters, adds one row and deletes one.
const int CounterCount = 10;
const int SetSpan = 100_000;
const int AddedBase = 1000;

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
    return Fail("usage: loop <folder> [set] | check <folder> [set..] | accounts-seed|accounts-change|accounts-check <folder> ..");

var folder = args[1];
int[] Numbers() => args.Skip(2).Select(int.Parse).ToArray();

switch (args[0])
{
    case "loop":
        var values = Numbers();
        return await LoopAsync(folder, values.Length > 0 ? values[0] : 0, values.Length > 1 ? values[1] : 0);
    case "check":
        var sets = Numbers();
        return await CheckAsync(folder, sets.Length == 0 ? [0] : sets);
    case "accounts-seed":
        return await AccountsAndNotes.SeedAsync(folder);
    case "accounts-change" when args.Length == 4:
        return await AccountsAndNotes.ChangeAsync(folder, args[2], args[3] == "transaction");
    case "accounts-check":
        return await AccountsAndNotes.CheckAsync(folder);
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

static int CounterId(int set, int index) => set * SetSpan + index;

static int AddedId(int set, int number) => set * SetSpan + AddedBase + number;

static async Task<int> LoopAsync(string folder, int set, int pause)
{
    await using var db = new CrashDb(folder);
    await db.Database.EnsureCreatedAsync();

    async Task<List<Row>> LoadAsync()
    {
        var loaded = new List<Row>();
        for (var i = 1; i <= CounterCount; i++)
            loaded.Add(await db.Rows.FindAsync(CounterId(set, i)) ?? throw new InvalidOperationException("a counter row is missing"));
        return loaded;
    }

    if (await db.Rows.FindAsync(CounterId(set, 1)) is null)
    {
        for (var i = 1; i <= CounterCount; i++)
            db.Rows.Add(new Row { Id = CounterId(set, i), Number = 0, Kind = "counter" });
        db.Rows.Add(new Row { Id = AddedId(set, 0), Number = 0, Kind = "added" });
        await db.SaveChangesAsync();
    }

    var counters = await LoadAsync();
    var number = counters.Max(r => r.Number);
    Console.WriteLine("ready");
    Console.Out.Flush();
    while (true)
    {
        number++;
        foreach (var counter in counters)
            counter.Number = number;
        db.Rows.Add(new Row { Id = AddedId(set, number), Number = number, Kind = "added" });
        db.Rows.Remove(await db.Rows.FindAsync(AddedId(set, number - 1)) ?? throw new InvalidOperationException("the previous added row is missing"));
        await db.SaveChangesAsync();
        Console.WriteLine("returned " + number);
        Console.Out.Flush();
        if (pause > 0)
            await Task.Delay(pause);
    }
}

static async Task<int> CheckAsync(string folder, int[] sets)
{
    await using var db = new CrashDb(folder);
    await db.Database.EnsureCreatedAsync();

    var failures = new List<string>();
    var rows = await db.Database.ScanJsonColdStoreAsync<Row>();

    foreach (var set in sets)
    {
        var low = set * SetSpan;
        var mine = rows.Where(r => r.Id >= low && r.Id < low + SetSpan).ToList();
        var counters = mine.Where(r => r.Kind == "counter").OrderBy(r => r.Id).ToList();
        var added = mine.Where(r => r.Kind == "added").ToList();
        var numbers = counters.Select(r => r.Number).Distinct().ToList();
        Console.WriteLine($"set {set} counters {counters.Count} numbers [{string.Join(",", numbers)}] added [{string.Join(",", added.Select(r => $"{r.Id}={r.Number}"))}]");

        if (counters.Count != CounterCount)
            failures.Add($"set {set} has {counters.Count} counters");
        else if (numbers.Count != 1)
            failures.Add($"set {set} counters differ");
        else
        {
            var number = numbers[0];
            Console.WriteLine($"number {set} {number}");
            if (added.Count != 1 || added[0].Id != AddedId(set, number) || added[0].Number != number)
                failures.Add($"set {set} added rows do not match number {number}");
            if (mine.Count != CounterCount + 1)
                failures.Add($"set {set} has {mine.Count} rows");
        }
    }

    foreach (var number in rows.Select(r => r.Number).Append(int.MaxValue).Distinct())
    {
        var byIndex = (await db.Database.ReadJsonColdStoreIndexAsync<Row>(nameof(Row.Number), number)).Select(r => r.Id).Order().ToList();
        var byScan = rows.Where(r => r.Number == number).Select(r => r.Id).Order().ToList();
        if (!byIndex.SequenceEqual(byScan))
            failures.Add($"index Number={number} returns [{string.Join(",", byIndex)}], scan returns [{string.Join(",", byScan)}]");
    }

    var verified = await db.Database.VerifyJsonColdStoreAsync();
    Console.WriteLine($"verified {verified.VerifiedRecords} records, {verified.VerifiedIndexes} indexes");

    foreach (var name in new[] { "pending", "staged" })
    {
        var path = Path.Combine(folder, "_transactions", name);
        var left = Directory.Exists(path) ? Directory.GetFileSystemEntries(path) : [];
        if (left.Length != 0)
            failures.Add($"_transactions/{name} holds {left.Length} entries");
    }

    foreach (var failure in failures)
        Console.WriteLine("FAILED " + failure);
    Console.WriteLine(failures.Count == 0 ? "consistent" : "inconsistent");
    return failures.Count == 0 ? 0 : 1;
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
