namespace JSONColdStore.Tests;

// A store that several tests or stopping points start from is built once and copied. Each copy is in a folder of its
// own, and nothing writes to the built one again.
internal static class JsonColdStoreStoreCopies
{
    internal static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    // Runs the points from first to last beside each other, four at a time; a failure names its point.
    internal static Task AtPointsAsync(int first, int last, Func<int, Task> run) =>
        Parallel.ForEachAsync(
            Enumerable.Range(first, last - first + 1),
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (point, _) =>
            {
                try
                {
                    await run(point);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Stopping point {point} of {last}: {exception.Message}", exception);
                }
            });
}
