namespace JSONColdStore;

/// <summary>
/// Redacted operational diagnostics for a JSONColdStore database directory.
/// </summary>
public sealed record JsonColdStoreDiagnosticsResult
{
    /// <summary>Whether the root metadata document exists.</summary>
    public bool HasStoreMetadata { get; init; }

    /// <summary>Whether the root metadata document exists and could be read with current options.</summary>
    public bool StoreMetadataReadable { get; init; }

    /// <summary>Whether the root metadata document appears to be protected by a JSONColdStore envelope.</summary>
    public bool StoreMetadataProtected { get; init; }

    /// <summary>Store identifier from root metadata, or <see langword="null"/> when metadata is absent.</summary>
    public Guid? StoreId { get; init; }

    /// <summary>On-disk store format version, or <see langword="null"/> when metadata is absent.</summary>
    public int? FormatVersion { get; init; }

    /// <summary>Provider version recorded by root metadata, or <see langword="null"/> when metadata is absent.</summary>
    public string? ProviderVersion { get; init; }

    /// <summary>Compression policy recorded by root metadata or current options.</summary>
    public JsonColdStoreCompression Compression { get; init; }

    /// <summary>Whether payload encryption is enabled by metadata or current options.</summary>
    public bool EncryptionEnabled { get; init; }

    /// <summary>Whether payload integrity tags are enabled by current options.</summary>
    public bool IntegrityChecksumsEnabled { get; init; }

    /// <summary>Whether payload integrity tags use a host-forwarded HMAC key.</summary>
    public bool KeyedIntegrityEnabled { get; init; }

    /// <summary>Startup mode recorded by root metadata or current options.</summary>
    public JsonColdStoreStartupMode StartupMode { get; init; }

    /// <summary>Full-scan policy recorded by root metadata or current options.</summary>
    public JsonColdStoreScanPolicy FullScanPolicy { get; init; }

    /// <summary>Number of mapped entity types in the current EF model.</summary>
    public int MappedEntityCount { get; init; }

    /// <summary>Number of JSONColdStore record files visible under mapped entity directories.</summary>
    public int RecordFileCount { get; init; }

    /// <summary>Number of JSONColdStore index files visible under mapped entity directories.</summary>
    public int IndexFileCount { get; init; }

    /// <summary>Number of compatible legacy record files visible under mapped entity directories.</summary>
    public int LegacyRecordFileCount { get; init; }

    /// <summary>Number of compatible legacy index shard files visible under mapped entity directories.</summary>
    public int LegacyIndexShardFileCount { get; init; }

    /// <summary>Number of compatible legacy checksum sidecar files visible under mapped entity directories.</summary>
    public int LegacyChecksumSidecarFileCount { get; init; }

    /// <summary>Number of compatible legacy shared-row documents visible under mapped shared entity directories.</summary>
    public int LegacySharedRowsFileCount { get; init; }

    /// <summary>Whether the store is still being encrypted: a key was added to a plain store and the conversion was interrupted.</summary>
    public bool EncryptionPending { get; init; }

    /// <summary>When a key added to a plain store finished encrypting it, or <see langword="null"/> when that never happened.</summary>
    public DateTimeOffset? EncryptedExistingStoreAt { get; init; }

    /// <summary>Number of files that were encrypted when a key was added to a plain store.</summary>
    public int EncryptedExistingFileCount { get; init; }

    /// <summary>Number of current protected documents still stored as plaintext.</summary>
    public int PlaintextProtectedDocumentCount { get; init; }

    /// <summary>Number of pending transaction manifests.</summary>
    public int PendingManifestCount { get; init; }

    /// <summary>Number of failed transaction manifests.</summary>
    public int FailedManifestCount { get; init; }

    /// <summary>Number of staged write payload files.</summary>
    public int StagedWriteCount { get; init; }

    /// <summary>Number of quarantined record files, in <c>_quarantine/records</c> and <c>_quarantine/kept</c>.</summary>
    public int QuarantineFileCount { get; init; }

    /// <summary>Total size in bytes of the quarantined record files.</summary>
    public long QuarantineBytes { get; init; }

    /// <summary>Last-write time of the oldest quarantined record file, or null when there is none.</summary>
    public DateTimeOffset? OldestQuarantineAt { get; init; }

    /// <summary>Number of snapshot directories.</summary>
    public int SnapshotCount { get; init; }

    /// <summary>Number of provider event log files.</summary>
    public int EventLogFileCount { get; init; }

    /// <summary>Number of orphaned atomic writer temp files outside snapshots.</summary>
    public int TemporaryFileCount { get; init; }

    /// <summary>Number of unsafe path entries skipped while reading diagnostics.</summary>
    public int SkippedUnsafePathCount { get; init; }

    /// <summary>Per-entity redacted diagnostics for the current EF model.</summary>
    public required IReadOnlyList<JsonColdStoreEntityDiagnostics> Entities { get; init; }
}

/// <summary>
/// Redacted operational diagnostics for one mapped JSONColdStore entity.
/// </summary>
public sealed record JsonColdStoreEntityDiagnostics
{
    /// <summary>Provider storage entity name.</summary>
    public required string EntityName { get; init; }

    /// <summary>Mapped CLR type name.</summary>
    public required string ClrTypeName { get; init; }

    /// <summary>Number of declared EF indexes for this entity.</summary>
    public int DeclaredIndexCount { get; init; }

    /// <summary>Number of JSONColdStore record files for this entity.</summary>
    public int RecordFileCount { get; init; }

    /// <summary>Number of JSONColdStore index files for this entity.</summary>
    public int IndexFileCount { get; init; }

    /// <summary>Number of compatible legacy record files for this entity.</summary>
    public int LegacyRecordFileCount { get; init; }

    /// <summary>Number of compatible legacy index shard files for this entity.</summary>
    public int LegacyIndexShardFileCount { get; init; }

    /// <summary>Number of compatible legacy checksum sidecar files for this entity.</summary>
    public int LegacyChecksumSidecarFileCount { get; init; }

    /// <summary>Number of compatible legacy shared-row documents for this entity.</summary>
    public int LegacySharedRowsFileCount { get; init; }

    /// <summary>Number of unsafe entity path entries skipped while reading diagnostics.</summary>
    public int SkippedUnsafePathCount { get; init; }
}
