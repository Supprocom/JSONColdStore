using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace JSONColdStore.Tests;

public sealed partial class JsonColdStoreKillTests : IDisposable
{
    private const int Seed = 20261221;
    private const int DefaultRounds = 40;
    private const int TwoProcessRounds = 10;
    private const int TwoProcessPauseMs = 100;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(3);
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
        var rounds = ReadRounds();
        var store = Path.Combine(_root, "single");
        var random = new Random(Seed);
        var floor = 0;
        var hits = 0;
        var ahead = 0;
        _output.WriteLine($"seed {Seed}, rounds {rounds}, kill after 0 to 150 ms");

        for (var round = 1; round <= rounds; round++)
        {
            var delay = random.Next(0, 151);
            using var loop = Loop.Start(store, 0);
            loop.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);
            loop.Kill();

            var hit = SaveWasHit(store);
            var returned = Math.Max(floor, loop.LastReturned(0));
            var check = RunCheck(store, [0]);
            Assert.True(check.ExitCode == 0, $"round {round}: check failed after kill at {delay} ms{Environment.NewLine}{check.Output}");

            var number = check.NumberOf(0);
            Assert.True(number >= returned, $"round {round}: store holds {number}, the last returned was {returned}");
            if (number > returned)
                ahead++;
            if (hit)
                hits++;
            floor = number;
            _output.WriteLine($"round {round}: killed after {delay} ms, last returned {returned}, store {number}, save hit {hit}");
        }

        _output.WriteLine($"rounds {rounds}, killed with a save in flight {hits}, committed but not yet reported {ahead}, final number {floor}");
        Assert.True(hits > 0, "no round killed the process while a save was in flight");
    }

    [Fact]
    public void KillingOneOfTwoSavingProcessesLeavesTheOtherSaving()
    {
        var store = Path.Combine(_root, "double");
        var random = new Random(Seed);
        int[] floors = [0, 0];
        var hits = 0;
        _output.WriteLine($"seed {Seed}, rounds {TwoProcessRounds}, two processes on one store, each waits {TwoProcessPauseMs} ms between saves, kill after 0 to 150 ms");

        for (var round = 1; round <= TwoProcessRounds; round++)
        {
            var delay = random.Next(0, 151);
            var victim = round % 2;
            var survivor = 1 - victim;
            using var first = Loop.Start(store, 0, TwoProcessPauseMs);
            using var second = Loop.Start(store, 1, TwoProcessPauseMs);
            Loop[] loops = [first, second];
            first.WaitForReturned(StartTimeout);
            second.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);
            loops[victim].Kill();

            var before = loops[survivor].LastReturned(0);
            var advanced = loops[survivor].WaitForReturnedAfter(before, SurvivorTimeout);
            loops[survivor].Kill();
            Assert.True(advanced, $"round {round}: set {survivor} did not save again within {SurvivorTimeout.TotalSeconds:F0} s after set {victim} was killed");

            var hit = SaveWasHit(store);
            var check = RunCheck(store, [0, 1]);
            Assert.True(check.ExitCode == 0, $"round {round}: check failed after kill at {delay} ms{Environment.NewLine}{check.Output}");
            for (var set = 0; set < 2; set++)
            {
                var returned = Math.Max(floors[set], loops[set].LastReturned(0));
                var number = check.NumberOf(set);
                Assert.True(number >= returned, $"round {round}: set {set} holds {number}, the last returned was {returned}");
                floors[set] = number;
            }

            if (hit)
                hits++;
            _output.WriteLine($"round {round}: killed set {victim} after {delay} ms, set 0 at {floors[0]}, set 1 at {floors[1]}, save hit {hit}");
        }

        _output.WriteLine($"rounds {TwoProcessRounds}, killed with a save in flight {hits}, final numbers {floors[0]} and {floors[1]}");
    }

    private static int ReadRounds()
    {
        var text = Environment.GetEnvironmentVariable("JSONCOLDSTORE_KILL_ROUNDS");
        if (string.IsNullOrWhiteSpace(text))
            return DefaultRounds;

        return int.Parse(text, CultureInfo.InvariantCulture);
    }

    private static bool SaveWasHit(string store)
    {
        var pending = Path.Combine(store, "_transactions", "pending");
        var staged = Path.Combine(store, "_transactions", "staged");
        return (Directory.Exists(pending) && Directory.GetFiles(pending).Length > 0)
            || (Directory.Exists(staged) && Directory.GetDirectories(staged).Length > 0);
    }

    private static string AppPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "JSONColdStore.CrashApp.dll");
        Assert.True(File.Exists(path), "The crash app was not built next to the tests: " + path);
        return path;
    }

    private static ProcessStartInfo StartInfo(params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("exec");
        info.ArgumentList.Add(AppPath());
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    private static CheckResult RunCheck(string store, int[] sets)
    {
        using var process = new Process { StartInfo = StartInfo(["check", store, .. sets.Select(s => s.ToString(CultureInfo.InvariantCulture))]) };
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
            Assert.Fail("The check did not finish within " + CheckTimeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + " s.");
        }

        process.WaitForExit();
        lock (lines)
            return new CheckResult(process.ExitCode, string.Join(Environment.NewLine, lines));
    }

    private sealed record CheckResult(int ExitCode, string Output)
    {
        public int NumberOf(int set)
        {
            var match = Regex.Match(Output, $@"^number {set} (\d+)$", RegexOptions.Multiline);
            Assert.True(match.Success, "The check printed no number for set " + set + Environment.NewLine + Output);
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
            Assert.True(WaitForReturnedAfter(0, timeout), "The saving process printed no 'returned' line within " + timeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + " s." + Environment.NewLine + Output());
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
                return string.Join(Environment.NewLine, _lines);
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
