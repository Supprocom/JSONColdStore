using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using JSONColdStore.Storage;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreModelCatalog
{
    private const int CurrentFormatVersion = 1;

    // A store whose records hold converted values. 0.2.0 and 0.2.1 compare the version exactly, so they refuse
    // it instead of reading those values as they are and dropping the marks.
    private const int ConvertedFormatVersion = 2;
    internal const string ModelFileName = "_model.json";

    private static readonly JsonSerializerOptions CatalogJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions HashJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly JsonColdStoreOptions _options;
    private readonly bool _protectDocument;

    internal JsonColdStoreModelCatalog(JsonColdStoreOptions options, bool protectDocument)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protectDocument = protectDocument;
    }

    internal async Task<bool> EnsureCompatibleAsync(
        JsonColdStoreModelDescriptor descriptor,
        bool createIfMissing,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var snapshot = JsonColdStoreModelSnapshot.FromDescriptor(descriptor);
        var expectedHash = ComputeHash(snapshot);
        var modelPath = GetModelFilePath();

        if (!ModelFileExists(modelPath))
        {
            ThrowIfModelWasSaved();
            if (!createIfMissing)
                return false;

            var document = new JsonColdStoreModelDocument
            {
                FormatVersion = CurrentFormatVersion,
                CreatedAt = DateTimeOffset.UtcNow,
                ProviderVersion = JsonColdStoreProviderInfo.Version,
                ModelHash = expectedHash,
                Model = snapshot,
            };

            await WriteAsync(document, cancellationToken);
            return true;
        }

        var stored = await ReadAsync(cancellationToken);
        Validate(stored);
        return true;
    }

    /// <summary>
    /// Reads the stored model, or returns null when there is none. The stored model is only a record
    /// of what the files were last arranged for; it never stops the store from opening.
    /// </summary>
    internal async Task<JsonColdStoreModelDocument?> ReadStoredAsync(CancellationToken cancellationToken = default)
    {
        if (!ModelFileExists(GetModelFilePath()))
        {
            ThrowIfModelWasSaved();
            return null;
        }

        var stored = await ReadAsync(cancellationToken);
        Validate(stored);
        return stored;
    }

    /// <summary>The model document a save has staged and not yet committed.</summary>
    internal JsonColdStoreModelDocument ReadStaged(byte[] bytes)
    {
        var document = JsonSerializer.Deserialize<JsonColdStoreModelDocument>(
                JsonColdStorePayloadCodec.DecodeDocument(bytes, _options, JsonColdStoreFilePath.Of(ModelFileName)),
                CatalogJsonOptions)
            ?? throw new InvalidDataException("The JSONColdStore model catalog file is empty.");
        Validate(document);
        return document;
    }

    /// <summary>The bytes of <c>_model.json</c> for the given model, as plain indented JSON.</summary>
    internal byte[] CreateDocumentBytes(
        JsonColdStoreModelSnapshot snapshot,
        DateTimeOffset? createdAt = null,
        IReadOnlyCollection<JsonColdStoreConvertedProperty>? converted = null)
    {
        var marks = converted is { Count: > 0 }
            ? converted
                .OrderBy(mark => mark.Entity, StringComparer.Ordinal)
                .ThenBy(mark => mark.Property, StringComparer.Ordinal)
                .ToArray()
            : null;
        var document = new JsonColdStoreModelDocument
        {
            FormatVersion = marks is null ? CurrentFormatVersion : ConvertedFormatVersion,
            ConvertedProperties = marks,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            ProviderVersion = JsonColdStoreProviderInfo.Version,
            ModelHash = ComputeHash(snapshot),
            Model = snapshot,
        };
        return EncodeDocument(JsonSerializer.SerializeToUtf8Bytes(document, CatalogJsonOptions));
    }

    internal static readonly string[] ModelFileSegments = [ModelFileName];

    internal static string ComputeHash(JsonColdStoreModelSnapshot snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, HashJsonOptions);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    // Without the file there is no model, unless the last save wrote one.
    private void ThrowIfModelWasSaved()
    {
        if (JsonColdStoreHeads.Applies(_options))
            _ = JsonColdStoreHeads.ReadChecked(_options, [ModelFileName]);
    }

    private async Task<JsonColdStoreModelDocument> ReadAsync(CancellationToken cancellationToken)
    {
        var bytes = (JsonColdStoreHeads.Applies(_options)
                ? JsonColdStoreHeads.ReadChecked(_options, [ModelFileName])
                : null)
            ?? await JsonColdStoreAtomicFileWriter.ReadAsync(
                _options,
                [ModelFileName],
                cancellationToken);
        JsonColdStorePayloadCodec.ThrowIfNotEncryptedWhereRequired(bytes, _options, "model catalog", GetModelFilePath());
        var json = JsonColdStorePayloadCodec.DecodeDocument(bytes, _options, JsonColdStoreFilePath.Of(ModelFileName));
        var document = JsonSerializer.Deserialize<JsonColdStoreModelDocument>(
            json,
            CatalogJsonOptions);

        return document
            ?? throw new InvalidDataException("The JSONColdStore model catalog file is empty.");
    }

    internal static bool ModelFileExists(string modelPath)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            modelPath,
            "The JSONColdStore model catalog cannot be a reparse point.");
        return JsonColdStoreFileSystem.FileExists(modelPath);
    }

    private async Task WriteAsync(
        JsonColdStoreModelDocument document,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document, CatalogJsonOptions);
        var bytes = EncodeDocument(json);
        if (JsonColdStoreHeads.Applies(_options))
        {
            await JsonColdStoreHeads.CommitAsync(_options, _protectDocument, [ModelFileName], bytes, cancellationToken);
            return;
        }

        await JsonColdStoreAtomicFileWriter.WriteAsync(
            _options,
            [ModelFileName],
            bytes,
            cancellationToken);
    }

    private byte[] EncodeDocument(ReadOnlySpan<byte> json) =>
        _protectDocument || _options.Files is { Format: >= JsonColdStoreFileBinding.BoundFormat }
            ? JsonColdStorePayloadCodec.Encode(json, _options, JsonColdStoreFilePath.Of(ModelFileName))
            : json.ToArray();

    private static void Validate(JsonColdStoreModelDocument stored)
    {
        if (stored.FormatVersion != (stored.ConvertedProperties is { Length: > 0 }
            ? ConvertedFormatVersion
            : CurrentFormatVersion))
        {
            throw new NotSupportedException(
                $"JSONColdStore model catalog format version {stored.FormatVersion} is not supported.");
        }

        if (stored.CreatedAt == default)
            throw new InvalidDataException("The JSONColdStore model catalog creation timestamp is invalid.");

        if (string.IsNullOrWhiteSpace(stored.ProviderVersion))
            throw new InvalidDataException("The JSONColdStore model catalog provider version is required.");

        if (string.IsNullOrWhiteSpace(stored.ModelHash))
            throw new InvalidDataException("The JSONColdStore model catalog does not contain a model hash.");

        if (stored.Model is null)
            throw new InvalidDataException("The JSONColdStore model catalog does not contain a model snapshot.");

        ValidateSnapshot(stored.Model);

        var storedModelHash = ComputeHash(stored.Model);
        if (!string.Equals(stored.ModelHash, storedModelHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The JSONColdStore model catalog hash does not match its model snapshot.");
        }
    }

    private static void ValidateSnapshot(JsonColdStoreModelSnapshot snapshot)
    {
        if (snapshot.Entities is null)
            throw new InvalidDataException("The JSONColdStore model catalog entity list is required.");

        var entityNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in snapshot.Entities)
        {
            if (entity is null)
                throw new InvalidDataException("The JSONColdStore model catalog contains an empty entity.");

            if (string.IsNullOrWhiteSpace(entity.EntityName))
                throw new InvalidDataException("The JSONColdStore model catalog entity name is required.");

            if (!entityNames.Add(entity.EntityName))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore model catalog contains duplicate entity '{entity.EntityName}'.");
            }

            if (string.IsNullOrWhiteSpace(entity.ClrTypeName))
                throw new InvalidDataException("The JSONColdStore model catalog entity CLR type is required.");

            if (entity.Key is null)
                throw new InvalidDataException("The JSONColdStore model catalog entity key is required.");

            ValidateKey(entity.Key);

            if (entity.Properties is null)
                throw new InvalidDataException("The JSONColdStore model catalog entity property list is required.");

            ValidateProperties(entity.Properties);

            if (entity.Indexes is null)
                throw new InvalidDataException("The JSONColdStore model catalog entity index list is required.");

            foreach (var index in entity.Indexes)
                ValidateIndex(index);
        }
    }

    private static void ValidateKey(JsonColdStoreKeySnapshot key)
    {
        if (key.PropertyNames is null || key.PropertyNames.Count == 0)
            throw new InvalidDataException("The JSONColdStore model catalog key property list is required.");

        if (key.PropertyTypeNames is null)
            throw new InvalidDataException("The JSONColdStore model catalog key property type list is required.");

        if (key.PropertyTypeNames.Count != key.PropertyNames.Count)
        {
            throw new InvalidDataException(
                "The JSONColdStore model catalog key property type count must match the property count.");
        }

        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        for (var propertyIndex = 0; propertyIndex < key.PropertyNames.Count; propertyIndex++)
        {
            var propertyName = key.PropertyNames[propertyIndex];
            if (string.IsNullOrWhiteSpace(propertyName))
                throw new InvalidDataException("The JSONColdStore model catalog key property name is required.");

            if (!propertyNames.Add(propertyName))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore model catalog contains duplicate key property '{propertyName}'.");
            }

            if (string.IsNullOrWhiteSpace(key.PropertyTypeNames[propertyIndex]))
                throw new InvalidDataException("The JSONColdStore model catalog key property type name is required.");
        }
    }

    private static void ValidateProperties(IReadOnlyList<JsonColdStorePropertySnapshot> properties)
    {
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            if (property is null)
                throw new InvalidDataException("The JSONColdStore model catalog contains an empty property.");

            if (string.IsNullOrWhiteSpace(property.Name))
                throw new InvalidDataException("The JSONColdStore model catalog property name is required.");

            if (!propertyNames.Add(property.Name))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore model catalog contains duplicate property '{property.Name}'.");
            }

            if (string.IsNullOrWhiteSpace(property.ClrTypeName))
                throw new InvalidDataException("The JSONColdStore model catalog property CLR type is required.");
        }
    }

    private static void ValidateIndex(JsonColdStoreIndexSnapshot index)
    {
        if (index is null)
            throw new InvalidDataException("The JSONColdStore model catalog contains an empty index.");

        if (index.PropertyNames is null || index.PropertyNames.Count == 0)
            throw new InvalidDataException("The JSONColdStore model catalog index property list is required.");

        if (index.PropertyTypeNames is null)
            throw new InvalidDataException("The JSONColdStore model catalog index property type list is required.");

        if (index.PropertyTypeNames.Count != index.PropertyNames.Count)
        {
            throw new InvalidDataException(
                "The JSONColdStore model catalog index property type count must match the property count.");
        }

        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        for (var propertyIndex = 0; propertyIndex < index.PropertyNames.Count; propertyIndex++)
        {
            var propertyName = index.PropertyNames[propertyIndex];
            if (string.IsNullOrWhiteSpace(propertyName))
                throw new InvalidDataException("The JSONColdStore model catalog index property name is required.");

            if (!propertyNames.Add(propertyName))
            {
                throw new InvalidDataException(
                    $"The JSONColdStore model catalog contains duplicate index property '{propertyName}'.");
            }

            if (string.IsNullOrWhiteSpace(index.PropertyTypeNames[propertyIndex]))
            {
                throw new InvalidDataException(
                    "The JSONColdStore model catalog index property type name is required.");
            }
        }
    }

    private string GetModelFilePath() =>
        JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, ModelFileName);
}

internal sealed record JsonColdStoreModelDocument
{
    public int FormatVersion { get; init; }

    /// <summary>
    /// The properties whose stored values are converted. Kept outside the model and its hash, so that a change of
    /// the model never drops a mark. Left out when there is none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonColdStoreConvertedProperty[]? ConvertedProperties { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public required string ProviderVersion { get; init; }

    public required string ModelHash { get; init; }

    public required JsonColdStoreModelSnapshot Model { get; init; }
}

internal sealed record JsonColdStoreModelSnapshot
{
    public required IReadOnlyList<JsonColdStoreEntitySnapshot> Entities { get; init; }

    internal static JsonColdStoreModelSnapshot FromDescriptor(JsonColdStoreModelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        return new JsonColdStoreModelSnapshot
        {
            Entities = descriptor.Entities
                .Select(entity => new JsonColdStoreEntitySnapshot
                {
                    EntityName = entity.EntityName,
                    ClrTypeName = entity.ClrType.FullName ?? entity.ClrType.Name,
                    Key = new JsonColdStoreKeySnapshot
                    {
                        PropertyNames = entity.Key.PropertyNames,
                        PropertyTypeNames = entity.Key.ClrTypes
                            .Select(type => type.FullName ?? type.Name)
                            .ToArray(),
                    },
                    Properties = entity.Properties
                        .Select(property => new JsonColdStorePropertySnapshot
                        {
                            Name = property.Name,
                            ClrTypeName = property.ClrType.FullName ?? property.ClrType.Name,
                        })
                        .ToArray(),
                    Indexes = entity.Indexes
                        .Select(index => new JsonColdStoreIndexSnapshot
                        {
                            PropertyNames = index.PropertyNames,
                            PropertyTypeNames = index.Properties
                                .Select(property => property.ClrType.FullName ?? property.ClrType.Name)
                                .ToArray(),
                            IsUnique = index.IsUnique,
                        })
                        .ToArray(),
                })
                .ToArray(),
        };
    }
}

internal sealed record JsonColdStoreEntitySnapshot
{
    public required string EntityName { get; init; }

    public required string ClrTypeName { get; init; }

    public required JsonColdStoreKeySnapshot Key { get; init; }

    public required IReadOnlyList<JsonColdStorePropertySnapshot> Properties { get; init; }

    public required IReadOnlyList<JsonColdStoreIndexSnapshot> Indexes { get; init; }
}

internal sealed record JsonColdStoreKeySnapshot
{
    public required IReadOnlyList<string> PropertyNames { get; init; }

    public required IReadOnlyList<string> PropertyTypeNames { get; init; }
}

internal sealed record JsonColdStorePropertySnapshot
{
    public required string Name { get; init; }

    public required string ClrTypeName { get; init; }
}

internal sealed record JsonColdStoreIndexSnapshot
{
    public required IReadOnlyList<string> PropertyNames { get; init; }

    public required IReadOnlyList<string> PropertyTypeNames { get; init; }

    public bool IsUnique { get; init; }
}

internal sealed record JsonColdStoreConvertedProperty(string Entity, string Property);
