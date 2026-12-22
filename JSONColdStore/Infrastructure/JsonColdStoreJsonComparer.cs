using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace JSONColdStore.Infrastructure;

// A value that is not a plain value of EF Core (a Dictionary, a class of the user's own, a JsonDocument ...) is
// compared by the JSON the provider would write for it, and its snapshot is that JSON read back. A change inside
// it is then seen by SaveChanges, and an unchanged one writes nothing. A value that cannot be written and read
// back (JSON says no) is compared by reference, as before: the same as without a comparer.
internal sealed class JsonColdStoreJsonComparer<T>() : ValueComparer<T>(
    (left, right) => JsonColdStoreJsonComparison.AreEqual(left, right),
    value => JsonColdStoreJsonComparison.HashOf(value),
    value => JsonColdStoreJsonComparison.Snapshot(value))
{
}

internal static class JsonColdStoreJsonComparison
{
    internal static bool AreEqual<T>(T? left, T? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;

        try
        {
            return string.Equals(
                JsonColdStoreEntityRecordStore.ToJson(left),
                JsonColdStoreEntityRecordStore.ToJson(right),
                StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static int HashOf<T>(T? value)
    {
        if (value is null)
            return 0;

        try
        {
            return string.GetHashCode(JsonColdStoreEntityRecordStore.ToJson(value), StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }

    internal static T Snapshot<T>(T value)
    {
        if (value is null)
            return value;

        try
        {
            return (T)JsonColdStoreEntityRecordStore.ReadBack(value)!;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException or InvalidCastException)
        {
            return value;
        }
    }
}
