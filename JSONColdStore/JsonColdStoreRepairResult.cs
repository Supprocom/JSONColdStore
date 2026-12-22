namespace JSONColdStore;

/// <summary>
/// Result returned by a JSONColdStore repair pass.
/// </summary>
public sealed record JsonColdStoreRepairResult(
    int VerifiedRecords,
    int QuarantinedRecords,
    int RebuiltIndexRecordCount = 0)
{
    /// <summary>Each file that this repair moved: where it was and where it is now, under <c>_quarantine/records</c> or <c>_quarantine/kept</c>, in a folder per entity.</summary>
    public IReadOnlyList<JsonColdStoreQuarantinedFile> QuarantinedFiles { get; init; } = [];

    /// <summary>Record files that carry no checksum while checksums are on. They are not damaged and stay where they are.</summary>
    public IReadOnlyList<string> RecordsWithoutChecksum { get; init; } = [];
}

/// <summary>A file that a repair moved to quarantine.</summary>
/// <param name="OriginalPath">The path the file had before it was moved.</param>
/// <param name="QuarantinePath">The path it has now.</param>
public sealed record JsonColdStoreQuarantinedFile(string OriginalPath, string QuarantinePath);
