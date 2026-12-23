using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace JSONColdStore.Tests;

public sealed partial class JsonColdStoreKillTests : IDisposable
{
    private const int Seed = 20261221;
    private const int SetSpan = 100_000;
    private const int DefaultHits = 20;
    private const int DefaultTwoProcessHits = 5;
    private const int DefaultLimitMinutes = 5;
    private const int TwoProcessPauseMs = 100;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TraceWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SurvivorTimeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-kill-" + Guid.NewGuid().ToString("N"));

    public JsonColdStoreKillTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        // A killed process's handles are closed by the system, but a scanner may still hold a file for a moment.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    [Fact]
    public void KillingASavingProcessLeavesAConsistentStore()
    {
        var wanted = ReadCount("JSONCOLDSTORE_KILL_HITS", DefaultHits);
        var limit = ReadLimit();
        var store = Path.Combine(_root, "single");
        var random = new Random(Seed);
        var clock = Stopwatch.StartNew();
        var floor = 0;
        var hits = 0;
        var ahead = 0;
        var round = 0;
        _output.WriteLine($"seed {Seed}, wanted hits {wanted}, limit {limit.TotalMinutes:F0} min, kill after 0 to 150 ms");

        while (hits < wanted)
        {
            Assert.True(clock.Elapsed < limit, $"only {hits} of {wanted} kills hit a save in {round} rounds within {limit.TotalMinutes:F0} min");
            round++;
            var delay = random.Next(0, 151);
            using var loop = Loop.Start(store, 0);
            loop.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);
            loop.Kill();

            var hit = SaveWasHit(store);
            var returned = Math.Max(floor, loop.LastReturned(0));
            var check = RunCheck(store, [0]);
            Assert.True(check.ExitCode == 0, $"round {round}: check failed after kill at {delay} ms\n{check.Output}");

            var number = check.NumberOf(0);
            Assert.True(number >= returned, $"round {round}: store holds {number}, the last returned was {returned}");
            if (number > returned)
                ahead++;
            if (hit)
                hits++;
            floor = number;
            _output.WriteLine($"round {round}: killed after {delay} ms, last returned {returned}, store {number}, save hit {hit}");
        }

        _output.WriteLine($"rounds {round}, killed with a save in flight {hits}, committed but not yet reported {ahead}, final number {floor}, {clock.Elapsed.TotalSeconds:F0} s");
    }

    [Fact]
    public void KillingOneOfTwoSavingProcessesLeavesTheOtherSaving()
    {
        var wanted = ReadCount("JSONCOLDSTORE_KILL_HITS_TWO", DefaultTwoProcessHits);
        var limit = ReadLimit();
        var store = Path.Combine(_root, "double");
        var random = new Random(Seed);
        var clock = Stopwatch.StartNew();
        int[] floors = [0, 0];
        var hits = 0;
        var round = 0;
        _output.WriteLine($"seed {Seed}, wanted hits {wanted}, limit {limit.TotalMinutes:F0} min, two processes on one store, each waits {TwoProcessPauseMs} ms between saves, kill after 0 to 150 ms");

        while (hits < wanted)
        {
            Assert.True(clock.Elapsed < limit, $"only {hits} of {wanted} kills hit a save in {round} rounds within {limit.TotalMinutes:F0} min");
            round++;
            var delay = random.Next(0, 151);
            var victim = round % 2;
            var survivor = 1 - victim;
            using var first = Loop.Start(store, 0, TwoProcessPauseMs);
            using var second = Loop.Start(store, 1, TwoProcessPauseMs);
            Loop[] loops = [first, second];
            first.WaitForReturned(StartTimeout);
            second.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);

            // The victim's save is told from the survivor's by the rows it holds: a manifest lists its targets
            // and a staged file holds its rows, and each set has its own ids. Kill shortly after the victim's traces are seen; only what is on disk after the kill counts.
            if (WaitForTracesOf(store, victim, TraceWait))
                Thread.Sleep(random.Next(0, 16));

            loops[victim].Kill();
            var hit = TracesOf(store, victim);

            var before = loops[survivor].LastReturned(0);
            var advanced = loops[survivor].WaitForReturnedAfter(before, SurvivorTimeout);
            loops[survivor].Kill();
            Assert.True(advanced, $"round {round}: set {survivor} did not save again within {SurvivorTimeout.TotalSeconds:F0} s after set {victim} was killed");

            var check = RunCheck(store, [0, 1]);
            Assert.True(check.ExitCode == 0, $"round {round}: check failed after kill at {delay} ms\n{check.Output}");
            for (var set = 0; set < 2; set++)
            {
                var returned = Math.Max(floors[set], loops[set].LastReturned(0));
                var number = check.NumberOf(set);
                Assert.True(number >= returned, $"round {round}: set {set} holds {number}, the last returned was {returned}");
                floors[set] = number;
            }

            if (hit)
                hits++;
            _output.WriteLine($"round {round}: killed set {victim} after {delay} ms, set 0 at {floors[0]}, set 1 at {floors[1]}, victim left a save {hit}");
        }

        _output.WriteLine($"rounds {round}, killed with a save in flight {hits}, final numbers {floors[0]} and {floors[1]}, {clock.Elapsed.TotalSeconds:F0} s");
    }

    [Fact]
    public void TheCheckOutputIsReadWhateverTheLineEndings()
    {
        Assert.Equal(1, new CheckResult(0, "set 0 counters 10\nnumber 0 1\nconsistent").NumberOf(0));
        Assert.Equal(12, new CheckResult(0, JoinLines(["set 1 counters 10", "number 1 12", "consistent"])).NumberOf(1));
    }

    private static string JoinLines(IEnumerable<string> lines) => string.Join("\n", lines);

    private static int ReadCount(string name, int fallback)
    {
        var text = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(text) ? fallback : int.Parse(text, CultureInfo.InvariantCulture);
    }

    private static TimeSpan ReadLimit() =>
        TimeSpan.FromMinutes(ReadCount("JSONCOLDSTORE_KILL_MINUTES", DefaultLimitMinutes));

    private static bool SaveWasHit(string store)
    {
        var pending = Path.Combine(store, "_transactions", "pending");
        var staged = Path.Combine(store, "_transactions", "staged");
        return (Directory.Exists(pending) && Directory.GetFiles(pending).Length > 0)
            || (Directory.Exists(staged) && Directory.GetDirectories(staged).Length > 0);
    }

    private static bool WaitForTracesOf(string store, int set, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (TracesOf(store, set))
                return true;

            Thread.Sleep(1);
        }

        return false;
    }

    /// <summary>Whether a manifest or a staged folder of the given set's save is on disk.</summary>
    private static bool TracesOf(string store, int set)
    {
        var pending = Path.Combine(store, "_transactions", "pending");
        var staged = Path.Combine(store, "_transactions", "staged");
        try
        {
            if (Directory.Exists(pending))
            {
                foreach (var manifest in Directory.GetFiles(pending, "*.json"))
                {
                    using var document = JsonDocument.Parse(ReadShared(manifest));
                    foreach (var operation in document.RootElement.GetProperty("operations").EnumerateArray())
                    {
                        var target = operation.GetProperty("target").EnumerateArray().Select(e => e.GetString()).ToArray();
                        if (target.Length > 1 && target[^2] == "records" && SetOfRecordFile(target[^1]) == set)
                            return true;
                    }
                }
            }

            if (Directory.Exists(staged))
            {
                foreach (var file in Directory.GetFiles(staged, "*.json", SearchOption.AllDirectories))
                {
                    using var document = JsonDocument.Parse(ReadShared(file));
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("Kind", out _)
                        && document.RootElement.TryGetProperty("Id", out var id)
                        && id.GetInt32() / SetSpan == set)
                        return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            // A file the survivor is just moving or finishing is not the victim's trace.
        }

        return false;
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static int SetOfRecordFile(string? name) =>
        int.TryParse(Path.GetFileNameWithoutExtension(name), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id / SetSpan : -1;

    private static string AppPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "JSONColdStore.CrashApp.dll");
        Assert.True(File.Exists(path), "The crash app was not built next to the tests: " + path);
        return path;
    }

    private static ProcessStartInfo StartInfo(params string[] arguments)
    {
        var published = Environment.GetEnvironmentVariable("JSONCOLDSTORE_CRASH_APP");
        var info = new ProcessStartInfo(string.IsNullOrEmpty(published) ? "dotnet" : published)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (string.IsNullOrEmpty(published))
        {
            info.ArgumentList.Add("exec");
            info.ArgumentList.Add(AppPath());
        }
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    private static CheckResult RunCheck(string store, int[] sets)
    {
        return RunToEnd(StartInfo(["check", store, .. sets.Select(s => s.ToString(CultureInfo.InvariantCulture))]));
    }

    private static CheckResult RunToEnd(ProcessStartInfo info)
    {
        using var process = new Process { StartInfo = info };
        var lines = new List<string>();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (lines)
                    lines.Add(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (lines)
                    lines.Add("stderr: " + e.Data);
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(CheckTimeout))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            Assert.Fail("The child process did not finish within " + CheckTimeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + " s.");
        }

        process.WaitForExit();
        lock (lines)
            return new CheckResult(process.ExitCode, JoinLines(lines));
    }

    private sealed record CheckResult(int ExitCode, string Output)
    {
        public int NumberOf(int set)
        {
            var match = Regex.Match(Output, $@"^number {set} (\d+)$", RegexOptions.Multiline);
            Assert.True(match.Success, "The check printed no number for set " + set + "\n" + Output);
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
    }

    private sealed class Loop : IDisposable
    {
        private readonly Process _process;
        private readonly List<string> _lines = [];

        private Loop(Process process)
        {
            _process = process;
        }

        public static Loop Start(string store, int set, int pause = 0)
        {
            var process = new Process { StartInfo = StartInfo("loop", store, set.ToString(CultureInfo.InvariantCulture), pause.ToString(CultureInfo.InvariantCulture)) };
            var loop = new Loop(process);
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    lock (loop._lines)
                    {
                        loop._lines.Add(e.Data);
                        Monitor.PulseAll(loop._lines);
                    }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    lock (loop._lines)
                    {
                        loop._lines.Add("stderr: " + e.Data);
                        Monitor.PulseAll(loop._lines);
                    }
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return loop;
        }

        public void WaitForReturned(TimeSpan timeout)
        {
            Assert.True(WaitForReturnedAfter(0, timeout), "The saving process printed no 'returned' line within " + timeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + " s." + "\n" + Output());
        }

        public void WaitForReady(TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            lock (_lines)
            {
                while (!_lines.Contains("ready"))
                {
                    var left = timeout - deadline.Elapsed;
                    Assert.True(left > TimeSpan.Zero && !_process.HasExited, "The saving process did not get ready.\n" + JoinLines(_lines));
                    Monitor.Wait(_lines, left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200));
                }
            }
        }

        public bool WaitForReturnedAfter(int number, TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            lock (_lines)
            {
                while (LastReturnedLocked() <= number)
                {
                    var left = timeout - deadline.Elapsed;
                    if (left <= TimeSpan.Zero || _process.HasExited)
                        return false;
                    Monitor.Wait(_lines, left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200));
                }

                return true;
            }
        }

        public int LastReturned(int fallback)
        {
            lock (_lines)
                return Math.Max(fallback, LastReturnedLocked());
        }

        public void Kill()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public void Dispose()
        {
            try
            {
                Kill();
            }
            catch (InvalidOperationException)
            {
            }

            _process.Dispose();
        }

        private string Output()
        {
            lock (_lines)
                return JoinLines(_lines);
        }

        private int LastReturnedLocked()
        {
            var last = 0;
            foreach (var line in _lines)
            {
                var match = ReturnedLine().Match(line);
                if (match.Success)
                    last = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            }

            return last;
        }
    }

    [GeneratedRegex(@"^returned (\d+)$")]
    private static partial Regex ReturnedLine();
}
