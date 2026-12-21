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

    internal static void Report(
        JsonColdStoreDatabaseSession session,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(logger);

        // A conversion that found nothing to encrypt has nothing to warn about.
        if (session.EncryptionConversion is not { Files: > 0 } conversion)
            return;

        // Through EF's own event path, so DbContextOptionsBuilder.LogTo and ConfigureWarnings see it.
        var definition = new EventDefinition<int, string>(
            logger.Options,
            EncryptedExistingStore,
            LogLevel.Warning,
            "JsonColdStore.EncryptedExistingStore",
            level => LoggerMessage.Define<int, string>(level, EncryptedExistingStore, Message));
        if (logger.ShouldLog(definition))
            definition.Log(logger, conversion.Files, conversion.Directory);

        if (logger.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(
                definition,
                (_, _) => definition.GenerateMessage(conversion.Files, conversion.Directory));
            logger.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
        }
    }

    private const string Message =
        "JSONColdStore encrypted an existing plain store: {Files} files in {Directory}. "
        + "Copies and backups made before may still hold plain text.";

    /// <summary>For callers that reach EF's services through the context or the database facade.</summary>
    internal static void Report(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        Report(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
}
