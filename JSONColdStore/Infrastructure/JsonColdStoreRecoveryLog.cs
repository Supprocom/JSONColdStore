using System.Collections.Concurrent;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The warnings about saves that counted but aren't in place. They go through EF's own event path,
/// so DbContextOptionsBuilder.LogTo, an ILoggerFactory and ConfigureWarnings all see them. When
/// nobody listens and the event isn't ignored on purpose, one line goes to standard error, once per
/// process, store folder and kind of warning.
/// </summary>
internal static class JsonColdStoreRecoveryLog
{
    internal static readonly EventId FailedSavesKept = new(63011, "JsonColdStore.FailedSavesKept");
    internal static readonly EventId SaveNotFinished = new(63012, "JsonColdStore.SaveNotFinished");

    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.Ordinal);

    /// <summary>Warns, once per process and store folder, when a writer opens a store whose failed/ folder holds files.</summary>
    internal static void ReportFailedSaves(
        JsonColdStoreDatabaseSession session,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(logger);

        var folder = session.Options.DatabaseDirectory;
        var failed = Path.Combine(folder, "_transactions", "failed");
        if (!Directory.Exists(failed)
            || !Directory.EnumerateFileSystemEntries(failed).Any()
            || !Reported.TryAdd(FailedSavesKept.Id + "|" + folder, 0))
        {
            return;
        }

        Warn(
            logger,
            FailedSavesKept,
            "JSONColdStore kept the files of saves that already counted but could not be finished, in {Detail}. "
            + "Records of such a save can be old or new. Check them, then delete that folder to end this warning.",
            failed,
            folder);
    }

    /// <summary>Warns when a save of this session counted but its files could not be put in place.</summary>
    internal static void ReportUnfinished(
        JsonColdStoreDatabaseSession session,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(logger);

        if (session.Records.Journal.Unfinished is not { } unfinished)
            return;

        Warn(
            logger,
            SaveNotFinished,
            "The save counted, but its files can't be put in place yet: {Detail} The next access to the store finishes it.",
            unfinished.Message,
            session.Options.DatabaseDirectory);
    }

    internal static void ReportUnfinished(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        ReportUnfinished(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());

    /// <summary>For callers that reach EF's services through the context or the database facade.</summary>
    internal static void ReportFailedSaves(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        ReportFailedSaves(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());

    private static void Warn(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        EventId eventId,
        string message,
        string argument,
        string folder)
    {
        var definition = new EventDefinition<string>(
            logger.Options,
            eventId,
            LogLevel.Warning,
            eventId.Name!,
            level => LoggerMessage.Define<string>(level, eventId, message));
        var heard = false;
        if (logger.ShouldLog(definition))
        {
            definition.Log(logger, argument);
            heard = true;
        }

        if (logger.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(definition, (_, _) => definition.GenerateMessage(argument));
            logger.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
            heard = true;
        }

        // Nobody listens, and the event wasn't ignored on purpose: the app would never see it.
        if (!heard
            && logger.Options.WarningsConfiguration.GetBehavior(eventId) is null
            && Reported.TryAdd("stderr|" + eventId.Id + "|" + folder, 0))
        {
            Console.Error.WriteLine("warn: " + eventId.Name + ": " + message.Replace("{Detail}", argument, StringComparison.Ordinal));
        }
    }
}
