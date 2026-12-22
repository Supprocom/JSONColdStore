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
            Log(
                logger,
                new EventDefinition<int, string>(
                    logger.Options,
                    EncryptedExistingStore,
                    LogLevel.Warning,
                    "JsonColdStore.EncryptedExistingStore",
                    level => LoggerMessage.Define<int, string>(level, EncryptedExistingStore, Message)),
                conversion.Files,
                conversion.Directory);
        }

        if (conversion.NotEncrypted.Count > 0)
        {
            Log(
                logger,
                new EventDefinition<string, string>(
                    logger.Options,
                    NotEncryptedFolders,
                    LogLevel.Warning,
                    "JsonColdStore.NotEncryptedFolders",
                    level => LoggerMessage.Define<string, string>(level, NotEncryptedFolders, NotEncryptedMessage)),
                string.Join(", ", conversion.NotEncrypted),
                conversion.Directory);
        }
    }

    // Through EF's own event path, so DbContextOptionsBuilder.LogTo and ConfigureWarnings see it.
    private static void Log<T1, T2>(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        EventDefinition<T1, T2> definition,
        T1 first,
        T2 second)
    {
        if (logger.ShouldLog(definition))
            definition.Log(logger, first, second);

        if (logger.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(definition, (_, _) => definition.GenerateMessage(first, second));
            logger.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
        }
    }

    private const string Message =
        "JSONColdStore encrypted an existing plain store: {Files} files in {Directory}. "
        + "Copies and backups made before may still hold plain text.";

    private const string NotEncryptedMessage =
        "Not encrypted, because it doesn't belong to the model: {Folders} (in {Directory})";

    /// <summary>For callers that reach EF's services through the context or the database facade.</summary>
    internal static void Report(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        Report(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
}
