using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Refuses a model with value converters this provider would silently ignore.
/// </summary>
internal static class JsonColdStoreConverterCheck
{
    internal const string AnnotationName = "JSONColdStore:StoreWithoutConverter";

    // EF's own built-in converters that the provider may ignore, because the app gets the same values and the
    // same rows as with EF's InMemory provider. Each one is compared by exact type, never by assembly, so a
    // class derived from one of them is refused. Open generic types stand for exactly their closed forms.
    private static readonly HashSet<Type> AllowedTypes =
    [
        typeof(EnumToNumberConverter<,>),
        typeof(EnumToStringConverter<>),
    ];

    private static readonly ConditionalWeakTable<IModel, object> Checked = new();

    internal static bool IsAllowedType(Type converterType)
    {
        ArgumentNullException.ThrowIfNull(converterType);

        return AllowedTypes.Contains(
            converterType.IsGenericType ? converterType.GetGenericTypeDefinition() : converterType);
    }

    internal static void CheckOnce(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (Checked.TryGetValue(model, out _))
            return;

        Check(model);

        // Not prepared for use yet: its type mappings are still to be looked at.
        if (!HasTypeMappings(model))
            return;

        // Two contexts may use one model for the first time together: the second to finish has nothing to add.
        Checked.TryAdd(model, new object());
    }

    internal static void Check(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var found = new List<string>();
        var hasTypeMappings = HasTypeMappings(model);
        foreach (var entityType in model.GetEntityTypes().OrderBy(t => t.DisplayName(), StringComparer.Ordinal))
            CheckType(entityType, entityType.DisplayName(), hasTypeMappings, found, insideComplex: false);

        if (found.Count > 0)
            throw new InvalidOperationException(BuildMessage(found));
    }

    internal static string BuildMessage(IReadOnlyList<string> found)
    {
        var text = new StringBuilder();
        text.Append("JSONColdStore doesn't apply value converters to elements of a collection or inside a complex type, "
            + "so these values would be stored as they are:");
        foreach (var item in found)
            text.Append('\n').Append("  ").Append(item);

        text.Append('\n').Append(
            "If a converter protects a value, for example by encrypting it, earlier values already lie readable "
            + "in the store's records, indexes, snapshots, backups and quarantine. ");
        text.Append("To protect the values, give the store its own encryption key. "
            + "Use UseEncryptionKey on JsonColdStoreOptionsBuilder. ");
        text.Append("Once the store has a key, or if the converter protects nothing, allow the converter on the property with this line:\n  ")
            .Append(".HasAnnotation(\"" + AnnotationName + "\", true)");
        return text.ToString();
    }

    // A converter on a property of an entity is applied. One on elements of a collection, or inside a
    // complex type, is not: those are refused.
    private static void CheckType(
        ITypeBase typeBase,
        string path,
        bool hasTypeMappings,
        List<string> found,
        bool insideComplex)
    {
        foreach (var property in typeBase.GetDeclaredProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (IsPermitted(property))
                continue;

            var propertyPath = path + "." + property.Name;
            var converter = FindConverter(property, hasTypeMappings);
            if (insideComplex && converter is not null && !IsAllowedType(converter.GetType()))
                found.Add(propertyPath + " (" + Describe(converter) + ")");

            var elementConverters = new List<Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter?>();
            if (property.GetElementType() is { } element)
                elementConverters.Add(FindConverter(element, hasTypeMappings));

            for (var mapping = hasTypeMappings ? property.FindTypeMapping()?.ElementTypeMapping : null;
                 mapping is not null;
                 mapping = mapping.ElementTypeMapping)
            {
                elementConverters.Add(mapping.Converter);
            }

            foreach (var elementConverter in elementConverters)
            {
                if (elementConverter is not null && !IsAllowedType(elementConverter.GetType()))
                {
                    found.Add(propertyPath + ", elements (" + Describe(elementConverter) + ")");
                    break;
                }
            }
        }

        foreach (var complex in typeBase.GetDeclaredComplexProperties().OrderBy(c => c.Name, StringComparer.Ordinal))
            CheckType(complex.ComplexType, path + "." + complex.Name, hasTypeMappings, found, insideComplex: true);
    }

    private static bool IsPermitted(IReadOnlyPropertyBase property) =>
        property.FindAnnotation(AnnotationName)?.Value is true;

    // The model of a context always has its type mappings here. One built by hand and only finalized has nothing to
    // make them with: its converters are those set on the properties.
    internal static bool HasTypeMappings(IModel model)
    {
        try
        {
            _ = model.GetModelDependencies();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter? FindConverter(
        IReadOnlyProperty property,
        bool hasTypeMappings) =>
        property.GetValueConverter() ?? (hasTypeMappings ? property.FindTypeMapping()?.Converter : null);

    private static Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter? FindConverter(
        IReadOnlyElementType element,
        bool hasTypeMappings) =>
        element.GetValueConverter() ?? (hasTypeMappings ? element.FindTypeMapping()?.Converter : null);

    private static string Describe(Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter converter)
    {
        var type = converter.GetType();
        return type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(a => a.Name)) + ">"
            : type.Name;
    }
}
