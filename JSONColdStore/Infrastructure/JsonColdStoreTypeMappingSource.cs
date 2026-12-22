using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace JSONColdStore.Infrastructure;

// A mapping for every CLR type, as before; what is new is the comparer, so that a change inside a value is seen:
// a list or array of simple values by its elements, anything else that is not immutable
// by the JSON the provider would write for it.
internal sealed class JsonColdStoreTypeMappingSource(TypeMappingSourceDependencies dependencies)
    : TypeMappingSource(dependencies)
{
    protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType is null)
            return null;

        var jsonValueReaderWriter = Dependencies.JsonValueReaderWriterSource.FindReaderWriter(clrType);
        var comparer = FindComparer(clrType);
        return new JsonColdStoreTypeMapping(
            clrType,
            comparer,
            comparer is null ? null : ValueComparer.CreateDefault(clrType, favorStructuralComparisons: true),
            jsonValueReaderWriter);
    }

    private static ValueComparer? FindComparer(Type clrType)
    {
        if (clrType.IsValueType
            || clrType == typeof(string)
            || clrType == typeof(Uri)
            || clrType == typeof(Version)
            || clrType == typeof(Type))
        {
            return null;
        }

        // byte[]: EF Core's InMemory provider does not see a change of one element either (it saves 0 entries),
        // so it stays as it was: only a new array counts.
        if (clrType == typeof(byte[]))
            return null;

        var element = JsonColdStoreSequenceComparison.FindSimpleElementType(clrType);
        var comparerType = element is null
            ? typeof(JsonColdStoreJsonComparer<>).MakeGenericType(clrType)
            : typeof(JsonColdStoreSequenceComparer<,>).MakeGenericType(clrType, element);
        return (ValueComparer)Activator.CreateInstance(comparerType)!;
    }
}
