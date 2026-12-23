using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace JSONColdStore.Infrastructure;

internal sealed record JsonColdStoreModelDescriptor(IReadOnlyList<JsonColdStoreEntityDescriptor> Entities)
{
    // The entities are read the way EF reads them (constructor binding, private and init setters, backing
    // fields): the instance comes from EF, the JSON only carries the property values. That is the one route.
    internal static JsonColdStoreModelDescriptor Create(DbContext context) =>
        Create(context, context.Model);

    // The model is the context's own; a test may give a model made by hand, which has no provider conventions.
    internal static JsonColdStoreModelDescriptor Create(DbContext context, IModel model)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(model);

        // Every save, query and library call builds this first. A refused model is refused here each time.
        JsonColdStoreConverterCheck.CheckOnce(model);
        RefuseNavigationsOfSharedClasses(model);

        var materializer = context.GetService<IStructuralTypeMaterializerSource>();
        var showsValues = JsonColdStoreSensitiveData.IsShown(context);
        var nameOf = JsonColdStoreEntityNames.For(context);
        var entities = model.GetEntityTypes()
            .OrderBy(entityType => entityType.Name, StringComparer.Ordinal)
            .Select(entityType => CreateEntityDescriptor(entityType, showsValues, nameOf) with
            {
                EntityType = entityType,
                Materializer = materializer,
                Context = context,
            })
            .ToArray();

        return new JsonColdStoreModelDescriptor(entities);
    }

    // Related records are looked up by class, which does not say which shared type is meant.
    private static void RefuseNavigationsOfSharedClasses(IModel model)
    {
        var joins = model.GetEntityTypes()
            .SelectMany(entityType => entityType.GetSkipNavigations())
            .Select(navigation => navigation.JoinEntityType)
            .ToHashSet();
        var refused = model.GetEntityTypes().FirstOrDefault(entityType =>
            entityType.HasSharedClrType
            && !entityType.IsOwned()
            && !joins.Contains(entityType)
            && !typeof(IDictionary<string, object>).IsAssignableFrom(entityType.ClrType)
            && (entityType.GetNavigations().Any(navigation => !navigation.ForeignKey.IsOwnership)
                || entityType.GetSkipNavigations().Any()));
        if (refused is not null)
        {
            throw new NotSupportedException(
                $"JSONColdStore does not support navigations on the shared-type entity '{refused.Name}'. "
                + "Use an ordinary entity type, or keep the foreign key and query the related records by it.");
        }
    }

    // The type a query starts from when it is a shared type: its class alone does not name it.
    private JsonColdStoreEntityDescriptor? SharedRoot { get; init; }

    internal JsonColdStoreModelDescriptor ForRoot(string? sharedEntityName) =>
        sharedEntityName is null
            ? this
            : this with { SharedRoot = Entities.First(entity => entity.EntityType?.Name == sharedEntityName) };

    internal bool HasConversions =>
        Entities.Any(entity => entity.Properties.Any(property => property.Conversion is not null));

    internal JsonColdStoreEntityDescriptor FindEntity(Type clrType)
    {
        ArgumentNullException.ThrowIfNull(clrType);

        if (SharedRoot is { } root && root.ClrType == clrType)
            return root;

        return Entities.FirstOrDefault(entity => !entity.IsSharedType && entity.ClrType == clrType)
            ?? throw new InvalidOperationException(
                $"The entity type '{clrType.FullName ?? clrType.Name}' is not part of the JSONColdStore model.");
    }

    // The one place that lists the types a read of this type looks into: the type itself and every type
    // derived from it, each read from its own folder as its own type.
    internal IReadOnlyList<JsonColdStoreEntityDescriptor> TypesToRead(JsonColdStoreEntityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.DerivedEntityNames.Count == 0)
            return [descriptor];

        return [descriptor, .. descriptor.DerivedEntityNames.Select(FindEntity)];
    }

    // Every type of the hierarchy the type belongs to: the keys of all of them share one key space.
    internal IReadOnlyList<JsonColdStoreEntityDescriptor> TypesOfHierarchy(JsonColdStoreEntityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.HierarchyEntityNames.Count <= 1)
            return [descriptor];

        return descriptor.HierarchyEntityNames.Select(FindEntity).ToArray();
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
        bool showsValues,
        Func<IEntityType, string> nameOf)
    {
        JsonColdStoreComplexValues.ThrowIfUnsupported(entityType);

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
                    index.IsUnique)
                {
                    DeclaringEntityName = nameOf(index.DeclaringEntityType),
                };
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
            // Also the principal's side of a one-to-one: its record is found as those of a collection are.
            .Where(navigation => !navigation.IsOnDependent
                && (navigation.IsCollection || !navigation.ForeignKey.IsOwnership))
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
            new JsonColdStoreKeyDescriptor(keyProperties) { ShowsValues = showsValues },
            indexes,
            referenceNavigations,
            collectionNavigations,
            skipCollectionNavigations,
            CreateOwnedNavigationDescriptors(entityType, nameOf))
        {
            DerivedEntityNames = entityType.GetDerivedTypes().Select(nameOf).ToArray(),
            HierarchyEntityNames = entityType.GetRootType().GetDerivedTypesInclusive().Select(nameOf).ToArray(),
            HasOwnedNavigationsHereOrBelow = entityType.GetDerivedTypesInclusive()
                .Any(type => CreateOwnedNavigationDescriptors(type, nameOf).Length > 0),
        };
    }

    // The owner's side of an ownership: the reference of an OwnsOne or the collection of an OwnsMany.
    private static JsonColdStoreOwnedNavigationDescriptor[] CreateOwnedNavigationDescriptors(
        IEntityType entityType,
        Func<IEntityType, string> nameOf) =>
        entityType.GetNavigations()
            .Where(navigation => !navigation.IsOnDependent
                && navigation.ForeignKey.IsOwnership
                && !navigation.IsShadowProperty())
            .Select(navigation => new JsonColdStoreOwnedNavigationDescriptor(
                navigation.Name,
                nameOf(navigation.TargetEntityType),
                navigation.TargetEntityType.ClrType,
                navigation,
                navigation.IsCollection,
                navigation.ForeignKey.Properties.Select(property => property.Name).ToArray(),
                navigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray()))
            .OrderBy(navigation => navigation.Name, StringComparer.Ordinal)
            .ToArray();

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
            isShadowProperty)
        {
            Conversion = JsonColdStorePropertyConversion.For(property),
        };
    }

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
            navigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray())
        {
            IsReference = !navigation.IsCollection,
        };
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
    IReadOnlyList<JsonColdStoreSkipCollectionNavigationDescriptor> SkipCollectionNavigations,
    IReadOnlyList<JsonColdStoreOwnedNavigationDescriptor>? OwnedNavigationList = null)
{
    internal IReadOnlyList<JsonColdStoreOwnedNavigationDescriptor> OwnedNavigations =>
        OwnedNavigationList ?? [];

    // Whether this type or a type derived from it has owned navigations: an instance read as this type may be of
    // a derived type.
    internal bool HasOwnedNavigationsHereOrBelow { get; init; }

    internal JsonColdStoreOwnedNavigationDescriptor? FindOwnedNavigation(string navigationName) =>
        OwnedNavigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, navigationName, StringComparison.Ordinal));

    // The storage names of the entity types derived from this one, and of every type of its hierarchy
    // (the root, and all types derived from the root). A record is stored under the name of its own type.
    internal IReadOnlyList<string> DerivedEntityNames { get; init; } = [];

    internal IReadOnlyList<string> HierarchyEntityNames { get; init; } = [];

    internal IEntityType? EntityType { get; init; }

    // Join rows and dictionary types have no class of their own to fill. A class that EF knows as a shared type (owned
    // more than once, or added with SharedTypeEntity) is a shared type too, but its records are objects of that class.
    internal bool IsReadAsDictionary => IsSharedType && typeof(IDictionary<string, object>).IsAssignableFrom(ClrType);

    internal IStructuralTypeMaterializerSource? Materializer { get; init; }

    internal DbContext? Context { get; init; }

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

    internal Dictionary<string, object?> CreateRecordPayload(
        object entity,
        IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!ClrType.IsInstanceOfType(entity))
        {
            throw new InvalidOperationException(
                $"The entity instance is not assignable to '{ClrType.FullName ?? ClrType.Name}'.");
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in Properties)
        {
            try
            {
                payload[property.Name] = property.ToStored(property.GetValue(entity, updateEntry));
            }
            catch (InvalidOperationException exception) when (property.IsConverted)
            {
                var key = Key.ShowPlainKey(Key.GetKeyValues(entity, updateEntry));
                throw new InvalidOperationException(
                    $"The value converter of '{EntityName}.{property.Name}' failed for the record with key {key}. "
                    + "Nothing was saved.",
                    exception);
            }
        }
        if (EntityType is not null)
            JsonColdStoreComplexValues.AddTo(EntityType, entity, payload);

        JsonColdStoreHalfCharacters.ThrowIfAny(this, payload, updateEntry);

        return payload;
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
    internal JsonColdStorePropertyConversion? Conversion { get; init; }

    internal bool IsConverted => Conversion is { Applied: true };

    // The type of the values as the files hold them.
    internal Type StoredType
    {
        get
        {
            if (!IsConverted)
                return ClrType;

            var provider = Conversion!.Converter.ProviderClrType;
            return Nullable.GetUnderlyingType(ClrType) is not null && provider.IsValueType
                && Nullable.GetUnderlyingType(provider) is null
                    ? typeof(Nullable<>).MakeGenericType(provider)
                    : provider;
        }
    }

    internal object? ToStored(object? value) => IsConverted ? Conversion!.ToProvider(value) : value;

    internal object? FromStored(System.Text.Json.JsonElement json, string entityName) =>
        IsConverted
            ? Conversion!.FromStored(json, ClrType, entityName, Name)
            : JsonColdStoreEntityRecordStore.ConvertJsonValue(json, ClrType, entityName, Name);

    internal object? GetValue(object entity, IUpdateEntry? updateEntry = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (PropertyInfo is not null)
        {
            // A new row version, a generated key and a foreign key that refers to one are on the entry until the
            // save is accepted.
            return updateEntry is not null && Metadata is not null
                && (JsonColdStoreConcurrencyTokens.IsGenerated(Metadata) || Metadata.IsKey() || Metadata.IsForeignKey())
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

    // A shadow property in a projection, as EntityEntry.GetDatabaseValues and Reload ask for it.
    internal static T Read<T>(object entity, string propertyName) =>
        TryGet(entity, propertyName, out var value) && value is not null ? (T)value : default!;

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
            return CreateRecordIdPart(0, keyValue);

        if (keyValue is IEnumerable<object?> keyValues)
            return CreateRecordIdCore(keyValues.ToArray());

        throw new InvalidOperationException(
            "Composite JSONColdStore primary keys require one key value per key property.");
    }

    internal string CreateRecordIdFromEntity(object entity, IUpdateEntry? updateEntry = null) =>
        CreateRecordIdFromValues(GetKeyValues(entity, updateEntry));

    // Key types whose text (Convert.ToString, invariant) is exact: different values give different text.
    // Every test for an entry is in JsonColdStoreKeyTextTests. Any other type is checked against the
    // stored record's own key (JsonColdStoreKeyCheck).
    private static readonly HashSet<Type> ExactTextTypes =
    [
        typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
        typeof(long), typeof(ulong), typeof(Guid), typeof(string), typeof(bool), typeof(char),
        typeof(DateOnly),
    ];

    // Types whose value is read back from a record as it was written. A key type of one's own is not
    // always: a struct with a constructor and no setters comes back as its default value.
    private static readonly HashSet<Type> ReadBackTypes =
    [
        typeof(float), typeof(double), typeof(decimal), typeof(DateTime), typeof(DateTimeOffset),
        typeof(TimeOnly), typeof(TimeSpan), typeof(byte[]),
    ];

    internal static bool ReadsBackExactly(Type clrType)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return HasExactText(type) || ReadBackTypes.Contains(type);
    }

    // A converted key is read back through its converter.
    internal bool ReadsBackExactly() =>
        Properties.All(property => property.IsConverted || ReadsBackExactly(property.ClrType));

    // The value of one key part as the files hold it. The value given is the model's.
    internal object? ToProviderKeyValue(int index, object? value) => Properties[index].ToStored(value);

    // A key of one integer or Guid always has a readable record name (digits, hyphen, lowercase hex).
    internal bool NeverEncodedName =>
        Properties.Count == 1
        && (Nullable.GetUnderlyingType(Properties[0].StoredType) ?? Properties[0].StoredType) is var type
        && (type == typeof(Guid) || type == typeof(byte) || type == typeof(sbyte) || type == typeof(short)
            || type == typeof(ushort) || type == typeof(int) || type == typeof(uint) || type == typeof(long)
            || type == typeof(ulong));

    private bool? _allPartsExact;
    private bool? _hasTextPart;

    internal static bool HasExactText(Type clrType)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return type.IsEnum || ExactTextTypes.Contains(type);
    }

    // False for a key that can never need the check, so that its saves cost nothing extra.
    internal bool CanNeedCheck =>
        !(_allPartsExact ??= Properties.All(property => HasExactText(property.StoredType)))
        || (Properties.Count > 1
            && (_hasTextPart ??= Properties.Any(property =>
                (Nullable.GetUnderlyingType(property.StoredType) ?? property.StoredType) == typeof(string)
                || property.StoredType == typeof(char))));

    // Whether the record name of these values may be shared with another key. A key with another
    // type than the allow-list does, and so does a composite key with a text part holding the
    // separator U+001F ("a\u001Fb","c" and "a","b\u001Fc" have one name).
    internal bool NeedsCheck(IReadOnlyList<object?> keyValues)
    {
        if (!(_allPartsExact ??= Properties.All(property => HasExactText(property.StoredType))))
            return true;

        if (Properties.Count == 1)
            return false;

        for (var index = 0; index < keyValues.Count; index++)
        {
            var value = ToProviderKeyValue(index, keyValues[index]);
            if (value is string text ? text.Contains('\u001F') : value is char character && character == '\u001F')
                return true;
        }

        return false;
    }

    internal object?[] GetKeyValues(object entity, IUpdateEntry? updateEntry = null) =>
        Properties.Select(property => property.GetValue(entity, updateEntry)).ToArray();

    internal IReadOnlyList<object?> ToKeyValues(object? keyValue)
    {
        if (Properties.Count == 1)
            return [keyValue];

        return keyValue is IEnumerable<object?> keyValues
            ? keyValues.ToArray()
            : throw new InvalidOperationException(
                "Composite JSONColdStore primary keys require one key value per key property.");
    }

    internal string CreateRecordIdFromValues(IReadOnlyList<object?> keyValues) => CreateRecordIdCore(keyValues);

    // The record name starts with these key parts: the text of the first values of the key.
    internal string CreateRecordIdPrefix(IReadOnlyList<object?> firstKeyValues) =>
        string.Join(
            "\u001F",
            firstKeyValues.Select((value, index) => CreateRecordIdPart(index, value)));

    // The same key means what EF Core's key comparer says, not equal text.
    internal bool KeysEqual(IReadOnlyList<object?> left, IReadOnlyList<object?> right)
    {
        if (left.Count != Properties.Count || right.Count != Properties.Count)
            return false;

        for (var index = 0; index < Properties.Count; index++)
        {
            var property = Properties[index];
            var comparer = property.Metadata?.GetKeyValueComparer();
            var a = left[index];
            var b = right[index];
            var equal = comparer is not null
                && property.ClrType.IsInstanceOfType(a)
                && property.ClrType.IsInstanceOfType(b)
                    ? comparer.Equals(a, b)
                    : System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(a, b);
            if (!equal)
                return false;
        }

        return true;
    }

    // The hash that goes with KeysEqual: equal keys give the same one, however their values are written.
    internal int KeyHash(IReadOnlyList<object?> keyValues)
    {
        var hash = new HashCode();
        for (var index = 0; index < Properties.Count; index++)
        {
            var property = Properties[index];
            var comparer = property.Metadata?.GetKeyValueComparer();
            var value = keyValues[index];
            hash.Add(comparer is not null && property.ClrType.IsInstanceOfType(value)
                ? comparer.GetHashCode(value)
                : value is null
                    ? 0
                    : System.Collections.StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
        }

        return hash.ToHashCode();
    }

    // Used where records are matched by name in a dictionary: the name of an exact-text key, and for a
    // checked key the name and the exact text, so that two keys with one name stay apart.
    internal string CreateLookupKey(object? keyValue)
    {
        var keyValues = ToKeyValues(keyValue);
        var recordId = CreateRecordIdFromValues(keyValues);
        return NeedsCheck(keyValues) ? recordId + "\u0000" + DescribeKey(keyValues) : recordId;
    }

    // Whether messages may name the values of a key or property (EnableSensitiveDataLogging).
    internal bool ShowsValues { get; init; }

    internal string ShowKey(IReadOnlyList<object?> keyValues) => Show(ShowsValues ? DescribeKey(keyValues) : "");

    // Without the property's converter: for a message about a converter that failed.
    internal string ShowPlainKey(IReadOnlyList<object?> keyValues) => Show(ShowsValues
        ? "(" + string.Join(", ", keyValues.Select(value => value is byte[] bytes
            ? Convert.ToHexString(bytes)
            : Convert.ToString(value, CultureInfo.InvariantCulture))) + ")"
        : "");

    // A text that holds a key, or the names of the key's properties in its place.
    internal string Show(string key) =>
        ShowsValues ? key : "{'" + string.Join("', '", PropertyNames) + "'} (EnableSensitiveDataLogging shows the value)";

    // The exact text of a key, for messages with EnableSensitiveDataLogging: fractions of a second, every byte, U+001F visible.
    // A key with a value converter is shown by its converted value (a type of its own has no text of
    // its own: every value reads as the type name).
    internal string DescribeKey(IReadOnlyList<object?> keyValues)
    {
        var parts = keyValues.Select((value, index) =>
        {
            var converter = index < Properties.Count ? Properties[index].Metadata?.GetValueConverter() : null;
            return DescribePart(value is not null && converter is not null ? converter.ConvertToProvider(value) : value);
        }).ToArray();
        return parts.Length == 1 ? parts[0] : "(" + string.Join(", ", parts) + ")";
    }

    private static string DescribePart(object? value) => value switch
    {
        null => "null",
        string text => "\"" + text.Replace("\u001F", "\\u001F", StringComparison.Ordinal) + "\"",
        DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly timeOnly => timeOnly.ToString("O", CultureInfo.InvariantCulture),
        TimeSpan timeSpan => timeSpan.ToString("c", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? value.ToString() ?? "",
    };

    private string CreateRecordIdCore(IReadOnlyList<object?> keyValues)
    {
        if (keyValues.Count != Properties.Count)
        {
            throw new InvalidOperationException(
                "Composite JSONColdStore primary key value count must match the key property count.");
        }

        return string.Join(
            "\u001F",
            keyValues.Select((value, index) => CreateRecordIdPart(index, value)));
    }

    private string CreateRecordIdPart(int index, object? modelValue)
    {
        var propertyName = Properties[index].Name;
        object? keyValue;
        try
        {
            if (Properties[index].IsConverted && !Properties[index].Conversion!.IsStable(modelValue))
                throw Properties[index].Conversion!.Unstable("a key");

            keyValue = ToProviderKeyValue(index, modelValue);
        }
        catch (InvalidOperationException exception) when (exception.InnerException is not null)
        {
            throw new InvalidOperationException(
                $"{exception.Message} The key: {ShowPlainKey([modelValue])}.",
                exception);
        }
        return CreateRecordIdPart(
            propertyName,
            Properties[index].IsConverted && keyValue is byte[] bytes ? Convert.ToHexString(bytes) : keyValue);
    }

    /// <summary>The text of one key part, of the value as the files hold it.</summary>
    internal static string CreateRecordIdPart(string propertyName, object? keyValue)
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

    // The entity type that declares the index: a unique index holds over that type and every type derived from it.
    internal string DeclaringEntityName { get; init; } = string.Empty;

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

    private string CreateIndexKey(IEnumerable<object?> values) =>
        string.Join(
            "\u001F",
            values.Select((value, position) =>
            {
                var property = Properties[position];
                // An index of such values would find nothing and never match the records.
                if (property.IsConverted && !property.Conversion!.IsStable(value))
                    throw property.Conversion!.Unstable("an index");

                return IndexText(property, value);
            }));

    private static string IndexText(JsonColdStorePropertyDescriptor property, object? modelValue)
    {
        var value = property.ToStored(modelValue);
        return property.IsConverted && value is byte[] bytes
            ? Convert.ToHexString(bytes)
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
    }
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

    // The principal's side of a one-to-one: one record, not a collection.
    internal bool IsReference { get; init; }

    internal void SetCollection(object entity, IReadOnlyList<object> values)
    {
        if (IsReference)
        {
            PropertyInfo.SetValue(entity, values.Count > 0 ? values[0] : null);
            return;
        }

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

    // The source key a join record holds; null when a part of it is missing.
    internal object?[]? CreateJoinSourceKeyValues(JsonColdStoreEntityDescriptor joinDescriptor, object joinEntity)
    {
        var values = JoinSourceForeignKeyPropertyNames
            .Select(propertyName => joinDescriptor.FindProperty(propertyName).GetValue(joinEntity))
            .ToArray();
        return values.Any(value => value is null) ? null : values;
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

        Fill(collection, name, targetClrType, values);
    }

    internal static void Fill(object collection, string name, Type targetClrType, IReadOnlyList<object> values)
    {
        if (collection is IList list && !list.IsReadOnly && !list.IsFixedSize)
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

        // Two values of a built-in type are equal or not by their value. Their text can be the same for
        // different values (a DateTime's text ends at the second), so it is only for other types.
        if (left.GetType() == right.GetType() && JsonColdStoreKeyDescriptor.ReadsBackExactly(left.GetType()))
            return StructuralComparisons.StructuralEqualityComparer.Equals(left, right);

        return string.Equals(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }
}
