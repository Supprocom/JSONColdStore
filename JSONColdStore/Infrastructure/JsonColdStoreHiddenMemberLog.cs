using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The warning about a private member that a saved value holds and its record does not give back. It is sent through
/// <see cref="JsonColdStoreWarnings"/>, once per process, store folder, type and member.
/// </summary>
internal static class JsonColdStoreHiddenMemberLog
{
    internal static readonly EventId HiddenMemberNotStored = new(63052, "JsonColdStore.HiddenMemberNotStored");

    private static readonly ConcurrentDictionary<(string Folder, JsonColdStoreHiddenMember Member), byte> Reported = new();

    internal static void Report(
        IDiagnosticsLogger<DbLoggerCategory.Infrastructure> logger,
        string folder,
        IEnumerable<JsonColdStoreHiddenMember> members)
    {
        ArgumentNullException.ThrowIfNull(logger);

        foreach (var member in members)
        {
            if (!Reported.TryAdd((folder, member), 0))
                continue;

            try
            {
                JsonColdStoreWarnings.Warn(
                    logger,
                    HiddenMemberNotStored,
                    "The private member '{Member}' of the type '{Type}' does not come back from the store as it was. The "
                    + "value is saved, because its public members do. Give the type public properties with setters or a "
                    + "[JsonConstructor], use a built-in type for the property, or put [JsonIgnore] on a member that need "
                    + "not be stored.",
                    folder,
                    member.Name,
                    member.Type);
            }
            catch
            {
                // The app made this warning an error, so the save stops: the next one must stop too.
                Reported.TryRemove((folder, member), out _);
                throw;
            }
        }
    }
}
