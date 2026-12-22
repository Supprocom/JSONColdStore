using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// The name an entity type is stored under: its CLR full name. The full name of a generic type holds the assembly,
/// version, culture and key of every type argument, which change with a .NET update or a new version of the app, so
/// those parts don't count. A name the store already has wins, and nothing is renamed; a type new to the store gets
/// the name without the parts. Every other type keeps its name exactly.
/// </summary>
internal static partial class JsonColdStoreEntityNames
{
    internal static readonly EventId MoreThanOneFolder = new(63061, "JsonColdStore.MoreThanOneEntityFolder");

    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.Ordinal);

    [GeneratedRegex(@", [^,\[\]]+, Version=[^,\[\]]+, Culture=[^,\[\]]+, PublicKeyToken=[^,\[\]]+")]
    private static partial Regex AssemblyParts();

    internal static string WithoutAssemblyParts(string typeName) => AssemblyParts().Replace(typeName, "");

    /// <summary>The stored name of each entity type of the model, for one look at the store.</summary>
    internal static Func<IEntityType, string> For(DbContext context, IModel model)
    {
        // Two types of the model that differ in the assembly parts only keep their full names.
        var shared = model.GetEntityTypes()
            .Select(FullName)
            .Distinct(StringComparer.Ordinal)
            .GroupBy(WithoutAssemblyParts, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        return entityType =>
        {
            var full = FullName(entityType);
            var plain = WithoutAssemblyParts(full);
            if (plain == full || shared.Contains(plain))
                return full;

            if (!names.TryGetValue(full, out var name))
                names.Add(full, name = Stored(context, full, plain));
            return name;
        };
    }

    private static string FullName(IEntityType entityType) =>
        !entityType.HasSharedClrType && !string.IsNullOrWhiteSpace(entityType.ClrType.FullName)
            ? entityType.ClrType.FullName
            : entityType.Name;

    // The name without the assembly parts, else today's exact name, else the one written last. Only a version that
    // uses the name without the parts makes such a folder, so it holds the current records; an earlier version that
    // saves afterwards makes one with the exact name.
    private static string Stored(DbContext context, string full, string plain)
    {
        var store = context.GetService<IDbContextOptions>()
            .FindExtension<JsonColdStoreOptionsExtension>()?.Options.DatabaseDirectory;
        if (store is null)
            return plain;

        var entities = Path.Combine(store, "entities");
        if (!Directory.Exists(entities))
            return plain;

        var folders = new List<(string Name, string Path)>();
        foreach (var path in Directory.EnumerateDirectories(entities))
        {
            string name;
            try
            {
                name = JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path));
            }
            catch (InvalidDataException)
            {
                // Not a folder of an entity.
                continue;
            }

            if (WithoutAssemblyParts(name) == plain)
                folders.Add((name, path));
        }

        if (folders.Count == 0)
            return plain;

        var used = folders
            .OrderByDescending(folder => folder.Name == plain)
            .ThenByDescending(folder => folder.Name == full)
            .ThenByDescending(folder => LastWritten(folder.Path))
            .ThenBy(folder => folder.Name, StringComparer.Ordinal)
            .First();
        if (folders.Count > 1 && Reported.TryAdd(store + "|" + full, 0))
        {
            var others = string.Join(", ", folders.Where(folder => folder.Path != used.Path).Select(folder => folder.Path));
            JsonColdStoreWarnings.Warn(
                context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>(),
                MoreThanOneFolder,
                "JSONColdStore needs attention: {Detail}",
                store,
                $"the store has more than one folder for the entity type '{plain}'. '{used.Path}' is used. The records "
                + $"in {others} are not read. Nothing was merged or deleted.");
        }

        return used.Name;
    }

    private static DateTime LastWritten(string folder) => Directory
        .EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        })
        .Select(File.GetLastWriteTimeUtc)
        .DefaultIfEmpty(DateTime.MinValue)
        .Max();
}
