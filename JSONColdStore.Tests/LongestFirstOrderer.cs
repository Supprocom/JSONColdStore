using Xunit.Abstractions;

[assembly: TestCollectionOrderer("JSONColdStore.Tests.LongestFirstOrderer", "JSONColdStore.Tests")]

namespace JSONColdStore.Tests;

// The longest classes start first, so that none of them starts late and is waited for alone at the end of a run.
public sealed class LongestFirstOrderer : ITestCollectionOrderer
{
    private static readonly Type[] Longest =
    [
        typeof(JsonColdStoreFilterTableTests),
        typeof(JsonColdStoreAddedKeyParallelWriterTests),
        typeof(JsonColdStoreAddedKeyParallelWriterTests.Part2),
        typeof(JsonColdStoreAddedKeyParallelWriterTests.Part3),
        typeof(JsonColdStoreDbContextOptionsBuilderExtensionsTests),
        typeof(JsonColdStoreKeyedJournalCancellationTests),
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(Rank);

    // A class that is not listed comes after all that are.
    private static int Rank(ITestCollection collection)
    {
        var place = Array.FindIndex(
            Longest,
            type => collection.DisplayName.EndsWith(" " + type.FullName, StringComparison.Ordinal));
        return place < 0 ? Longest.Length : place;
    }
}
