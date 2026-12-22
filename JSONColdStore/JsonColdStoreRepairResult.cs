namespace JSONColdStore;

/// <summary>
/// Result returned by a JSONColdStore repair pass.
/// </summary>
public sealed record JsonColdStoreRepairResult(
    int VerifiedRecords,
    int QuarantinedRecords,
    int RebuiltIndexRecordCount = 0)
{
    /// <summary>Where each file that this repair moved now is, under <c>_quarantine/kept</c>.</summary>
    public IReadOnlyList<string> QuarantinedFiles { get; init; } = [];

    /// <summary>Record files that carry no checksum while checksums are on. They are not damaged and stay where they are.</summary>
    public IReadOnlyList<string> RecordsWithoutChecksum { get; init; } = [];
}
