using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace JSONColdStore.Tests;

/// <summary>
/// The two process-kill runs: a kill before every file operation of a save, and kills at random moments.
/// Both run in full by default:
/// <code>dotnet test JSONColdStore.Tests --filter "FullyQualifiedName~JsonColdStoreKillTests" --logger "console;verbosity=detailed"</code>
/// The number of random kills is 200; JSONCOLDSTORE_KILL_ROUNDS sets another number.
/// The kill before a chosen file operation needs Linux and a C compiler (CC, cc, gcc or clang): the test compiles
/// KillBeforeFileOperation.c and loads it into the child process. Elsewhere it is reported as skipped.
/// A kill is not a power failure: neither run says anything about one.
/// </summary>
public sealed partial class JsonColdStoreKillTests
{
    private const int DefaultRandomKills = 200;
    private const int KilledExitCode = 128 + 9;

    [KillBeforeFileOperationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKillBeforeAnyFileOperationOfASaveLeavesAllOldOrAllNewData(bool transaction)
    {
        var library = CompileKillLibrary();
        var mode = transaction ? "transaction" : "plain";
        var seed = Path.Combine(_root, "seed", "store");
        var seeded = RunToEnd(StartInfo("accounts-seed", seed));
        Assert.True(seeded.ExitCode == 0, "seeding failed\n" + seeded.Output);

        // One run without a kill counts the operations and shows where the manifest is renamed into place.
        var (whole, operations) = ChangeUnderLibrary(library, seed, "whole", transaction, killAt: 0);
        Assert.True(whole.ExitCode == 0, "the save without a kill failed\n" + whole.Output);
        var renames = operations.Select(line => ManifestRename().Match(line)).Where(match => match.Success).ToArray();
        Assert.True(renames.Length == 1, "no single rename of the manifest among these operations:\n" + string.Join("\n", operations));
        var commit = renames[0];
        var commitAt = int.Parse(commit.Groups[1].Value, CultureInfo.InvariantCulture);
        var total = operations.Length;
        _output.WriteLine($"{mode} save: {total} file operations, the manifest's rename is number {commitAt}");
        foreach (var line in operations)
            _output.WriteLine(line);

        var rows = new ConcurrentDictionary<int, string>();
        var failures = new ConcurrentQueue<string>();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) };
        Parallel.For(1, total + 1, parallel, k =>
        {
            var name = "k" + k.ToString(CultureInfo.InvariantCulture);
            var (killed, seen) = ChangeUnderLibrary(library, seed, name, transaction, k);
            if (killed.ExitCode != KilledExitCode || seen.Length != k)
            {
                failures.Enqueue($"K={k}: exit code {killed.ExitCode} after {seen.Length} operations, not killed as meant\n{killed.Output}");
                return;
            }

            // A kill before operation K leaves operations 1 to K-1 done.
            var wanted = k > commitAt ? "new" : "old";
            var check = RunToEnd(StartInfo("accounts-check", Path.Combine(_root, name, "store")));
            var right = check.ExitCode == 0 && check.Output.Split('\n').Any(line => line.TrimEnd() == "state " + wanted);
            rows[k] = $"K={k} before '{seen[^1]}': {(right ? "all " + wanted : "WRONG")}";
            if (!right)
                failures.Enqueue($"K={k} before '{seen[^1]}': wanted all {wanted}\n{check.Output}");
        });

        foreach (var row in rows.OrderBy(row => row.Key))
            _output.WriteLine(row.Value);
        _output.WriteLine($"{mode} save: {total} kills, {commitAt} with all old data wanted, {total - commitAt} with all new, {failures.Count} wrong");
        Assert.True(failures.IsEmpty, string.Join("\n\n", failures));
        Assert.Equal(total, rows.Count);
    }

    [Fact]
    public void KillsAtRandomMomentsNeverLeaveAHalfSave()
    {
        var rounds = ReadCount("JSONCOLDSTORE_KILL_ROUNDS", DefaultRandomKills);
        var store = Path.Combine(_root, "random");
        var random = new Random(Seed);
        var clock = Stopwatch.StartNew();
        var floor = 0;
        var hits = 0;
        _output.WriteLine($"seed {Seed}, {rounds} kills, 0 to 400 ms after the saving process is ready");

        for (var round = 1; round <= rounds; round++)
        {
            var delay = random.Next(0, 401);
            using var loop = Loop.Start(store, 0);
            loop.WaitForReady(StartTimeout);
            Thread.Sleep(delay);
            loop.Kill();

            var hit = SaveWasHit(store);
            var returned = Math.Max(floor, loop.LastReturned(0));
            var check = RunCheck(store, [0]);
            Assert.True(check.ExitCode == 0, $"round {round}: check failed after kill at {delay} ms\n{check.Output}");

            var number = check.NumberOf(0);
            Assert.True(number >= returned, $"round {round}: store holds {number}, the last returned was {returned}");
            if (hit)
                hits++;
            floor = number;
            _output.WriteLine($"round {round}: killed after {delay} ms, last returned {returned}, store {number}, save hit {hit}");
        }

        _output.WriteLine($"seed {Seed}: {rounds} kills, {hits} provably hit a save, final number {floor}, {clock.Elapsed.TotalSeconds:F0} s");
        Assert.True(hits > 0, "no kill hit a save, so the run shows nothing");
    }

    // A fresh copy of the seeded store, changed by a child process that has the library loaded.
    private (CheckResult Result, string[] Operations) ChangeUnderLibrary(
        string library, string seed, string name, bool transaction, int killAt)
    {
        var folder = Path.Combine(_root, name);
        var store = Path.Combine(folder, "store");
        CopyFolder(seed, store);
        var arm = Path.Combine(folder, "arm");
        var log = Path.Combine(folder, "operations");

        var info = StartInfo("accounts-change", store, arm, transaction ? "transaction" : "plain");
        info.Environment["LD_PRELOAD"] = library;
        // The end of the path only, so that it also matches a path the system gives back with links resolved.
        info.Environment["KS_DIR"] = Path.Combine(Path.GetFileName(_root), name, "store");
        info.Environment["KS_ARM"] = arm;
        info.Environment["KS_LOG"] = log;
        info.Environment["KS_AT"] = killAt.ToString(CultureInfo.InvariantCulture);

        var result = RunToEnd(info);
        return (result, File.Exists(log) ? File.ReadAllLines(log) : []);
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    private string CompileKillLibrary()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(AppContext.BaseDirectory, "KillBeforeFileOperation.c");
        var library = Path.Combine(_root, "killbeforefileoperation.so");
        var compiler = KillBeforeFileOperationTheoryAttribute.FindCompiler()!;
        var info = new ProcessStartInfo(compiler)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-shared", "-fPIC", "-O2", "-o", library, source, "-ldl" })
            info.ArgumentList.Add(argument);
        var compiled = RunToEnd(info);
        Assert.True(compiled.ExitCode == 0, compiler + " could not compile " + source + "\n" + compiled.Output);
        return library;
    }

    [GeneratedRegex(@"^(\d+) rename \S+ -> _transactions/pending/[0-9a-f]+\.json$")]
    private static partial Regex ManifestRename();
}

/// <summary>A theory that is skipped, with the reason, where a process can't be killed before a chosen file operation.</summary>
public sealed class KillBeforeFileOperationTheoryAttribute : TheoryAttribute
{
    public KillBeforeFileOperationTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "killing before a chosen file operation needs Linux (LD_PRELOAD)";
        else if (FindCompiler() is null)
            Skip = "killing before a chosen file operation needs a C compiler: none of CC, cc, gcc or clang was found";
    }

    internal static string? FindCompiler()
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return new[] { Environment.GetEnvironmentVariable("CC"), "cc", "gcc", "clang" }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .SelectMany(name => Path.IsPathRooted(name!) ? new[] { name! } : folders.Select(folder => Path.Combine(folder, name!)))
            .FirstOrDefault(File.Exists);
    }
}
