using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The warning that a key added to a plain store encrypted it. Every path that opens a writer session
/// calls this after the open, so the conversion never happens without a trace in EF's log.
/// </summary>
internal static class JsonColdStoreEncryptionLog
{
    internal static readonly EventId EncryptedExistingStore = new(63001, "JsonColdStore.EncryptedExistingStore");
    internal static readonly EventId EncryptingExistingStore = new(63003, "JsonColdStore.EncryptingExistingStore");
    internal static readonly EventId NotEncryptedFolders = new(63002, "JsonColdStore.NotEncryptedFolders");

    internal static void Report(
        JsonColdStoreDatabaseSession session,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(logger);

        if (session.EncryptionConversion is not { } conversion)
            return;

        // A conversion that found nothing to encrypt has nothing to warn about.
        if (conversion.Files > 0)
        {
            JsonColdStoreWarnings.Warn(
                logger,
                EncryptedExistingStore,
                Message,
                conversion.Directory,
                conversion.Files,
                conversion.Directory);
        }

        if (conversion.NotEncrypted.Count > 0)
        {
            JsonColdStoreWarnings.Warn(
                logger,
                NotEncryptedFolders,
                NotEncryptedMessage,
                conversion.Directory,
                string.Join(", ", conversion.NotEncrypted),
                conversion.Directory);
        }
    }

    /// <summary>
    /// Before a conversion starts, as a warning, so an app that shows EF's messages from Warning on hears of a first start that runs for minutes. The files aren't counted yet, and the folder isn't walked twice for
    /// a number, so the text has none.
    /// </summary>
    internal static void ReportStarting(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        string directory)
    {
        ArgumentNullException.ThrowIfNull(logger);

        JsonColdStoreWarnings.Warn(
            logger,
            EncryptingExistingStore,
            StartingMessage,
            directory,
            directory);
    }

    private const string StartingMessage =
        "Encrypting an existing store in {Directory}. This happens once.";

    private const string Message =
        "JSONColdStore encrypted an existing plain store: {Files} files in {Directory}. "
        + "Copies and backups made before may still hold plain text.";

    private const string NotEncryptedMessage =
        "Not encrypted, because it doesn't belong to the model: {Folders} (in {Directory})";

    /// <summary>For callers that reach EF's services through the context or the database facade.</summary>
    internal static void Report(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        Report(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
}
