using System.Collections.ObjectModel;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Infrastructure;

// A list or array of simple values is equal to another when it holds the same elements in the same order, and its
// snapshot is a copy of the elements. A change inside it is then seen by SaveChanges, as in EF Core's InMemory provider.
internal sealed class JsonColdStoreSequenceComparer<TCollection, TElement>() : ValueComparer<TCollection>(
    (left, right) => JsonColdStoreSequenceComparison.AreEqual<TCollection, TElement>(left, right),
    value => JsonColdStoreSequenceComparison.HashOf<TCollection, TElement>(value),
    value => JsonColdStoreSequenceComparison.Snapshot<TCollection, TElement>(value))
    where TCollection : class, IEnumerable<TElement>
{
}

internal static class JsonColdStoreSequenceComparison
{
    internal static bool AreEqual<TCollection, TElement>(TCollection? left, TCollection? right)
        where TCollection : class, IEnumerable<TElement>
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;

        return left.SequenceEqual(right, EqualityComparer<TElement>.Default);
    }

    internal static int HashOf<TCollection, TElement>(TCollection? value)
        where TCollection : class, IEnumerable<TElement>
    {
        if (value is null)
            return 0;

        var hash = new HashCode();
        foreach (var element in value)
            hash.Add(element);
        return hash.ToHashCode();
    }

    internal static TCollection Snapshot<TCollection, TElement>(TCollection value)
        where TCollection : class, IEnumerable<TElement>
    {
        if (value is null)
            return value!;

        object copy = value switch
        {
            TElement[] array => array.Clone(),
            ObservableCollection<TElement> observable => new ObservableCollection<TElement>(observable),
            Collection<TElement> collection => new Collection<TElement>(collection.ToList()),
            _ => new List<TElement>(value),
        };
        return (TCollection)copy;
    }

    /// <summary>The element type when the type is an array, List, IList, Collection or ObservableCollection of simple values.</summary>
    internal static Type? FindSimpleElementType(Type clrType)
    {
        Type? element = null;
        if (clrType.IsArray)
        {
            if (clrType.GetArrayRank() == 1 && clrType != typeof(byte[]))
                element = clrType.GetElementType();
        }
        else if (clrType.IsGenericType)
        {
            var definition = clrType.GetGenericTypeDefinition();
            if (definition == typeof(List<>)
                || definition == typeof(IList<>)
                || definition == typeof(Collection<>)
                || definition == typeof(ObservableCollection<>))
            {
                element = clrType.GetGenericArguments()[0];
            }
        }

        return element is not null && (element.IsValueType || element == typeof(string)) ? element : null;
    }
}
