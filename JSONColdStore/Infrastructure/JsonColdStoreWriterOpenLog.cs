using System.Collections.Concurrent;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// What a writer says when it opens a store: that it encrypted a plain store, that saves were kept in
/// failed/, that files wait in quarantine. Every path that opens a writer session calls
/// <see cref="Report(JsonColdStoreDatabaseSession, IDiagnosticsLogger{DbLoggerCategory.Infrastructure})"/>
/// after the open, and passes <see cref="Encrypting(IDiagnosticsLogger{DbLoggerCategory.Infrastructure})"/>
/// to the open, so the message before an encryption comes first.
/// </summary>
internal static class JsonColdStoreWriterOpenLog
{
    internal static readonly EventId QuarantinedFiles = new(63021, "JsonColdStore.QuarantinedFiles");

    private static readonly ConcurrentDictionary<string, byte> QuarantineReported = new(StringComparer.Ordinal);

    internal static void Report(
        JsonColdStoreDatabaseSession session,
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(logger);

        session.Logger = logger;
        JsonColdStoreEncryptionLog.Report(session, logger);
        JsonColdStoreRecoveryLog.ReportFailedSaves(session, logger);

        var folder = session.Options.DatabaseDirectory;

        // Once per process and folder, like the failed saves: the notice scans the quarantine folders.
        if (!QuarantineReported.ContainsKey(folder)
            && JsonColdStoreQuarantineNotice.Describe(folder) is { } notice
            && QuarantineReported.TryAdd(folder, 0))
            JsonColdStoreWarnings.Warn(logger, QuarantinedFiles, "{Detail}", folder, notice);
    }

    internal static void Report(JsonColdStoreDatabaseSession session, IInfrastructure<IServiceProvider> services) =>
        Report(session, services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());

    /// <summary>What the open calls with the store's folder before it starts to encrypt an existing store.</summary>
    internal static Action<string> Encrypting(IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return directory => JsonColdStoreEncryptionLog.ReportStarting(logger, directory);
    }

    internal static Action<string> Encrypting(IInfrastructure<IServiceProvider> services) =>
        Encrypting(services.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>());
}
