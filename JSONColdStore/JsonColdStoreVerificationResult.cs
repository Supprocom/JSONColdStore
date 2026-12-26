namespace JSONColdStore;

/// <summary>
/// Result returned by an explicit JSONColdStore verification pass.
/// </summary>
public sealed record JsonColdStoreVerificationResult(
    int VerifiedRecords,
    int VerifiedLegacyRecords)
{
    /// <summary>
    /// Number of declared current-format index documents verified.
    /// </summary>
    public int VerifiedIndexes { get; init; }

    /// <summary>
    /// Pairs of record files whose names differ only in case. Windows and macOS keep only one of each pair:
    /// copying the store there loses a record.
    /// </summary>
    public IReadOnlyList<string> FileNamesDifferingOnlyInCase { get; init; } = [];
}
