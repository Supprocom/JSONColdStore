using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.CrashApp;

// What the crash tests check after a kill. They call it in their own process, each time with a new context.
public static class StoreChecks
{
    // Opens the store for writing. The exit code is 0 only when every named set is consistent.
    public static Task<(int ExitCode, string Output)> CheckAsync(string folder, int[] sets) =>
        CapturedAsync(output => CheckSetsAsync(folder, sets, output));

    // The same for the store of the accounts and notes: see AccountsAndNotes.cs.
    public static Task<(int ExitCode, string Output)> CheckAccountsAsync(string folder) =>
        CapturedAsync(output => AccountsAndNotes.CheckAsync(folder, output));

    private static async Task<(int ExitCode, string Output)> CapturedAsync(Func<TextWriter, Task<int>> check)
    {
        using var output = new StringWriter { NewLine = "\n" };
        try
        {
            var code = await check(output);
            return (code, output.ToString());
        }
        catch (Exception exception)
        {
            return (1, output + exception.ToString());
        }
    }

    private static async Task<int> CheckSetsAsync(string folder, int[] sets, TextWriter output)
    {
        await using var db = new CrashDb(folder);
        await db.Database.EnsureCreatedAsync();

        var failures = new List<string>();
        var rows = await db.Database.ScanJsonColdStoreAsync<Row>();

        foreach (var set in sets)
        {
            var low = set * Sets.SetSpan;
            var mine = rows.Where(r => r.Id >= low && r.Id < low + Sets.SetSpan).ToList();
            var counters = mine.Where(r => r.Kind == "counter").OrderBy(r => r.Id).ToList();
            var added = mine.Where(r => r.Kind == "added").ToList();
            var numbers = counters.Select(r => r.Number).Distinct().ToList();
            output.WriteLine($"set {set} counters {counters.Count} numbers [{string.Join(",", numbers)}] added [{string.Join(",", added.Select(r => $"{r.Id}={r.Number}"))}]");

            if (counters.Count != Sets.CounterCount)
                failures.Add($"set {set} has {counters.Count} counters");
            else if (numbers.Count != 1)
                failures.Add($"set {set} counters differ");
            else
            {
                var number = numbers[0];
                output.WriteLine($"number {set} {number}");
                if (added.Count != 1 || added[0].Id != Sets.AddedId(set, number) || added[0].Number != number)
                    failures.Add($"set {set} added rows do not match number {number}");
                if (mine.Count != Sets.CounterCount + 1)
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
        output.WriteLine($"verified {verified.VerifiedRecords} records, {verified.VerifiedIndexes} indexes");

        foreach (var name in new[] { "pending", "staged" })
        {
            var path = Path.Combine(folder, "_transactions", name);
            var left = Directory.Exists(path) ? Directory.GetFileSystemEntries(path) : [];
            if (left.Length != 0)
                failures.Add($"_transactions/{name} holds {left.Length} entries");
        }

        foreach (var failure in failures)
            output.WriteLine("FAILED " + failure);
        output.WriteLine(failures.Count == 0 ? "consistent" : "inconsistent");
        return failures.Count == 0 ? 0 : 1;
    }
}
