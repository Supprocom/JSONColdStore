using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The one way JSONColdStore warns. The warning goes through EF's own event path, so
/// DbContextOptionsBuilder.LogTo, an ILoggerFactory and ConfigureWarnings all see it. When nobody
/// listens and the event isn't ignored on purpose, one line goes to standard error, once per
/// process, store folder and kind of warning (the event id). A message of a lower level than a
/// warning is only sent to EF's logger.
/// </summary>
internal static class JsonColdStoreWarnings
{
    private static readonly ConcurrentDictionary<string, byte> WrittenToStandardError = new(StringComparer.Ordinal);

    internal static void Warn<T1>(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        EventId eventId,
        string message,
        string folder,
        T1 first,
        LogLevel level = LogLevel.Warning)
    {
        ArgumentNullException.ThrowIfNull(logger);

        var definition = new EventDefinition<T1>(
            logger.Options,
            eventId,
            level,
            eventId.Name!,
            logLevel => LoggerMessage.Define<T1>(logLevel, eventId, message));
        var heard = false;
        if (logger.ShouldLog(definition))
        {
            definition.Log(logger, first);
            heard = true;
        }

        if (logger.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(definition, (_, _) => definition.GenerateMessage(first));
            logger.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
            heard = true;
        }

        if (!heard)
            WriteToStandardErrorOnce(logger, eventId, level, folder, () => definition.GenerateMessage(first));
    }

    internal static void Warn<T1, T2>(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        EventId eventId,
        string message,
        string folder,
        T1 first,
        T2 second,
        LogLevel level = LogLevel.Warning)
    {
        ArgumentNullException.ThrowIfNull(logger);

        var definition = new EventDefinition<T1, T2>(
            logger.Options,
            eventId,
            level,
            eventId.Name!,
            logLevel => LoggerMessage.Define<T1, T2>(logLevel, eventId, message));
        var heard = false;
        if (logger.ShouldLog(definition))
        {
            definition.Log(logger, first, second);
            heard = true;
        }

        if (logger.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(definition, (_, _) => definition.GenerateMessage(first, second));
            logger.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
            heard = true;
        }

        if (!heard)
            WriteToStandardErrorOnce(logger, eventId, level, folder, () => definition.GenerateMessage(first, second));
    }

    // Nobody listens, and the event wasn't ignored on purpose: the app would never see it.
    private static void WriteToStandardErrorOnce(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        EventId eventId,
        LogLevel level,
        string folder,
        Func<string> text)
    {
        // Only a warning is written to standard error: a listener that filters out a lower level looks the same as none.
        if (level >= LogLevel.Warning
            && logger.Options.WarningsConfiguration.GetBehavior(eventId) is null
            && WrittenToStandardError.TryAdd("stderr|" + eventId.Id + "|" + folder, 0))
        {
            Console.Error.WriteLine("warn: " + eventId.Name + ": " + text());
        }
    }
}
