using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using JSONColdStore.CrashApp;
using JSONColdStore.Storage;
using Xunit.Abstractions;

namespace JSONColdStore.Tests;

public abstract partial class JsonColdStoreKillTestBase : IDisposable
{
    protected const int Seed = 20261221;
    protected const int SetSpan = 100_000;
    protected const int DefaultHits = 20;
    protected const int DefaultTwoProcessHits = 5;
    protected const int DefaultLimitMinutes = 5;
    protected const int TwoProcessPauseMs = 100;
    protected static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    protected static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(3);
    protected static readonly TimeSpan TraceWait = TimeSpan.FromSeconds(2);
    protected static readonly TimeSpan SurvivorTimeout = TimeSpan.FromSeconds(60);

    protected readonly ITestOutputHelper _output;
    protected readonly string _root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-kill-" + Guid.NewGuid().ToString("N"));

    protected JsonColdStoreKillTestBase(ITestOutputHelper output)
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

    /// <summary>The stores that the longer runs use beside each other, each with its own seed and processes.</summary>
    protected const int Stores = 4;

    protected static int Share(int total, int store, int stores = Stores) => total / stores + (store < total % stores ? 1 : 0);

    protected static T[] Beside<T>(Func<int, T> run, int stores = Stores) =>
        Task.WhenAll(Enumerable.Range(0, stores).Select(store => Task.Factory.StartNew(
            () => run(store), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)))
            .GetAwaiter().GetResult();

    protected static string JoinLines(IEnumerable<string> lines) => string.Join("\n", lines);

    protected static int ReadCount(string name, int fallback)
    {
        var text = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(text) ? fallback : int.Parse(text, CultureInfo.InvariantCulture);
    }

    protected static TimeSpan ReadLimit() =>
        TimeSpan.FromMinutes(ReadCount("JSONCOLDSTORE_KILL_MINUTES", DefaultLimitMinutes));

    protected static bool SaveWasHit(string store)
    {
        var pending = Path.Combine(store, "_transactions", "pending");
        var staged = Path.Combine(store, "_transactions", "staged");
        try
        {
            return (Directory.Exists(pending) && Directory.GetFiles(pending).Length > 0)
                || (Directory.Exists(staged) && Directory.GetDirectories(staged).Length > 0);
        }
        catch (DirectoryNotFoundException)
        {
            // Removed between the two looks, by a process that still runs.
            return false;
        }
    }

    protected static bool WaitFor(Func<bool> traces, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (traces())
                return true;

            Thread.Sleep(1);
        }

        return false;
    }

    /// <summary>
    /// Leaves the saving process stopped in the middle of a save, for the caller to kill. A save can be over before
    /// a kill that follows its traces arrives. So the process is stopped first and the disk looked at again: a
    /// stopped process changes nothing, so what is there is what a kill at that moment leaves. Without a trace it
    /// goes on until the next save. After <see cref="TraceWait"/> it is left as it is. Not on Windows, which has no
    /// signal to stop a process.
    /// </summary>
    protected static void StopInASave(Loop loop, Func<bool> traces, Random random)
    {
        var clock = Stopwatch.StartNew();
        while (WaitFor(traces, TraceWait - clock.Elapsed))
        {
            Thread.Sleep(random.Next(0, 16));
            loop.Suspend();
            if (traces())
                return;

            loop.Resume();
        }
    }

    /// <summary>Whether a manifest or a staged folder of the given set's save is on disk.</summary>
    protected static bool TracesOf(string store, int set)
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

    protected static ProcessStartInfo StartInfo(params string[] arguments)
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

    protected static CheckResult RunCheck(string store, int[] sets) =>
        RunCheckHere(store, () => StoreChecks.CheckAsync(store, sets));

    /// <summary>
    /// Runs a check in this process. What the library keeps per store path is dropped first, so that nothing is
    /// answered from memory: the listed record ids, the record hashes and the watch for changed record files.
    /// </summary>
    protected static CheckResult RunCheckHere(string store, Func<Task<(int ExitCode, string Output)>> check)
    {
        var folder = Path.GetFullPath(store);
        foreach (var (type, name) in new[] { (typeof(JsonColdStoreRecordStore), "ListedRecordIds"), (typeof(JsonColdStoreHeads), "Kept") })
        {
            var kept = (IDictionary)Kept(type, name);
            foreach (var key in kept.Keys.Cast<object>().Where(key => key.ToString()!.Contains(folder, StringComparison.Ordinal)).ToArray())
                kept.Remove(key);
        }

        var watches = (IDictionary)Kept(typeof(JsonColdStoreRecordWatch), "Stores");
        foreach (var watched in watches.Keys.Cast<string>().Where(key => key.StartsWith(folder, StringComparison.Ordinal)).ToArray())
            JsonColdStoreRecordWatch.Forget(watched);

        var (code, output) = Task.Run(check).WaitAsync(CheckTimeout).GetAwaiter().GetResult();
        return new CheckResult(code, output);

        static object Kept(Type type, string name) =>
            type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                ?? throw new InvalidOperationException(type.Name + " has no " + name + " any more");
    }

    protected static CheckResult RunToEnd(ProcessStartInfo info)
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
            process.Kill();
            process.WaitForExit();
            Assert.Fail("The child process did not finish within " + CheckTimeout.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) + " s.");
        }

        process.WaitForExit();
        lock (lines)
            return new CheckResult(process.ExitCode, JoinLines(lines));
    }

    protected sealed record CheckResult(int ExitCode, string Output)
    {
        public int NumberOf(int set)
        {
            var match = Regex.Match(Output, $@"^number {set} (\d+)$", RegexOptions.Multiline);
            Assert.True(match.Success, "The check printed no number for set " + set + "\n" + Output);
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
    }

    protected sealed class Loop : IDisposable
    {
        private readonly Process _process;
        private readonly List<string> _lines = [];

        private Loop(Process process)
        {
            _process = process;
        }

        // Starts a process that warms up and then waits: it touches the store only after Go.
        public static Loop StartWaiting(string store, int set, int pause, string warmUp)
        {
            var info = StartInfo("loop", store, set.ToString(CultureInfo.InvariantCulture), pause.ToString(CultureInfo.InvariantCulture), warmUp);
            info.RedirectStandardInput = true;
            var process = new Process { StartInfo = info };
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

        public void Go()
        {
            WaitForLine("warm", StartTimeout);
            _process.StandardInput.WriteLine("go");
            _process.StandardInput.Flush();
        }

        public void WaitForReady(TimeSpan timeout) => WaitForLine("ready", timeout);

        private void WaitForLine(string line, TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            lock (_lines)
            {
                while (!_lines.Contains(line))
                {
                    var left = timeout - deadline.Elapsed;
                    Assert.True(left > TimeSpan.Zero && !_process.HasExited, "The saving process printed no '" + line + "'.\n" + JoinLines(_lines));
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

        // Returns once no thread of the process runs any more: the signal alone only asks for that.
        public void Suspend()
        {
            Send(OperatingSystem.IsMacOS() ? 17 : 19);
            var clock = Stopwatch.StartNew();
            while (!IsStopped())
            {
                Assert.True(clock.Elapsed < SurvivorTimeout, "The saving process did not stop.\n" + Output());
                Thread.Sleep(1);
            }
        }

        public void Resume() => Send(OperatingSystem.IsMacOS() ? 19 : 18);

        private void Send(int signal) =>
            Assert.True(SendSignal(_process.Id, signal) == 0, $"signal {signal} was not sent: error {Marshal.GetLastPInvokeError()}");

        private bool IsStopped()
        {
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    // The state follows the name, which stands in parentheses: T is stopped, Z and X have ended.
                    return Directory.GetDirectories($"/proc/{_process.Id}/task")
                        .Select(thread => File.ReadAllText(Path.Combine(thread, "stat")))
                        .All(stat => "TtZX".Contains(stat[stat.LastIndexOf(')') + 2], StringComparison.Ordinal));
                }
                catch (IOException)
                {
                    return false;
                }
            }

            var info = new ProcessStartInfo("ps") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in new[] { "-o", "state=", "-p", _process.Id.ToString(CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(argument);
            using var ps = Process.Start(info)!;
            var state = ps.StandardOutput.ReadToEnd().TrimStart();
            ps.WaitForExit();
            return state.StartsWith('T') || state.StartsWith('Z');
        }

        public void Kill()
        {
            if (!_process.HasExited)
                // The saving program starts no other program. Wine gives start times that .NET cannot read, and it reads them for a tree.
                _process.Kill();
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

    /// <summary>The saving processes of one store and set. The next one is started ahead of the round that uses it.</summary>
    protected sealed class Savers(string store, int set, int pause, string warmUpRoot) : IDisposable
    {
        private Loop? _next;

        public void Prepare() =>
            _next ??= Loop.StartWaiting(store, set, pause, Path.Combine(warmUpRoot, "warm-" + Guid.NewGuid().ToString("N")[..8]));

        public Loop Go()
        {
            Prepare();
            var loop = _next!;
            _next = null;
            loop.Go();
            return loop;
        }

        public void Dispose() => _next?.Dispose();
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int process, int signal);

    [GeneratedRegex(@"^returned (\d+)$")]
    private static partial Regex ReturnedLine();
}
