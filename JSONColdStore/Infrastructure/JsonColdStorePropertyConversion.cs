using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JSONColdStore.Infrastructure;

/// <summary>The value converter of one property, and whether the stored values of its type are in its form.</summary>
internal sealed class JsonColdStorePropertyConversion(ValueConverter converter, string displayName)
{
    /// <summary>
    /// Says what the stored values are when <c>_model.json</c> is missing: true, converted; false, not yet.
    /// </summary>
    internal const string StoredAnnotationName = "JSONColdStore:StoredValuesConverted";

    internal ValueConverter Converter { get; } = converter;

    internal bool? StatedConverted { get; init; }

    // False while the store still holds this property's values as they are (written before converters were
    // applied). Reads then take them as they are, and the first save converts them.
    internal bool Applied { get; set; } = true;

    /// <summary>The converter the provider applies to a property, or null: it has none, or the model opts out.</summary>
    internal static JsonColdStorePropertyConversion? For(IProperty property)
    {
        if (property.FindAnnotation(JsonColdStoreConverterCheck.AnnotationName)?.Value is true)
            return null;

        var converter = property.GetValueConverter()
            ?? (property.DeclaringType.Model is IModel model && JsonColdStoreConverterCheck.HasTypeMappings(model)
                ? property.FindTypeMapping()?.Converter
                : null);
        return converter is null
            ? null
            : new JsonColdStorePropertyConversion(converter, property.DeclaringType.DisplayName() + "." + property.Name)
            {
                StatedConverted = property.FindAnnotation(StoredAnnotationName)?.Value as bool?,
            };
    }

    internal object? ToProvider(object? value)
    {
        if (value is null && !Converter.ConvertsNulls)
            return null;

        try
        {
            return Converter.ConvertToProvider(value);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"The value converter of '{displayName}' failed on a value. Nothing was saved.",
                exception);
        }
    }

    // Whether the same value converts to the same value again. A file name or unique index needs that;
    // encryption with a new random vector each time does not give it.
    internal bool IsStable(object? value)
    {
        var first = ToProvider(value);
        var second = ToProvider(value);
        return first is byte[] bytes
            ? second is byte[] again && bytes.AsSpan().SequenceEqual(again)
            : Equals(first, second);
    }

    internal InvalidOperationException Unstable(string use) => new(
        $"The value converter of '{displayName}' gives another value each time it converts the same one, so it "
        + $"can't be used on {use}. Nothing was saved. Remove the key or index from the property, or use a converter "
        + "that gives the same result each time.");

    internal object? FromStored(JsonElement json, Type modelType, string entityName, string propertyName)
    {
        object? provider = null;
        if (json.ValueKind == JsonValueKind.Null)
        {
            if (!Converter.ConvertsNulls)
                return JsonColdStoreEntityRecordStore.ConvertJsonValue(json, modelType, entityName, propertyName);
        }
        else
        {
            provider = JsonColdStoreEntityRecordStore.ConvertJsonValue(
                json,
                Converter.ProviderClrType,
                entityName,
                propertyName);
        }

        try
        {
            return Converter.ConvertFromProvider(provider);
        }
        catch (Exception exception)
        {
            throw new InvalidDataException(
                $"The value converter of '{displayName}' failed on a stored value of '{entityName}'.",
                exception);
        }
    }
}
