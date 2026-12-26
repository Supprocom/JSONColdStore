using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Adds the navigations configured with AutoInclude to the includes of a query, as EF Core does: to the queried
/// type and to every type an include reaches, leaving out the way back over the navigation just taken. The result
/// is a list of include paths like written ones, so loading, query filters and dropped records are the same.
/// </summary>
internal static class JsonColdStoreAutoIncludes
{
    internal static List<JsonColdStoreQueryInclude> Expand(
        IEntityType root,
        IReadOnlyList<JsonColdStoreQueryInclude> written)
    {
        var paths = new List<JsonColdStoreQueryInclude>();
        Add(root, null, [], written.Select(include => include.NavigationPath).ToArray(), paths);
        return paths;
    }

    // Adds the paths that end below this one; the path itself when nothing goes further.
    private static void Add(
        IReadOnlyEntityType type,
        IReadOnlyNavigationBase? taken,
        string[] path,
        IReadOnlyList<IReadOnlyList<string>> written,
        List<JsonColdStoreQueryInclude> paths)
    {
        ThrowIfCycle(type, []);
        var names = written
            .Where(rest => rest.Count > 0)
            .Select(rest => rest[0])
            .Concat(EagerNavigations(type)
                .Where(navigation => taken is null || navigation != Inverse(taken))
                .Select(navigation => navigation.Name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (names.Length == 0)
        {
            if (path.Length > 0)
                paths.Add(new JsonColdStoreQueryInclude(path));
            return;
        }

        foreach (var name in names)
        {
            var below = written
                .Where(rest => rest.Count > 0 && rest[0] == name)
                .Select(rest => (IReadOnlyList<string>)rest.Skip(1).ToArray())
                .ToArray();
            var navigation = Navigations(type).FirstOrDefault(candidate => candidate.Name == name);

            // An owned object comes with its owner, and a name that is no navigation is refused by the loading.
            if (navigation is null || IsOwnership(navigation))
            {
                paths.AddRange(below.Select(rest => new JsonColdStoreQueryInclude([.. path, name, .. rest])));
                continue;
            }

            Add(navigation.TargetEntityType, navigation, [.. path, name], below, paths);
        }
    }

    // EF Core refuses a model in which the automatic includes would never end.
    private static void ThrowIfCycle(IReadOnlyEntityType type, List<(IReadOnlyEntityType Type, IReadOnlyNavigationBase Navigation)> chain)
    {
        foreach (var navigation in EagerNavigations(type))
        {
            if (chain.Count > 0 && navigation == Inverse(chain[^1].Navigation))
                continue;

            chain.Add((type, navigation));
            if (chain.Any(step => step.Type == navigation.TargetEntityType))
            {
                throw new InvalidOperationException(
                    "Cycle detected while auto-including navigations: "
                    + string.Join(", ", chain.Select(step => $"'{step.Type.DisplayName()}.{step.Navigation.Name}'"))
                    + ". Don't configure at least one of them as auto included, or call 'IgnoreAutoIncludes' on the query.");
            }

            ThrowIfCycle(navigation.TargetEntityType, chain);
            chain.RemoveAt(chain.Count - 1);
        }
    }

    // Also those of the derived types: a query over a type returns their records too.
    private static IEnumerable<IReadOnlyNavigationBase> Navigations(IReadOnlyEntityType type) =>
        type.GetNavigations().Cast<IReadOnlyNavigationBase>()
            .Concat(type.GetSkipNavigations())
            .Concat(type.GetDerivedTypes().SelectMany(derived => derived.GetDeclaredNavigations()))
            .Concat(type.GetDerivedTypes().SelectMany(derived => derived.GetDeclaredSkipNavigations()));

    private static IEnumerable<IReadOnlyNavigationBase> EagerNavigations(IReadOnlyEntityType type) =>
        Navigations(type).Where(navigation => navigation.IsEagerLoaded && !IsOwnership(navigation));

    private static bool IsOwnership(IReadOnlyNavigationBase navigation) =>
        navigation is IReadOnlyNavigation { ForeignKey.IsOwnership: true };

    private static IReadOnlyNavigationBase? Inverse(IReadOnlyNavigationBase navigation) => navigation switch
    {
        IReadOnlyNavigation reference => reference.Inverse,
        IReadOnlySkipNavigation skip => skip.Inverse,
        _ => null,
    };
}
