namespace JSONColdStore;

/// <summary>
/// Immutable provider settings produced by <see cref="JsonColdStoreOptionsBuilder"/>.
/// </summary>
public sealed record JsonColdStoreOptions
{
    /// <summary>Normalized root directory for the JSONColdStore database.</summary>
    public required string DatabaseDirectory { get; init; }

    /// <summary>
    /// The lowest file format a store may have. A store with a key, for encryption or integrity, is converted to
    /// format 4 by its first save: every file is bound to the store and its place, and records and documents are
    /// compared with what was last saved. A store of format 3, as 0.1.3.2 writes it, has the same files: it is read
    /// as it is, its first save sets 4, and 3 and 4 give the same protection here. Set 4 once a store is converted: a store file of a lower
    /// format, of a conversion that isn't finished, or without the mark of a configured integrity key is then
    /// refused, so an old store file can't bring the old rules back.
    /// Not noticed: the whole folder put back from an earlier moment, or a file put back together with the
    /// <c>hashes.json</c> and <c>_heads.json</c> of the same moment. While a plain store is encrypted for the
    /// first time, its plain records can't be told apart from the store's own.
    /// </summary>
    public int MinimumFileFormat { get; init; } = 1;

    // Set while a snapshot is opened as a store: the folder of the store it lies in.
    internal string? OuterDirectory { get; init; }

    /// <summary>
    /// The folder from which every file is opened without following a link. What is above it is trusted, so for a
    /// snapshot it is the folder of the store around it.
    /// </summary>
    internal string RootDirectory => OuterDirectory ?? DatabaseDirectory;

    // Set by a repair that was asked to take the files as they are: it may open a store whose files are saved ones
    // while its _store.json is missing or of the first format.
    internal bool TakesFilesAsTheyAre { get; init; }

    /// <summary>Set for each open store from its store file.</summary>
    internal Storage.JsonColdStoreFileBinding? Files { get; init; }

    /// <summary>Default compression policy for eligible payloads.</summary>
    public JsonColdStoreCompression Compression { get; init; } = JsonColdStoreCompression.None;

    /// <summary>Encrypted-at-rest configuration, or <see langword="null"/> for no key.</summary>
    public JsonColdStoreEncryptionOptions? Encryption { get; init; }

    /// <summary>Default startup behavior for entity payload hydration.</summary>
    public JsonColdStoreStartupMode StartupMode { get; init; } = JsonColdStoreStartupMode.MetadataOnly;

    /// <summary>Write durability publication mode.</summary>
    public JsonColdStoreDurability Durability { get; init; } = JsonColdStoreDurability.ManifestedAtomicWrites;

    /// <summary>Whether writes should flush file data before publication.</summary>
    public bool FsyncOnWrite { get; init; } = true;

    /// <summary>Reserved background flush and queue back-pressure settings.</summary>
    public JsonColdStoreAsyncFlushOptions AsyncFlush { get; init; } = new();

    /// <summary>Retry behavior for transient atomic write failures.</summary>
    public JsonColdStoreRetryOptions FlushRetry { get; init; } = JsonColdStoreRetryOptions.DefaultFlushRetry;

    /// <summary>
    /// Retry behavior for the steps after a save counted (its files are put in place), and for replaying pending saves.
    /// The default waits about 2 seconds. If a file stays blocked, <c>SaveChanges</c> still returns, a warning is logged,
    /// and the next access to the store finishes the save, or throws and says why.
    /// </summary>
    public JsonColdStoreRetryOptions TransactionReplay { get; init; } = JsonColdStoreRetryOptions.DefaultTransactionReplay;

    /// <summary>Retry behavior for transient storage read failures.</summary>
    public JsonColdStoreRetryOptions ReadRetry { get; init; } = JsonColdStoreRetryOptions.DefaultReadRetry;

    /// <summary>Checksum and verification settings.</summary>
    public JsonColdStoreIntegrityOptions Integrity { get; init; } = new();

    /// <summary>Corrupt-file quarantine behavior.</summary>
    public JsonColdStoreQuarantineOptions Quarantine { get; init; } = new();

    /// <summary>Cold index rebuild and maintenance settings.</summary>
    public JsonColdStoreIndexMaintenanceOptions IndexMaintenance { get; init; } = new();

    /// <summary>Append-only provider event log settings.</summary>
    public JsonColdStoreEventLogOptions EventLog { get; init; } = new();

    /// <summary>Full-store snapshot settings.</summary>
    public JsonColdStoreSnapshotOptions Snapshots { get; init; } = new();

    /// <summary>Behavior for query shapes that require full scans.</summary>
    public JsonColdStoreScanPolicy FullScanPolicy { get; init; } = JsonColdStoreScanPolicy.FailUnlessExplicit;

    /// <summary>How long a writer waits for a busy writer lock before failing. Zero fails at once.</summary>
    internal TimeSpan WriterLockTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Encrypted-at-rest provider configuration.</summary>
public sealed record JsonColdStoreEncryptionOptions
{
    /// <summary>Host-forwarded encryption key used for protected payloads.</summary>
    public required JsonColdStoreEncryptionKey Key { get; init; }

    /// <summary>Optional key identifier recorded in encrypted envelopes.</summary>
    public string? KeyId { get; init; }

    /// <summary>
    /// Whether an existing plaintext store should be rejected. To use it with a plain store, open the store once
    /// with the key and without this, which encrypts it, then set it.
    /// </summary>
    public bool RequireEncryptedStore { get; init; }
}

/// <summary>Background flush queue settings.</summary>
public sealed record JsonColdStoreAsyncFlushOptions
{
    /// <summary>Whether saves may publish through a background flush queue.</summary>
    public bool Enabled { get; init; }

    /// <summary>Maximum queued flush intents before callers apply back-pressure.</summary>
    public int QueueCapacity { get; init; } = 256;
}

/// <summary>Bounded retry policy for storage operations.</summary>
public sealed record JsonColdStoreRetryOptions
{
    /// <summary>Default retry policy for background flush attempts.</summary>
    public static JsonColdStoreRetryOptions DefaultFlushRetry { get; } = new()
    {
        MaxRetries = 3,
        BaseDelay = TimeSpan.FromMilliseconds(200),
    };

    /// <summary>
    /// Default retry policy for the steps after a save counted: 40 retries 50 ms apart, about 2 seconds.
    /// If a file is still blocked after that, the save stays counted and is finished by the next access to the store.
    /// </summary>
    public static JsonColdStoreRetryOptions DefaultTransactionReplay { get; } = new()
    {
        MaxRetries = 40,
        BaseDelay = TimeSpan.FromMilliseconds(50),
    };

    /// <summary>Default retry policy for transient storage read failures.</summary>
    public static JsonColdStoreRetryOptions DefaultReadRetry { get; } = new()
    {
        MaxRetries = 3,
        BaseDelay = TimeSpan.FromMilliseconds(25),
    };

    /// <summary>Maximum number of retry attempts after the first failure.</summary>
    public int MaxRetries { get; init; }

    /// <summary>Base delay used by retry loops.</summary>
    public TimeSpan BaseDelay { get; init; }
}

/// <summary>Checksum and verification behavior.</summary>
public sealed record JsonColdStoreIntegrityOptions
{
    /// <summary>Whether checksum manifests are maintained.</summary>
    public bool EnableChecksums { get; init; }

    /// <summary>Optional host-forwarded key used for HMAC-SHA256 payload tags.</summary>
    public JsonColdStoreIntegrityKey? Key { get; init; }

    /// <summary>Whether checksums are verified during startup hydration.</summary>
    public bool VerifyOnStartup { get; init; } = true;

    /// <summary>Whether checksums are verified on individual reads.</summary>
    public bool VerifyOnRead { get; init; }
}

/// <summary>Retention behavior for quarantined corrupt files.</summary>
public sealed record JsonColdStoreQuarantineOptions
{
    /// <summary>
    /// How long damaged record files that a repair moved to <c>_quarantine/records</c> (and those that 0.2.0 moved there) are kept
    /// before they are deleted. The default is <see cref="Timeout.InfiniteTimeSpan"/>: the library never deletes by itself.
    /// Files in <c>_quarantine/kept</c> (broken plain JSON, names that are not record names, records whose keyed checksum does
    /// not match) are never deleted by the library.
    /// </summary>
    public TimeSpan Retention { get; init; } = Timeout.InfiniteTimeSpan;
}

/// <summary>
/// Cold index maintenance behavior. These settings have no effect in this version: nothing rescans or rebuilds by
/// them. Indexes are rebuilt by <c>RebuildJsonColdStoreIndexesAsync</c>.
/// </summary>
public sealed record JsonColdStoreIndexMaintenanceOptions
{
    /// <summary>Periodic full-rescan interval. It has no effect in this version.</summary>
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Whether catalog mismatches should trigger index rebuilds. It has no effect in this version.</summary>
    public bool RebuildOnCatalogMismatch { get; init; } = true;
}

/// <summary>Provider-level append-only event log behavior.</summary>
public sealed record JsonColdStoreEventLogOptions
{
    /// <summary>Whether provider event logging is enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>How long provider event log files should be retained.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(7);
}

/// <summary>Disaster-recovery snapshot behavior.</summary>
public sealed record JsonColdStoreSnapshotOptions
{
    /// <summary>
    /// Whether periodic snapshots are enabled. It has no effect in this version: snapshots are made by
    /// <c>CreateJsonColdStoreSnapshotAsync</c>.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Time between automatic snapshots. It has no effect in this version: snapshots are made by
    /// <c>CreateJsonColdStoreSnapshotAsync</c>.
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Maximum number of snapshots to keep.</summary>
    public int RetentionCount { get; init; } = 3;
}
