using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The warning about a save that counted but isn't in place. It is sent through
/// <see cref="JsonColdStoreWarnings"/>.
/// </summary>
internal static class JsonColdStoreRecoveryLog
{
    internal static readonly EventId SaveNotFinished = new(63012, "JsonColdStore.SaveNotFinished");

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
}
