namespace JSONColdStore.Infrastructure;

// Reading every record of a type goes through a gate. A query has one, made once, which asks the scan policy.
internal sealed class JsonColdStoreScanGate
{
    private readonly bool open;

    private JsonColdStoreScanGate(bool open) => this.open = open;

    // The library's own work, and the calls that are asked to read a type.
    internal static JsonColdStoreScanGate LibraryWork { get; } = new(true);

    // An equality on the primary key: the caller named the record.
    internal static JsonColdStoreScanGate NamedKey { get; } = new(true);

    // A Take without a filter or an order stops at its last row.
    internal static JsonColdStoreScanGate FirstRows { get; } = new(true);

    internal static JsonColdStoreScanGate ForQuery(JsonColdStoreScanPolicy policy, bool explicitScan) =>
        new(policy == JsonColdStoreScanPolicy.AllowSilentScans
            || (policy == JsonColdStoreScanPolicy.AllowExplicitScans && explicitScan));

    internal void Enter(JsonColdStoreScanReason reason)
    {
        if (!open)
            throw reason.ToException();
    }
}

// Why a query would read every record of a type, and what to do about it. Names only, no values.
internal sealed record JsonColdStoreScanReason(string Cause)
{
    private const string Allow =
        "allow the scan: call AsJsonColdStoreExplicitScan with AllowExplicitScans, "
        + "or allow silent scans for small stores.";

    internal static JsonColdStoreScanReason NoIndex(string entityName, string? propertyName) =>
        new(propertyName is null
            ? $"No filter of the query on '{entityName}' uses an index. Declare a single-property index on the "
              + "property it filters by, query by primary key, or "
            : $"'{entityName}.{propertyName}' has no index. Declare a single-property index on "
              + $"'{entityName}.{propertyName}', query by primary key, or ");

    internal static JsonColdStoreScanReason IndexNotBuilt(string entityName, string propertyName) =>
        new($"The index on '{entityName}.{propertyName}' isn't built yet. Call Database.EnsureCreated() or save a "
            + "change, which builds it, or ");

    internal static JsonColdStoreScanReason ForeignKey(string entityName, IReadOnlyList<string> foreignKey) =>
        new(foreignKey.Count == 1
            ? $"'{entityName}' records can't be looked up by '{foreignKey[0]}'. Declare a single-property index on "
              + $"'{entityName}.{foreignKey[0]}', or "
            : $"'{entityName}' records can't be looked up by the foreign key ({string.Join(", ", foreignKey)}). "
              + "Make these properties the first ones of its primary key, or ");

    internal NotSupportedException ToException() =>
        new("JSONColdStore EF provider support is incomplete: LINQ query execution would require a full scan. "
            + Cause + Allow);
}
