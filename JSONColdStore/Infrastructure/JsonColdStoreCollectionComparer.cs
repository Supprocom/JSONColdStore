using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Reflection;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Infrastructure;

// A comparer of the provider's own, for change detection only. A filter compares the values as it did without one.
internal interface IJsonColdStoreChangeComparer;

// A list, array, set or dictionary of built-in values or plain classes (nested collections of them too).
// It is equal to its snapshot when it holds the same elements, as they are stored, in the order they are
// enumerated; the snapshot is a copy of the same type. A collection that cannot be copied as its own type (a Stack,
// a collection class of the app's own) is its own snapshot, so it is compared by reference, as without a comparer.
internal sealed class JsonColdStoreCollectionComparer<TCollection, TElement>() : ValueComparer<TCollection>(
    (left, right) => JsonColdStoreCollections<TCollection, TElement>.AreEqual(left, right),
    value => JsonColdStoreCollections<TCollection, TElement>.HashOf(value),
    value => JsonColdStoreCollections<TCollection, TElement>.Copy(value)),
    IJsonColdStoreChangeComparer
    where TCollection : class, IEnumerable<TElement>
{
}

internal static class JsonColdStoreCollections
{
    /// <summary>
    /// The comparer of a collection of built-in values or plain classes, or of a plain class that can change, or
    /// null when the type is neither.
    /// </summary>
    internal static ValueComparer? FindComparer(Type clrType)
    {
        // byte[]: EF Core's InMemory provider does not see a change of one element either.
        if (clrType == typeof(byte[]))
            return null;

        if (FindElementType(clrType) is { } element)
        {
            return (ValueComparer)Activator.CreateInstance(
                typeof(JsonColdStoreCollectionComparer<,>).MakeGenericType(clrType, element))!;
        }

        return JsonColdStorePlainTypes.IsPlain(clrType) && !JsonColdStorePlainTypes.CannotChange(clrType)
            ? (ValueComparer)Activator.CreateInstance(typeof(JsonColdStorePlainComparer<>).MakeGenericType(clrType))!
            : null;
    }

    internal static Type? FindElementType(Type type, Func<Type, bool>? isElement = null)
    {
        isElement ??= IsElement;
        if (type.IsArray)
            return type.IsSZArray && isElement(type.GetElementType()!) ? type.GetElementType() : null;

        if (!type.IsGenericType)
            return null;

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if (definition == typeof(List<>)
            || definition == typeof(IList<>)
            || definition == typeof(ICollection<>)
            || definition == typeof(IEnumerable<>)
            || definition == typeof(IReadOnlyList<>)
            || definition == typeof(IReadOnlyCollection<>)
            || definition == typeof(Collection<>)
            || definition == typeof(ObservableCollection<>)
            || definition == typeof(HashSet<>)
            || definition == typeof(ISet<>)
            || definition == typeof(IReadOnlySet<>)
            || definition == typeof(SortedSet<>))
        {
            return isElement(arguments[0]) ? arguments[0] : null;
        }

        if (definition == typeof(Dictionary<,>)
            || definition == typeof(IDictionary<,>)
            || definition == typeof(IReadOnlyDictionary<,>)
            || definition == typeof(SortedDictionary<,>)
            || definition == typeof(SortedList<,>))
        {
            return IsBuiltIn(arguments[0]) && isElement(arguments[1])
                ? typeof(KeyValuePair<,>).MakeGenericType(arguments)
                : null;
        }

        return null;
    }

    private static bool IsElement(Type type) =>
        IsBuiltIn(type) || FindElementType(type) is not null || JsonColdStorePlainTypes.IsPlain(type);

    internal static bool IsBuiltIn(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsEnum
            || (type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr))
            || type == typeof(string) || type == typeof(decimal) || type == typeof(Half)
            || type == typeof(Int128) || type == typeof(UInt128)
            || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan)
            || type == typeof(Uri) || type == typeof(Version);
    }
}

// Two elements are the same when they are stored the same: Equals is not enough for that.
internal static class JsonColdStoreElements<T>
{
    internal static readonly Func<T, T, bool> Same = CreateSame();

    internal static readonly Func<T, T> Copy = CreateCopy();

    private static Func<T, T, bool> CreateSame()
    {
        var type = typeof(T);
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Call<Func<T, T, bool>>(nameof(SameNullable), underlying);

        if (type == typeof(DateTime))
            return (Func<T, T, bool>)(object)new Func<DateTime, DateTime, bool>((a, b) => a.Ticks == b.Ticks && a.Kind == b.Kind);
        if (type == typeof(DateTimeOffset))
            return (Func<T, T, bool>)(object)new Func<DateTimeOffset, DateTimeOffset, bool>((a, b) => a.EqualsExact(b));
        if (type == typeof(decimal))
        {
            return (Func<T, T, bool>)(object)new Func<decimal, decimal, bool>(
                (a, b) => a == b && a.Scale == b.Scale && decimal.IsNegative(a) == decimal.IsNegative(b));
        }

        if (type == typeof(double))
        {
            return (Func<T, T, bool>)(object)new Func<double, double, bool>(
                (a, b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b));
        }

        if (type == typeof(float))
        {
            return (Func<T, T, bool>)(object)new Func<float, float, bool>(
                (a, b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b));
        }

        if (type == typeof(Half))
        {
            return (Func<T, T, bool>)(object)new Func<Half, Half, bool>(
                (a, b) => BitConverter.HalfToInt16Bits(a) == BitConverter.HalfToInt16Bits(b));
        }

        // Uri.Equals leaves out the fragment and the case of the host; the text as given is what is stored.
        if (type == typeof(Uri))
            return (a, b) => string.Equals(((object?)a as Uri)?.OriginalString, ((object?)b as Uri)?.OriginalString, StringComparison.Ordinal);

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return Call<Func<T, T, bool>>(nameof(SamePair), type.GetGenericArguments());

        if (JsonColdStoreCollections.IsBuiltIn(type))
            return EqualityComparer<T>.Default.Equals;

        if (JsonColdStoreCollections.FindElementType(type) is not { } element)
            return (a, b) => JsonColdStorePlainTypes.Same(a, b);

        return (Func<T, T, bool>)Delegate.CreateDelegate(
            typeof(Func<T, T, bool>),
            typeof(JsonColdStoreCollections<,>).MakeGenericType(type, element)
                .GetMethod("AreEqual", BindingFlags.Static | BindingFlags.NonPublic)!);
    }

    private static Func<T, T> CreateCopy()
    {
        var type = typeof(T);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return Call<Func<T, T>>(nameof(CopyPair), type.GetGenericArguments());

        if (JsonColdStoreCollections.IsBuiltIn(type))
            return value => value;

        if (JsonColdStoreCollections.FindElementType(type) is not { } element)
            return value => value is null ? value : (T)JsonColdStorePlainTypes.CopyOf(value);

        return (Func<T, T>)Delegate.CreateDelegate(
            typeof(Func<T, T>),
            typeof(JsonColdStoreCollections<,>).MakeGenericType(type, element)
                .GetMethod("Copy", BindingFlags.Static | BindingFlags.NonPublic)!);
    }

    private static TDelegate Call<TDelegate>(string factory, params Type[] arguments) =>
        (TDelegate)typeof(JsonColdStoreElements<T>)
            .GetMethod(factory, BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(arguments)
            .Invoke(null, null)!;

    private static Func<TValue?, TValue?, bool> SameNullable<TValue>()
        where TValue : struct =>
        (a, b) => a.HasValue == b.HasValue && (!a.HasValue || JsonColdStoreElements<TValue>.Same(a.Value, b!.Value));

    private static Func<KeyValuePair<TKey, TValue>, KeyValuePair<TKey, TValue>, bool> SamePair<TKey, TValue>() =>
        (a, b) => JsonColdStoreElements<TKey>.Same(a.Key, b.Key) && JsonColdStoreElements<TValue>.Same(a.Value, b.Value);

    private static Func<KeyValuePair<TKey, TValue>, KeyValuePair<TKey, TValue>> CopyPair<TKey, TValue>() =>
        pair => new KeyValuePair<TKey, TValue>(pair.Key, JsonColdStoreElements<TValue>.Copy(pair.Value));
}

internal static class JsonColdStoreCollections<TCollection, TElement>
    where TCollection : class, IEnumerable<TElement>
{
    private static readonly ConcurrentDictionary<Type, Func<TCollection, TCollection>> Dictionaries = new();

    internal static bool AreEqual(TCollection? left, TCollection? right)
    {
        if (ReferenceEquals(left, right))
            return true;

        // another type is another instance, which is saved without a comparer too
        if (left is null || right is null || left.GetType() != right.GetType())
            return false;

        using var first = left.GetEnumerator();
        using var second = right.GetEnumerator();
        while (first.MoveNext())
        {
            if (!second.MoveNext() || !JsonColdStoreElements<TElement>.Same(first.Current, second.Current))
                return false;
        }

        return !second.MoveNext();
    }

    internal static int HashOf(TCollection? value) => value is ICollection<TElement> collection ? collection.Count : 0;

    internal static TCollection Copy(TCollection value)
    {
        if (value is null)
            return value!;

        var type = value.GetType();
        var copy = JsonColdStoreElements<TElement>.Copy;
        object? result = null;
        if (type == typeof(TElement[]))
            result = ((TElement[])(object)value).Select(copy).ToArray();
        else if (type == typeof(List<TElement>))
            result = value.Select(copy).ToList();
        else if (type == typeof(ObservableCollection<TElement>))
            result = new ObservableCollection<TElement>(value.Select(copy));
        else if (type == typeof(Collection<TElement>))
            result = new Collection<TElement>(value.Select(copy).ToList());
        else if (type == typeof(HashSet<TElement>))
            result = new HashSet<TElement>(value.Select(copy), ((HashSet<TElement>)(object)value).Comparer);
        else if (type == typeof(SortedSet<TElement>))
            result = new SortedSet<TElement>(value.Select(copy), ((SortedSet<TElement>)(object)value).Comparer);
        else if (typeof(TElement).IsGenericType && typeof(TElement).GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return Dictionaries.GetOrAdd(type, CreateDictionaryCopy)(value);

        // any other type: the instance itself
        return result is null ? value : (TCollection)result;
    }

    private static Func<TCollection, TCollection> CreateDictionaryCopy(Type type)
    {
        if (!type.IsGenericType)
            return value => value;

        var definition = type.GetGenericTypeDefinition();
        var method = definition == typeof(Dictionary<,>) ? nameof(CopyDictionary)
            : definition == typeof(SortedDictionary<,>) ? nameof(CopySortedDictionary)
            : definition == typeof(SortedList<,>) ? nameof(CopySortedList)
            : null;

        return method is null
            ? value => value
            : (Func<TCollection, TCollection>)Delegate.CreateDelegate(
                typeof(Func<TCollection, TCollection>),
                typeof(JsonColdStoreCollections<TCollection, TElement>)
                    .GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(typeof(TElement).GetGenericArguments()));
    }

    private static TCollection CopyDictionary<TKey, TValue>(TCollection value)
        where TKey : notnull
    {
        var source = (Dictionary<TKey, TValue>)(object)value;
        var copy = new Dictionary<TKey, TValue>(source.Count, source.Comparer);
        foreach (var pair in source)
            copy.Add(pair.Key, JsonColdStoreElements<TValue>.Copy(pair.Value));
        return (TCollection)(object)copy;
    }

    private static TCollection CopySortedDictionary<TKey, TValue>(TCollection value)
        where TKey : notnull
    {
        var source = (SortedDictionary<TKey, TValue>)(object)value;
        var copy = new SortedDictionary<TKey, TValue>(source.Comparer);
        foreach (var pair in source)
            copy.Add(pair.Key, JsonColdStoreElements<TValue>.Copy(pair.Value));
        return (TCollection)(object)copy;
    }

    private static TCollection CopySortedList<TKey, TValue>(TCollection value)
        where TKey : notnull
    {
        var source = (SortedList<TKey, TValue>)(object)value;
        var copy = new SortedList<TKey, TValue>(source.Count, source.Comparer);
        foreach (var pair in source)
            copy.Add(pair.Key, JsonColdStoreElements<TValue>.Copy(pair.Value));
        return (TCollection)(object)copy;
    }
}
