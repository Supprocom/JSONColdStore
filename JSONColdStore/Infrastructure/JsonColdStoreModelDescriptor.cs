using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed record JsonColdStoreModelDescriptor(IReadOnlyList<JsonColdStoreEntityDescriptor> Entities)
{
    /// <summary>
    /// The descriptor of a context's model. Every save, query and library call builds this first, so a model
    /// that is refused is refused here each time. A model without a context is not checked: it may not have
    /// the type mappings the check reads.
    /// </summary>
    internal static JsonColdStoreModelDescriptor Create(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        JsonColdStoreConverterCheck.CheckOnce(context.Model);
        return Create(context.Model, JsonColdStoreEntityNames.For(context));
    }

    // Without a context there is no store to look at: every entity type has its full name.
    internal static JsonColdStoreModelDescriptor Create(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        return Create(model, GetFullName);
    }

    private static JsonColdStoreModelDescriptor Create(IModel model, Func<IEntityType, string> nameOf)
    {

        var entities = model.GetEntityTypes()
            .OrderBy(entityType => entityType.Name, StringComparer.Ordinal)
            .Select(entityType => CreateEntityDescriptor(entityType, nameOf) with { EntityType = entityType })
            .ToArray();

        return new JsonColdStoreModelDescriptor(entities);
    }

    internal JsonColdStoreEntityDescriptor FindEntity(Type clrType)
    {
        ArgumentNullException.ThrowIfNull(clrType);

        return Entities.FirstOrDefault(entity => !entity.IsSharedType && entity.ClrType == clrType)
            ?? throw new InvalidOperationException(
                $"The entity type '{clrType.FullName ?? clrType.Name}' is not part of the JSONColdStore model.");
    }

    // The entity type of the class; for a class that is only owned more than once, each place it is owned.
    internal IReadOnlyList<JsonColdStoreEntityDescriptor> FindEntities(Type clrType)
    {
        ArgumentNullException.ThrowIfNull(clrType);

        if (!typeof(IDictionary<string, object>).IsAssignableFrom(clrType)
            && !Entities.Any(entity => !entity.IsSharedType && entity.ClrType == clrType))
        {
            var owned = Entities
                .Where(entity => entity.ClrType == clrType && entity.EntityType?.IsOwned() == true)
                .ToArray();
            if (owned.Length > 0)
                return owned;
        }

        return [FindEntity(clrType)];
    }

    internal JsonColdStoreEntityDescriptor FindEntity(IEntityType entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        return Entities.FirstOrDefault(entity => string.Equals(entity.EntityType?.Name, entityType.Name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"The entity type '{entityType.Name}' is not part of the JSONColdStore model.");
    }

    internal JsonColdStoreEntityDescriptor FindEntity(string entityName)
    {
        if (string.IsNullOrWhiteSpace(entityName))
            throw new ArgumentException("An entity name is required.", nameof(entityName));

        return Entities.FirstOrDefault(entity => string.Equals(entity.EntityName, entityName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"The entity type '{entityName}' is not part of the JSONColdStore model.");
    }

    private static JsonColdStoreEntityDescriptor CreateEntityDescriptor(
        IEntityType entityType,
        Func<IEntityType, string> nameOf)
    {
        var primaryKey = entityType.FindPrimaryKey()
            ?? throw new NotSupportedException(
                $"JSONColdStore entity '{entityType.Name}' must define a primary key.");

        var propertiesByName = entityType.GetProperties()
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToDictionary(
                property => property.Name,
                property => CreatePropertyDescriptor(entityType, property, "property"),
                StringComparer.Ordinal);
        var properties = propertiesByName.Values.ToArray();
        var keyProperties = primaryKey.Properties
            .Select(property => propertiesByName[property.Name])
            .ToArray();
        var indexes = entityType.GetIndexes()
            .Select(index =>
            {
                var properties = index.Properties
                    .Select(property => propertiesByName[property.Name])
                    .ToArray();

                return new JsonColdStoreIndexDescriptor(
                    index.Properties.Select(property => property.Name).ToArray(),
                    properties,
                    index.IsUnique);
            })
            .OrderBy(index => string.Join("|", index.PropertyNames), StringComparer.Ordinal)
            .ToArray();
        var referenceNavigations = entityType.GetNavigations()
            .Where(navigation => !navigation.IsCollection && navigation.IsOnDependent)
            .Select(navigation => CreateReferenceNavigationDescriptor(navigation, propertiesByName))
            .Where(navigation => navigation is not null)
            .Cast<JsonColdStoreReferenceNavigationDescriptor>()
            .OrderBy(navigation => navigation.Name, StringComparer.Ordinal)
            .ToArray();
        var collectionNavigations = entityType.GetNavigations()
            .Where(navigation => navigation.IsCollection && !navigation.IsOnDependent)
            .Select(CreateCollectionNavigationDescriptor)
            .Where(navigation => navigation is not null)
            .Cast<JsonColdStoreCollectionNavigationDescriptor>()
            .OrderBy(navigation => navigation.Name, StringComparer.Ordinal)
            .ToArray();
        var skipCollectionNavigations = entityType.GetSkipNavigations()
            .Where(navigation => navigation.IsCollection)
            .Select(navigation => CreateSkipCollectionNavigationDescriptor(navigation, nameOf))
            .Where(navigation => navigation is not null)
            .Cast<JsonColdStoreSkipCollectionNavigationDescriptor>()
            .OrderBy(navigation => navigation.Name, StringComparer.Ordinal)
            .ToArray();

        return new JsonColdStoreEntityDescriptor(
            nameOf(entityType),
            entityType.ClrType,
            entityType.HasSharedClrType,
            properties,
            new JsonColdStoreKeyDescriptor(keyProperties),
            indexes,
            referenceNavigations,
            collectionNavigations,
            skipCollectionNavigations);
    }

    private static JsonColdStorePropertyDescriptor CreatePropertyDescriptor(
        IEntityType entityType,
        IProperty property,
        string usage)
    {
        var propertyInfo = property.PropertyInfo;
        if (propertyInfo?.GetIndexParameters().Length > 0)
            propertyInfo = null;

        var isShadowProperty = property.IsShadowProperty();
        if (propertyInfo is null && !entityType.HasSharedClrType && !isShadowProperty)
        {
            throw new NotSupportedException(
                $"JSONColdStore {usage} on entity '{entityType.Name}' must use CLR property-backed members.");
        }

        return new JsonColdStorePropertyDescriptor(
            property.Name,
            property.ClrType,
            propertyInfo,
            property,
            isShadowProperty);
    }

    private static string GetFullName(IEntityType entityType) =>
        !entityType.HasSharedClrType && !string.IsNullOrWhiteSpace(entityType.ClrType.FullName)
            ? entityType.ClrType.FullName
            : entityType.Name;

    private static JsonColdStoreReferenceNavigationDescriptor? CreateReferenceNavigationDescriptor(
        INavigation navigation,
        IReadOnlyDictionary<string, JsonColdStorePropertyDescriptor> propertiesByName)
    {
        var propertyInfo = navigation.PropertyInfo;
        if (propertyInfo is null || propertyInfo.GetIndexParameters().Length > 0)
            return null;

        var foreignKeyProperties = navigation.ForeignKey.Properties
            .Select(property => propertiesByName[property.Name])
            .ToArray();
        var principalKeyPropertyNames = navigation.ForeignKey.PrincipalKey.Properties
            .Select(property => property.Name)
            .ToArray();

        return new JsonColdStoreReferenceNavigationDescriptor(
            navigation.Name,
            navigation.TargetEntityType.ClrType,
            propertyInfo,
            foreignKeyProperties,
            principalKeyPropertyNames);
    }

    private static JsonColdStoreSkipCollectionNavigationDescriptor? CreateSkipCollectionNavigationDescriptor(
        ISkipNavigation navigation,
        Func<IEntityType, string> nameOf)
    {
        var propertyInfo = navigation.PropertyInfo;
        var inverse = navigation.Inverse;
        if (propertyInfo is null || inverse is null || propertyInfo.GetIndexParameters().Length > 0)
            return null;

        return new JsonColdStoreSkipCollectionNavigationDescriptor(
            navigation.Name,
            navigation.TargetEntityType.ClrType,
            propertyInfo,
            nameOf(navigation.JoinEntityType),
            navigation.ForeignKey.Properties.Select(property => property.Name).ToArray(),
            navigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray(),
            inverse.ForeignKey.Properties.Select(property => property.Name).ToArray(),
            inverse.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray());
    }

    private static JsonColdStoreCollectionNavigationDescriptor? CreateCollectionNavigationDescriptor(
        INavigation navigation)
    {
        var propertyInfo = navigation.PropertyInfo;
        if (propertyInfo is null || propertyInfo.GetIndexParameters().Length > 0)
            return null;

        return new JsonColdStoreCollectionNavigationDescriptor(
            navigation.Name,
            navigation.TargetEntityType.ClrType,
            propertyInfo,
            navigation.ForeignKey.Properties.Select(property => property.Name).ToArray(),
            navigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray());
    }
}

internal sealed record JsonColdStoreEntityDescriptor(
    string EntityName,
    Type ClrType,
    bool IsSharedType,
    IReadOnlyList<JsonColdStorePropertyDescriptor> Properties,
    JsonColdStoreKeyDescriptor Key,
    IReadOnlyList<JsonColdStoreIndexDescriptor> Indexes,
    IReadOnlyList<JsonColdStoreReferenceNavigationDescriptor> ReferenceNavigations,
    IReadOnlyList<JsonColdStoreCollectionNavigationDescriptor> CollectionNavigations,
    IReadOnlyList<JsonColdStoreSkipCollectionNavigationDescriptor> SkipCollectionNavigations)
{
    internal IEntityType? EntityType { get; init; }

    internal string CreateRecordId(object? keyValue) => Key.CreateRecordId(keyValue);

    internal string CreateRecordIdFromEntity(object entity, IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!ClrType.IsInstanceOfType(entity))
        {
            throw new InvalidOperationException(
                $"The entity instance is not assignable to '{ClrType.FullName ?? ClrType.Name}'.");
        }

        return Key.CreateRecordIdFromEntity(entity, updateEntry);
    }

    internal IReadOnlyDictionary<string, object?> CreateRecordPayload(
        object entity,
        IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!ClrType.IsInstanceOfType(entity))
        {
            throw new InvalidOperationException(
                $"The entity instance is not assignable to '{ClrType.FullName ?? ClrType.Name}'.");
        }

        return Properties.ToDictionary(
            property => property.Name,
            property => property.GetValue(entity, updateEntry),
            StringComparer.Ordinal);
    }

    internal JsonColdStoreIndexDescriptor FindSinglePropertyIndex(string propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
            throw new ArgumentException("An index property name is required.", nameof(propertyName));

        return Indexes.FirstOrDefault(index =>
                index.PropertyNames.Length == 1
                && string.Equals(index.PropertyNames[0], propertyName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"The entity type '{ClrType.FullName ?? ClrType.Name}' does not declare a JSONColdStore index on '{propertyName}'.");
    }

    internal JsonColdStoreReferenceNavigationDescriptor? FindReferenceNavigation(string navigationName) =>
        ReferenceNavigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, navigationName, StringComparison.Ordinal));

    internal JsonColdStoreCollectionNavigationDescriptor? FindCollectionNavigation(string navigationName) =>
        CollectionNavigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, navigationName, StringComparison.Ordinal));

    internal JsonColdStoreSkipCollectionNavigationDescriptor? FindSkipCollectionNavigation(string navigationName) =>
        SkipCollectionNavigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, navigationName, StringComparison.Ordinal));

    internal JsonColdStorePropertyDescriptor FindProperty(string propertyName) =>
        Properties.FirstOrDefault(property => string.Equals(property.Name, propertyName, StringComparison.Ordinal))
        ?? throw new InvalidOperationException(
            $"The JSONColdStore property '{propertyName}' is not mapped for '{EntityName}'.");
}

internal sealed record JsonColdStorePropertyDescriptor(
    string Name,
    Type ClrType,
    PropertyInfo? PropertyInfo,
    IProperty? Metadata = null,
    bool IsShadowProperty = false)
{
    internal object? GetValue(object entity, IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        // A record of an owned class that is owned more than once is read as a dictionary, though the class has the property.
        if (PropertyInfo is not null && PropertyInfo.DeclaringType!.IsInstanceOfType(entity))
        {
            // A new row version is on the entry until the save is accepted.
            return updateEntry is not null && Metadata is not null && JsonColdStoreConcurrencyTokens.IsGenerated(Metadata)
                ? updateEntry.GetCurrentValue(Metadata)
                : PropertyInfo.GetValue(entity);
        }

        if (entity is IReadOnlyDictionary<string, object?> readOnlyDictionary
            && readOnlyDictionary.TryGetValue(Name, out var readOnlyValue))
        {
            return readOnlyValue;
        }

        if (entity is IDictionary<string, object?> dictionary
            && dictionary.TryGetValue(Name, out var value))
        {
            return value;
        }

        if (updateEntry is not null)
        {
            if (Metadata is null)
                throw new InvalidOperationException(
                    $"The JSONColdStore property '{Name}' has no EF metadata.");

            return updateEntry.GetCurrentValue(Metadata);
        }

        if (IsShadowProperty
            && JsonColdStoreShadowPropertyStore.TryGet(entity, Name, out var shadowValue))
        {
            return shadowValue;
        }

        if (IsShadowProperty)
            return ClrType.IsValueType ? Activator.CreateInstance(ClrType) : null;

        throw new InvalidOperationException(
            $"The JSONColdStore property '{Name}' is not available on the shared-type entity instance.");
    }

    internal void SetValue(object entity, object? value)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (PropertyInfo is not null)
        {
            PropertyInfo.SetValue(entity, value);
            return;
        }

        if (entity is IDictionary<string, object?> dictionary)
        {
            dictionary[Name] = value;
            return;
        }

        if (entity is IDictionary<string, object> objectDictionary)
        {
            objectDictionary[Name] = value!;
            return;
        }

        if (IsShadowProperty)
        {
            JsonColdStoreShadowPropertyStore.Set(entity, Name, value);
            return;
        }

        throw new InvalidOperationException(
            $"The JSONColdStore property '{Name}' cannot be assigned on the shared-type entity instance.");
    }
}

internal static class JsonColdStoreShadowPropertyStore
{
    private sealed class ShadowValues
    {
        internal Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<object, ShadowValues> Values = new();

    internal static void Set(object entity, string propertyName, object? value)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        Values.GetOrCreateValue(entity).Values[propertyName] = value;
    }

    internal static bool TryGet(object entity, string propertyName, out object? value)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);

        if (Values.TryGetValue(entity, out var shadowValues)
            && shadowValues.Values.TryGetValue(propertyName, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

    internal static void ApplyTo(
        DbContext context,
        object entity,
        JsonColdStoreEntityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(descriptor);

        if (!Values.TryGetValue(entity, out var shadowValues))
            return;

        foreach (var property in descriptor.Properties.Where(property => property.IsShadowProperty))
        {
            if (shadowValues.Values.TryGetValue(property.Name, out var value))
                context.Entry(entity).Property(property.Name).CurrentValue = value;
        }
    }
}

internal sealed record JsonColdStoreKeyDescriptor(IReadOnlyList<JsonColdStorePropertyDescriptor> Properties)
{
    internal IReadOnlyList<string> PropertyNames { get; } = Properties.Select(property => property.Name).ToArray();

    internal IReadOnlyList<Type> ClrTypes { get; } = Properties.Select(property => property.ClrType).ToArray();

    internal string CreateRecordId(object? keyValue)
    {
        if (Properties.Count == 1)
            return CreateRecordIdPart(Properties[0].Name, keyValue);

        if (keyValue is IEnumerable<object?> keyValues)
            return CreateRecordId(keyValues.ToArray());

        throw new InvalidOperationException(
            "Composite JSONColdStore primary keys require one key value per key property.");
    }

    internal string CreateRecordIdFromEntity(object entity, IUpdateEntry? updateEntry = null) =>
        CreateRecordId(Properties.Select(property => property.GetValue(entity, updateEntry)).ToArray());

    private string CreateRecordId(IReadOnlyList<object?> keyValues)
    {
        if (keyValues.Count != Properties.Count)
        {
            throw new InvalidOperationException(
                "Composite JSONColdStore primary key value count must match the key property count.");
        }

        return string.Join(
            "\u001F",
            keyValues.Select((value, index) => CreateRecordIdPart(Properties[index].Name, value)));
    }

    private static string CreateRecordIdPart(string propertyName, object? keyValue)
    {
        if (keyValue is null)
            throw new InvalidOperationException(
                $"The JSONColdStore primary key '{propertyName}' cannot be null.");

        var value = Convert.ToString(keyValue, CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"The JSONColdStore primary key '{propertyName}' cannot be empty.");

        return value;
    }
}

internal sealed record JsonColdStoreIndexDescriptor(
    string[] PropertyNames,
    JsonColdStorePropertyDescriptor[] Properties,
    bool IsUnique)
{
    internal string StorageName => string.Join("__", PropertyNames);

    internal string CreateIndexKeyFromEntity(object entity, IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return CreateIndexKey(Properties.Select(property => property.GetValue(entity, updateEntry)));
    }

    internal string CreateIndexKeyFromValues(params object?[] values)
    {
        if (values.Length != PropertyNames.Length)
        {
            throw new ArgumentException(
                "Index value count must match the index property count.",
                nameof(values));
        }

        return CreateIndexKey(values);
    }

    private static string CreateIndexKey(IEnumerable<object?> values) =>
        string.Join(
            "\u001F",
            values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>"));
}

internal sealed record JsonColdStoreReferenceNavigationDescriptor(
    string Name,
    Type TargetClrType,
    PropertyInfo PropertyInfo,
    IReadOnlyList<JsonColdStorePropertyDescriptor> ForeignKeyProperties,
    IReadOnlyList<string> PrincipalKeyPropertyNames)
{
    internal object? CreateTargetKeyValue(object entity) =>
        CreateTargetKeyValueFrom(property => property.GetValue(entity));

    internal object? CreateTargetKeyValueFrom(Func<JsonColdStorePropertyDescriptor, object?> read)
    {
        var keyValues = ForeignKeyProperties
            .Select(read)
            .ToArray();
        return keyValues.Any(value => value is null)
            ? null
            : keyValues.Length == 1
                ? keyValues[0]
                : keyValues;
    }

    internal void SetValue(object entity, object? value)
    {
        ArgumentNullException.ThrowIfNull(entity);
        PropertyInfo.SetValue(entity, value);
    }
}

internal sealed record JsonColdStoreCollectionNavigationDescriptor(
    string Name,
    Type TargetClrType,
    PropertyInfo PropertyInfo,
    IReadOnlyList<string> ForeignKeyPropertyNames,
    IReadOnlyList<string> PrincipalKeyPropertyNames)
{
    internal object? CreateSourceKeyValue(
        JsonColdStoreEntityDescriptor targetDescriptor,
        object targetEntity) =>
        CreateSourceKeyValueFrom(
            propertyName => targetDescriptor.FindProperty(propertyName).GetValue(targetEntity));

    internal object? CreateSourceKeyValueFrom(Func<string, object?> read)
    {
        var keyValues = ForeignKeyPropertyNames
            .Select(read)
            .ToArray();
        return keyValues.Any(value => value is null)
            ? null
            : keyValues.Length == 1
                ? keyValues[0]
                : keyValues;
    }

    internal object? CreatePrincipalKeyValue(
        JsonColdStoreEntityDescriptor sourceDescriptor,
        object sourceEntity)
    {
        var keyValues = PrincipalKeyPropertyNames
            .Select(propertyName => sourceDescriptor.FindProperty(propertyName).GetValue(sourceEntity))
            .ToArray();
        return keyValues.Any(value => value is null)
            ? null
            : keyValues.Length == 1
                ? keyValues[0]
                : keyValues;
    }

    internal void SetCollection(object entity, IReadOnlyList<object> values)
    {
        JsonColdStoreCollectionAccessor.Set(PropertyInfo, Name, TargetClrType, entity, values);
    }
}

internal sealed record JsonColdStoreSkipCollectionNavigationDescriptor(
    string Name,
    Type TargetClrType,
    PropertyInfo PropertyInfo,
    string JoinEntityName,
    IReadOnlyList<string> JoinSourceForeignKeyPropertyNames,
    IReadOnlyList<string> SourcePrincipalKeyPropertyNames,
    IReadOnlyList<string> JoinTargetForeignKeyPropertyNames,
    IReadOnlyList<string> TargetPrincipalKeyPropertyNames)
{
    internal IReadOnlyList<object?> CreateSourceKeyValues(
        JsonColdStoreEntityDescriptor sourceDescriptor,
        object sourceEntity) =>
        SourcePrincipalKeyPropertyNames
            .Select(propertyName => sourceDescriptor.FindProperty(propertyName).GetValue(sourceEntity))
            .ToArray();

    internal object? CreateTargetKeyValue(
        JsonColdStoreEntityDescriptor joinDescriptor,
        object joinEntity)
    {
        var keyValues = JoinTargetForeignKeyPropertyNames
            .Select(propertyName => joinDescriptor.FindProperty(propertyName).GetValue(joinEntity))
            .ToArray();
        return keyValues.Any(value => value is null)
            ? null
            : keyValues.Length == 1
                ? keyValues[0]
                : keyValues;
    }

    internal bool JoinEntityMatchesSource(
        JsonColdStoreEntityDescriptor joinDescriptor,
        object joinEntity,
        IReadOnlyList<object?> sourceKeyValues)
    {
        if (JoinSourceForeignKeyPropertyNames.Count != sourceKeyValues.Count)
            return false;

        for (var index = 0; index < JoinSourceForeignKeyPropertyNames.Count; index++)
        {
            var joinValue = joinDescriptor
                .FindProperty(JoinSourceForeignKeyPropertyNames[index])
                .GetValue(joinEntity);
            if (!JsonColdStoreValueComparer.ValuesEqual(joinValue, sourceKeyValues[index]))
                return false;
        }

        return true;
    }

    internal void SetCollection(object entity, IReadOnlyList<object> values)
    {
        JsonColdStoreCollectionAccessor.Set(PropertyInfo, Name, TargetClrType, entity, values);
    }
}

internal static class JsonColdStoreCollectionAccessor
{
    internal static void Set(
        PropertyInfo propertyInfo,
        string name,
        Type targetClrType,
        object entity,
        IReadOnlyList<object> values)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var collection = propertyInfo.GetValue(entity);
        if (collection is null)
        {
            collection = Activator.CreateInstance(typeof(List<>).MakeGenericType(targetClrType))
                ?? throw new InvalidOperationException(
                    $"The include collection '{name}' could not be created.");
            propertyInfo.SetValue(entity, collection);
        }

        if (collection is IList list)
        {
            list.Clear();
            foreach (var value in values)
                list.Add(value);
            return;
        }

        var clear = collection.GetType().GetMethod(nameof(ICollection<object>.Clear), Type.EmptyTypes)
            ?? throw new InvalidOperationException(
                $"The include collection '{name}' cannot be cleared.");
        var add = collection.GetType().GetMethod(nameof(ICollection<object>.Add), [targetClrType])
            ?? throw new InvalidOperationException(
                $"The include collection '{name}' cannot be populated.");

        clear.Invoke(collection, null);
        foreach (var value in values)
            add.Invoke(collection, [value]);
    }
}

internal static class JsonColdStoreValueComparer
{
    internal static bool ValuesEqual(object? left, object? right)
    {
        if (Equals(left, right))
            return true;

        if (left is null || right is null)
            return false;

        // Two values of one type are equal or not by their value. Their text can be the same for different ones:
        // a DateTime's text ends at the second, and every byte[] has the text "System.Byte[]".
        if (left.GetType() == right.GetType())
            return StructuralComparisons.StructuralEqualityComparer.Equals(left, right);

        return string.Equals(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }
}
