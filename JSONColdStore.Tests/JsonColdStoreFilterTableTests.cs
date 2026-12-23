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
            foreach (var spec in FilterTableSpecs.All())
            {
                // A property with such a value converter is refused, see JsonColdStoreRefusedConverterTests.
                if (spec.Name.StartsWith("conv:", StringComparison.Ordinal))
                    continue;

                foreach (var cell in spec.Run(root, ["plain", "index", "key"]))
                {
                    cells++;
                    // A text key cannot be empty, so filtering such a key for "" stops with an error instead of returning rows.
                    var emptyKey = cell is { Type: "string", Mode: "key", Verdict: "Error", Detail: "InvalidOperationException: The JSONColdStore primary key 'V' cannot be empty." };
                    if (cell.Verdict is "WRONG" or "Error" && !emptyKey)
                        wrong.Add($"{cell.Type} / {cell.Mode} / {cell.Case} / {cell.Terminal}: {cell.Verdict} {cell.Detail}");
                }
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
