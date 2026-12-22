using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace JSONColdStore.Infrastructure;

// An OwnsMany without a key of its own has a shadow key (the owner's key and an Id) that EF generates. The
// provider does not generate keys for these: an item gets Id 0, which is what older versions
// stored for one item per owner, and a second item of the same owner is refused with a message that says
// what to do, where EF's own message names no way out.
internal sealed class JsonColdStoreValueGeneratorSelector(ValueGeneratorSelectorDependencies dependencies)
    : ValueGeneratorSelector(dependencies)
{
    protected override ValueGenerator? FindForType(IProperty property, ITypeBase typeBase, Type clrType)
    {
        if (property.IsShadowProperty()
            && typeBase is IEntityType owned
            && owned.IsOwned()
            && owned.FindOwnership() is { IsUnique: false } ownership
            && !ownership.Properties.Contains(property)
            && property.IsPrimaryKey()
            && (Nullable.GetUnderlyingType(clrType) ?? clrType) is var type
            && (type == typeof(int) || type == typeof(long) || type == typeof(short)))
        {
            return new JsonColdStoreOwnedKeyGenerator(property, ownership, clrType);
        }

        return base.FindForType(property, typeBase, clrType);
    }
}

internal sealed class JsonColdStoreOwnedKeyGenerator(IProperty property, IForeignKey ownership, Type clrType)
    : ValueGenerator
{
    public override bool GeneratesTemporaryValues => false;

    protected override object? NextValue(EntityEntry entry)
    {
        var zero = Convert.ChangeType(0, Nullable.GetUnderlyingType(clrType) ?? clrType);
        // EF's identity map says directly whether an item of this owner already has the key this one would get.
#pragma warning disable EF1001
        var key = property.DeclaringType is IEntityType declaring ? declaring.FindPrimaryKey()! : null;
        var existing = key is null
            ? null
            : entry.Context.GetService<IStateManager>().TryGetEntry(
                key,
                key.Properties
                    .Select(part => part == property ? zero : entry.Property(part.Name).CurrentValue)
                    .ToArray());
        if (existing is not null && !ReferenceEquals(existing.Entity, entry.Entity))
        {
            var navigation = ownership.PrincipalToDependent?.Name ?? property.DeclaringType.DisplayName();
            throw new InvalidOperationException(
                $"The owned collection '{ownership.PrincipalEntityType.DisplayName()}.{navigation}' has items without a key "
                + "of their own, and JSONColdStore does not generate keys for them: a second "
                + "item of one owner would get the same key as the first. Give the items a key that the application "
                + $"sets, for example OwnsMany(x => x.{navigation}, b => {{ b.WithOwner().HasForeignKey(\"OwnerId\"); "
                + "b.HasKey(\"OwnerId\", \"Sku\"); })");
        }
#pragma warning restore EF1001

        return zero;
    }
}
