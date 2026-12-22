using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace JSONColdStore.Infrastructure;

// A mapping for every CLR type. A list, array, set or dictionary of built-in values or plain classes, and a plain
// class that can change, has a comparer, so that a change inside it is saved. Every other type is left to EF Core's
// default, which compares a reference type by reference.
internal sealed class JsonColdStoreTypeMappingSource(TypeMappingSourceDependencies dependencies)
    : TypeMappingSource(dependencies)
{
    protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType is null)
            return null;

        var jsonValueReaderWriter = Dependencies.JsonValueReaderWriterSource.FindReaderWriter(clrType);
        var comparer = JsonColdStoreCollections.FindComparer(clrType);
        return new JsonColdStoreTypeMapping(
            clrType,
            comparer,
            comparer is null ? null : ValueComparer.CreateDefault(clrType, favorStructuralComparisons: true),
            jsonValueReaderWriter);
    }
}
