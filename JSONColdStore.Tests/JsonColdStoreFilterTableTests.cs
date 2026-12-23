using JSONColdStore.Tests.FilterTable;

namespace JSONColdStore.Tests;

// Every property type the library can store (and its nullable form), as a plain property, as an indexed one and
// as the primary key, against every filter shape (==, !=, ordering, Contains, combined filters, null) with Where,
// Count, Any, First, ExecuteUpdate and OrderBy. The answer of Microsoft's InMemory provider is the right one.
// A refusal is fine, rows that differ in silence are not. The cells are in FilterTable/FilterTable.Generated.cs.
//
// A fixed part of the table runs with every suite. The whole table (about 15 000 cells, minutes) runs when the
// environment variable JSONCOLDSTORE_FULL_TABLE is 1.
public sealed class JsonColdStoreFilterTableTests
{
    private static readonly string[] FixedPart =
    [
        "int", "decimal", "DateTime", "DateTimeOffset", "enum:int", "char", "byte[]", "TimeOnly", "string", "double?",
    ];

    // The cells where the answer differs from InMemory's on purpose. Each is named with its reason; any other
    // cell that differs is wrong.
    private static readonly (Func<Cell, bool> Matches, string Reason)[] DeliberateDifferences =
    [
        (cell => cell.Type.StartsWith("DateTimeOffset", StringComparison.Ordinal),
            "the same moment in another offset is equal, as in C# and in the relational databases; InMemory compares the offset too"),
        (cell => cell.Type.StartsWith("byte[]", StringComparison.Ordinal) && cell.Case.Contains("Contains", StringComparison.Ordinal),
            "Contains over byte[] compares content, as a SQL database does; InMemory and C# compare the references"),
        (cell => cell.Type.StartsWith("conv:upper-string", StringComparison.Ordinal),
            "the provider stores the value as it is and does not apply HasConversion, so a converter that does not round-trip reads back differently in InMemory"),
    ];

    [Fact]
    public void TheFixedPartOfTheTableHasNoWrongCell() => AssertTable(spec => FixedPart.Contains(spec.Name));

    [FactWhenEnvironment("JSONCOLDSTORE_FULL_TABLE")]
    public void TheWholeTableHasNoWrongCell() => AssertTable(_ => true);

    private static void AssertTable(Func<ITypeSpec, bool> include)
    {
        var root = Path.Combine(Path.GetTempPath(), "jsoncoldstore-tests", "table-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var wrong = new List<string>();
        var cells = 0;
        try
        {
            foreach (var spec in FilterTableSpecs.All().Where(include))
            {
                foreach (var cell in spec.Run(root, ["plain", "index", "key"]))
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
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Assert.True(cells > 1000, $"only {cells} cells ran");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cells} cells are wrong:\n" + string.Join("\n", wrong.Take(60)));
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class FactWhenEnvironmentAttribute : FactAttribute
{
    public FactWhenEnvironmentAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) != "1")
            Skip = $"set {variable}=1 to run the whole table";
    }
}
