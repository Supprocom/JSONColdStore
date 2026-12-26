using JSONColdStore.Tests.FilterTable;

namespace JSONColdStore.Tests;

// Every property type the library can store (and its nullable form), as a plain property, as an indexed one and
// as the primary key, against every filter shape (==, !=, ordering, Contains, combined filters, null) with Where,
// Count, Any, First, ExecuteUpdate and OrderBy. The answer of Microsoft's InMemory provider is the right one.
// A refusal is fine, rows that differ in silence are not. The cells are in FilterTable/FilterTable.Generated.cs.
//
// A fixed part of the table runs with the suite.
public sealed class JsonColdStoreFilterTableTests
{
    private static readonly string[] FixedPart =
    [
        "int", "decimal", "DateTime", "DateTimeOffset", "enum:int", "char", "byte[]", "TimeOnly", "string", "double?",
    ];

    // The cells of the fixed part; every one of them has to run.
    private const int FixedPartCells = 3438;

    // The cells where the answer differs from InMemory's on purpose. Each is named with its reason; any other
    // cell that differs is wrong.
    private static readonly (Func<Cell, bool> Matches, string Reason)[] DeliberateDifferences =
    [
        (cell => cell.Type.StartsWith("DateTimeOffset", StringComparison.Ordinal),
            "the same moment in another offset is equal, as in C# and in the relational databases; InMemory compares the offset too"),
        (cell => cell.Type.StartsWith("byte[]", StringComparison.Ordinal) && cell.Case.Contains("Contains", StringComparison.Ordinal),
            "Contains over byte[] compares content, as a SQL database does; InMemory and C# compare the references"),
    ];

    [Fact]
    public void TheFixedPartOfTheTableHasNoWrongCell() => AssertTable(spec => FixedPart.Contains(spec.Name), FixedPartCells);

    private static void AssertTable(Func<ITypeSpec, bool> include, int expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "table-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var wrong = new List<string>();
        var cells = 0;
        try
        {
            // The types run beside each other, each in a folder of its own; the cells are looked at in the table's order.
            var specs = FilterTableSpecs.All().Where(include).ToArray();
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
                var describes = $"{cell.Type} / {cell.Mode} / {cell.Case} / {cell.Terminal}: {cell.Verdict} {cell.Detail}";
                if (cell.Verdict is "WRONG" or "Error"
                    || (cell.Verdict == "CSharp" && !DeliberateDifferences.Any(known => known.Matches(cell))))
                {
                    wrong.Add(describes);
                }
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Assert.True(cells == expected, $"{cells} cells ran, not {expected}");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cells} cells are wrong:\n" + string.Join("\n", wrong.Take(60)));
    }
}
