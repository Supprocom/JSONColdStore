using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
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
        foreach (var other in entry.Context.ChangeTracker.Entries())
        {
            if (other.Metadata != property.DeclaringType || ReferenceEquals(other.Entity, entry.Entity))
                continue;

            if (Equals(other.Property(property.Name).CurrentValue, zero)
                && ownership.Properties.All(key => Equals(
                    other.Property(key.Name).CurrentValue,
                    entry.Property(key.Name).CurrentValue)))
            {
                var navigation = ownership.PrincipalToDependent?.Name ?? property.DeclaringType.DisplayName();
                throw new InvalidOperationException(
                    $"The owned collection '{ownership.PrincipalEntityType.DisplayName()}.{navigation}' has items without a key "
                    + "of their own, and JSONColdStore does not generate keys for them: a second "
                    + "item of one owner would get the same key as the first. Give the items a key that the application "
                    + $"sets, for example OwnsMany(x => x.{navigation}, b => {{ b.WithOwner().HasForeignKey(\"OwnerId\"); "
                    + "b.HasKey(\"OwnerId\", \"Sku\"); })");
            }
        }

        return zero;
    }
}
