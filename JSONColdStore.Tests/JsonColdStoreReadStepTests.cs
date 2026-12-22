using System.Text.Json;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreReadStepTests
{
    private static readonly string[] SaveSteps =
    [
        "manifest written",
        "record 1 applied",
        "record 2 applied",
        "counter raised",
        "manifest removed",
    ];

    // The reader has six places where a save can happen: before it starts, after its first count,
    // after its first look at pending saves, in the middle of the read, after the read, and between its
    // two final looks. The five steps of a save happen in a fixed order, so an interleaving is how many of
    // them have happened by each place; every such way is tried (462 of them).
    private const int Places = 6;

    [Fact]
    public async Task AReadReturnsAllOldOrAllNewValuesWhicheverWayASaveFallsBetweenItsSteps()
    {
        var failures = new List<string>();
        var cases = 0;
        foreach (var done in Interleavings(Places, SaveSteps.Length))
        {
            cases++;
            var outcome = await RunAsync(done);
            if (outcome.First != outcome.Second)
                failures.Add($"{string.Join(" | ", outcome.Log)} => read {outcome.First}/{outcome.Second}");
        }

        Assert.Equal(462, cases);
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases} interleavings returned old and new values together:\n"
            + string.Join("\n", failures.Take(6)));
    }

    // done[i] is how many save steps have happened once place i is reached; it never decreases.
    private static IEnumerable<int[]> Interleavings(int places, int steps)
    {
        var done = new int[places];
        return Fill(0, 0);

        IEnumerable<int[]> Fill(int place, int atLeast)
        {
            if (place == places)
            {
                yield return (int[])done.Clone();
                yield break;
            }

            for (var count = atLeast; count <= steps; count++)
            {
                done[place] = count;
                foreach (var result in Fill(place + 1, count))
                    yield return result;
            }
        }
    }

    private static async Task<(string First, string Second, List<string> Log)> RunAsync(int[] done)
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-readstep-tests", Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "1.txt"), "old");
        File.WriteAllText(Path.Combine(data, "2.txt"), "old");
        var options = new JsonColdStoreOptionsBuilder(root).UseFsyncOnWrite(false).Build();
        var manifest = Path.Combine(root, "_transactions", "pending", "save.json");

        // The save at work is a real writer's: it holds the writer lock until its manifest is gone, and its
        // manifest is a complete one that a replay could apply (the staged files hold the new values).
        JsonColdStoreDatabaseLock? writerLock = await JsonColdStoreDatabaseLock.AcquireAsync(options, CancellationToken.None);
        var journalId = Guid.NewGuid();
        var stagedDirectory = Path.Combine(root, "_transactions", "staged", journalId.ToString("N"));
        Directory.CreateDirectory(stagedDirectory);
        File.WriteAllText(Path.Combine(stagedDirectory, "0.txt"), "new");
        File.WriteAllText(Path.Combine(stagedDirectory, "1.txt"), "new");
        var manifestJson = JsonSerializer.Serialize(
            new JsonColdStoreJournalManifest(
                journalId,
                DateTimeOffset.UtcNow,
                [
                    new JsonColdStoreJournalOperation(
                        JsonColdStoreJournal.PublishAction,
                        ["data", "1.txt"],
                        ["_transactions", "staged", journalId.ToString("N"), "0.txt"]),
                    new JsonColdStoreJournalOperation(
                        JsonColdStoreJournal.PublishAction,
                        ["data", "2.txt"],
                        ["_transactions", "staged", journalId.ToString("N"), "1.txt"]),
                ]),
            JsonSerializerOptions.Web);
        var log = new List<string>();
        var performed = 0;

        void Save(int upTo)
        {
            for (; performed < upTo; performed++)
            {
                log.Add("save: " + SaveSteps[performed]);
                switch (performed)
                {
                    case 0:
                        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
                        File.WriteAllText(manifest, manifestJson);
                        break;
                    case 1:
                        File.WriteAllText(Path.Combine(data, "1.txt"), "new");
                        break;
                    case 2:
                        File.WriteAllText(Path.Combine(data, "2.txt"), "new");
                        break;
                    case 3:
                        JsonColdStoreCommitSequence.IncrementAsync(options, CancellationToken.None).GetAwaiter().GetResult();
                        break;
                    default:
                        File.Delete(manifest);
                        writerLock?.Dispose();
                        writerLock = null;
                        break;
                }
            }
        }

        var place = 0;
        void ReachPlace(string name)
        {
            log.Add("reader: " + name);
            // After the first attempt the save simply finishes, so a retry or a wait can end.
            Save(place < Places ? done[place] : SaveSteps.Length);
            place++;
        }

        Save(done[place++]);
        var result = await JsonColdStoreCommitSequence.ReadConsistentAsync(
            options,
            _ =>
            {
                var first = File.ReadAllText(Path.Combine(data, "1.txt"));
                ReachPlace("read first file");
                var second = File.ReadAllText(Path.Combine(data, "2.txt"));
                return Task.FromResult((first, second));
            },
            step => ReachPlace(step.ToString()),
            CancellationToken.None);
        writerLock?.Dispose();
        return (result.first, result.second, log);
    }
}
