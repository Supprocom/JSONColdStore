using JSONColdStore.Tests.FilterTable;

namespace JSONColdStore.Tests;

// Every property type the library can store, as a plain property, as an indexed one and as the primary key,
// against every filter shape (==, !=, ordering, Contains, combined filters, null) with Where, Count, Any, First,
// ExecuteUpdate and OrderBy; the answer of Microsoft's InMemory provider is the right one. A refusal is fine,
// rows that differ in silence are not. The cells are in FilterTable/FilterTable.Generated.cs.
public sealed class JsonColdStoreFilterTableTests
{
    [Fact]
    public void NoCellReturnsWrongRowsInSilence()
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "table-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var wrong = new List<string>();
        var cells = 0;
        try
        {
            // The types run beside each other, each in a folder of its own; the cells are looked at in the table's order.
            var specs = FilterTableSpecs.All()
                .Where(spec => !spec.Name.StartsWith("conv:", StringComparison.Ordinal))
                .ToArray();
            var ran = new Cell[specs.Length][];
            Parallel.For(0, specs.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
            {
                var own = Path.Combine(root, "type" + index);
                Directory.CreateDirectory(own);
                ran[index] = [.. specs[index].Run(own, ["plain", "index", "key"])];
            });

            foreach (var cell in ran.SelectMany(type => type))
            {
                cells++;
                if (cell.Verdict is "WRONG" or "Error")
                    wrong.Add($"{cell.Type} / {cell.Mode} / {cell.Case} / {cell.Terminal}: {cell.Verdict} {cell.Detail}");
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Assert.True(cells > 10000, $"only {cells} cells ran");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cells} cells are wrong:\n" + string.Join("\n", wrong.Take(60)));
    }
}
