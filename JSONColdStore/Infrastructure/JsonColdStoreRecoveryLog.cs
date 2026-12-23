using System.Collections.Concurrent;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The warnings about saves that counted but aren't in place. They are sent through
/// <see cref="JsonColdStoreWarnings"/>.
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
        // Lenient on purpose: this only warns. A failed/ folder that can't be looked at gives no warning here;
        // the diagnostics count it, and nothing is read, written or hidden because of it.
        try
        {
            if (!JsonColdStoreFileSystem.DirectoryExists(failed)
                || !Directory.EnumerateFileSystemEntries(failed).Any()
                || !Reported.TryAdd(FailedSavesKept.Id + "|" + folder, 0))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        JsonColdStoreWarnings.Warn(
            logger,
            FailedSavesKept,
            "JSONColdStore kept the files of saves that already counted but could not be finished, in {Detail}. "
            + "Records of such a save can be old or new. Check them, then delete that folder to end this warning.",
            folder,
            failed);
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

        JsonColdStoreWarnings.Warn(
            logger,
            SaveNotFinished,
            "The save counted, but its files can't be put in place yet: {Detail} The next access to the store finishes it.",
            session.Options.DatabaseDirectory,
            unfinished.Message,
            afterCommit: true);
    }

    internal static void ReportUnfinished(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        ReportUnfinished(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());

    /// <summary>For callers that reach EF's services through the context or the database facade.</summary>
    internal static void ReportFailedSaves(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        ReportFailedSaves(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
}
