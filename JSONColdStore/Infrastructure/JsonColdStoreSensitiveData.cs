using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Keys and values are named in messages and warnings only with <c>EnableSensitiveDataLogging</c>, as EF Core does.
/// The type, the property and the record file are always named.
/// </summary>
internal static class JsonColdStoreSensitiveData
{
    internal static bool IsShown(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.IsSensitiveDataLoggingEnabled == true;
}
