using System.Diagnostics;
using Xunit.Abstractions;

namespace JSONColdStore.Tests;

// Each of the slow process-kill runs is a class of its own, so that they run beside each other.

public sealed class JsonColdStoreKillBeforePlainSaveTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillBeforePlainSaveTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [KillBeforeFileOperationTheory]
    [InlineData(false)]
    public void AKillBeforeAnyFileOperationOfASaveLeavesAllOldOrAllNewData(bool transaction) =>
        KillBeforeEveryFileOperation(transaction);
}

public sealed class JsonColdStoreKillBeforeTransactionSaveTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillBeforeTransactionSaveTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [KillBeforeFileOperationTheory]
    [InlineData(true)]
    public void AKillBeforeAnyFileOperationOfASaveLeavesAllOldOrAllNewData(bool transaction) =>
        KillBeforeEveryFileOperation(transaction);
}

public sealed class JsonColdStoreKillAtRandomMomentsTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillAtRandomMomentsTests(ITestOutputHelper output)
        : base(output)
    {
    }

    private const int DefaultRandomKills = 200;

    // These kills wait more than they compute, so twice as many stores run beside each other as elsewhere.
    private const int RandomStores = 8;

    [Fact]
    public void KillsAtRandomMomentsNeverLeaveAHalfSave()
    {
        var rounds = ReadCount("JSONCOLDSTORE_KILL_ROUNDS", DefaultRandomKills);
        var clock = Stopwatch.StartNew();
        _output.WriteLine($"{rounds} kills over {RandomStores} stores, 0 to 400 ms after the saving process is ready");
        var hits = Beside(index => Kill(index, Share(rounds, index, RandomStores)), RandomStores).Sum();
        _output.WriteLine($"{rounds} kills, {hits} provably hit a save, {clock.Elapsed.TotalSeconds:F0} s");
        Assert.True(hits > 0, "no kill hit a save, so the run shows nothing");
    }

    // The kills of one store, one after another. Returns how many of them hit a save.
    private int Kill(int index, int rounds)
    {
        var seed = Seed + index;
        var store = Path.Combine(_root, "random" + index);
        var random = new Random(seed);
        var floor = 0;
        var hits = 0;
        using var savers = new Savers(store, 0, 0, _root);

        for (var round = 1; round <= rounds; round++)
        {
            var delay = random.Next(0, 401);
            using var loop = savers.Go();
            loop.WaitForReady(StartTimeout);
            Thread.Sleep(delay);
            loop.Kill();

            var hit = SaveWasHit(store);
            var returned = Math.Max(floor, loop.LastReturned(0));
            if (round < rounds)
                savers.Prepare();
            var check = RunCheck(store, [0]);
            Assert.True(check.ExitCode == 0, $"store {index}, round {round}: check failed after kill at {delay} ms\n{check.Output}");

            var number = check.NumberOf(0);
            Assert.True(number >= returned, $"store {index}, round {round}: store holds {number}, the last returned was {returned}");
            if (hit)
                hits++;
            floor = number;
            _output.WriteLine($"store {index}, round {round}: killed after {delay} ms, last returned {returned}, store {number}, save hit {hit}");
        }

        _output.WriteLine($"store {index}, seed {seed}: {rounds} kills, {hits} provably hit a save, final number {floor}");
        return hits;
    }
}

public sealed class JsonColdStoreKillSavingProcessTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillSavingProcessTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void KillingASavingProcessLeavesAConsistentStore()
    {
        var wanted = ReadCount("JSONCOLDSTORE_KILL_HITS", DefaultHits);
        var limit = ReadLimit();
        var clock = Stopwatch.StartNew();
        _output.WriteLine($"wanted hits {wanted} over {Stores} stores, limit {limit.TotalMinutes:F0} min, kill after 0 to 150 ms");
        var runs = Beside(index => Kill(index, Share(wanted, index), limit));
        _output.WriteLine($"rounds {runs.Sum(run => run.Rounds)}, killed with a save in flight {runs.Sum(run => run.Hits)}, committed but not yet reported {runs.Sum(run => run.Ahead)}, {clock.Elapsed.TotalSeconds:F0} s");
    }

    // The kills of one store, one after another, until the wanted number of them hit a save.
    private (int Rounds, int Hits, int Ahead) Kill(int index, int wanted, TimeSpan limit)
    {
        var store = Path.Combine(_root, "single" + index);
        var random = new Random(Seed + index);
        var clock = Stopwatch.StartNew();
        var floor = 0;
        var hits = 0;
        var ahead = 0;
        var round = 0;
        using var savers = new Savers(store, 0, 0, _root);
        _output.WriteLine($"store {index}: seed {Seed + index}, wanted hits {wanted}");

        while (hits < wanted)
        {
            Assert.True(clock.Elapsed < limit, $"store {index}: only {hits} of {wanted} kills hit a save in {round} rounds within {limit.TotalMinutes:F0} min");
            round++;
            var delay = random.Next(0, 151);
            using var loop = savers.Go();
            loop.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);
            if (!OperatingSystem.IsWindows())
                StopInASave(loop, () => SaveWasHit(store), random);
            loop.Kill();

            var hit = SaveWasHit(store);
            var returned = Math.Max(floor, loop.LastReturned(0));
            savers.Prepare();
            var check = RunCheck(store, [0]);
            Assert.True(check.ExitCode == 0, $"store {index}, round {round}: check failed after kill at {delay} ms\n{check.Output}");

            var number = check.NumberOf(0);
            Assert.True(number >= returned, $"store {index}, round {round}: store holds {number}, the last returned was {returned}");
            if (number > returned)
                ahead++;
            if (hit)
                hits++;
            floor = number;
            _output.WriteLine($"store {index}, round {round}: killed after {delay} ms, last returned {returned}, store {number}, save hit {hit}");
        }

        _output.WriteLine($"store {index}: rounds {round}, hits {hits}, final number {floor}");
        return (round, hits, ahead);
    }
}

public sealed class JsonColdStoreKillOneOfTwoProcessesTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillOneOfTwoProcessesTests(ITestOutputHelper output)
        : base(output)
    {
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
        using var saversOfFirst = new Savers(store, 0, TwoProcessPauseMs, _root);
        using var saversOfSecond = new Savers(store, 1, TwoProcessPauseMs, _root);
        saversOfFirst.Prepare();
        saversOfSecond.Prepare();
        _output.WriteLine($"seed {Seed}, wanted hits {wanted}, limit {limit.TotalMinutes:F0} min, two processes on one store, each waits {TwoProcessPauseMs} ms between saves, kill after 0 to 150 ms");

        while (hits < wanted)
        {
            Assert.True(clock.Elapsed < limit, $"only {hits} of {wanted} kills hit a save in {round} rounds within {limit.TotalMinutes:F0} min");
            round++;
            var delay = random.Next(0, 151);
            var victim = round % 2;
            var survivor = 1 - victim;
            using var first = saversOfFirst.Go();
            using var second = saversOfSecond.Go();
            Loop[] loops = [first, second];
            first.WaitForReturned(StartTimeout);
            second.WaitForReturned(StartTimeout);
            Thread.Sleep(delay);

            // The victim's save is told from the survivor's by the rows it holds: a manifest lists its targets
            // and a staged file holds its rows, and each set has its own ids. Kill shortly after the victim's traces are seen (see StopInASave); only what is on disk after the kill counts.
            if (!OperatingSystem.IsWindows())
                StopInASave(loops[victim], () => TracesOf(store, victim), random);
            else if (WaitFor(() => TracesOf(store, victim), TraceWait))
                Thread.Sleep(random.Next(0, 16));

            loops[victim].Kill();
            var hit = TracesOf(store, victim);

            var before = loops[survivor].LastReturned(0);
            var advanced = loops[survivor].WaitForReturnedAfter(before, SurvivorTimeout);
            loops[survivor].Kill();
            Assert.True(advanced, $"round {round}: set {survivor} did not save again within {SurvivorTimeout.TotalSeconds:F0} s after set {victim} was killed");

            saversOfFirst.Prepare();
            saversOfSecond.Prepare();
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
}

public sealed class JsonColdStoreKillTests : JsonColdStoreKillTestBase
{
    public JsonColdStoreKillTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void TheCheckOutputIsReadWhateverTheLineEndings()
    {
        Assert.Equal(1, new CheckResult(0, "set 0 counters 10\nnumber 0 1\nconsistent").NumberOf(0));
        Assert.Equal(12, new CheckResult(0, JoinLines(["set 1 counters 10", "number 1 12", "consistent"])).NumberOf(1));
    }
}
