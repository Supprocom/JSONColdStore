using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using JSONColdStore.Infrastructure;

namespace JSONColdStore.Storage;

internal sealed class JsonColdStoreLegacyRecordStore
{
    private const int LegacyEnvelopeVersion = 0x01;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int MinimumEncryptedEnvelopeLength = 1 + NonceLength + TagLength;
    private const string SharedRowsFileName = JsonColdStoreOldLayout.SharedRowsFileName;

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions SharedRowsJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly JsonColdStoreOptions _options;

    internal JsonColdStoreLegacyRecordStore(JsonColdStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    internal bool RecordExists(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId))
            return false;

        var exists = LegacyDirectoryExistsAndIsSafe(GetEntityDirectory(descriptor))
            && LegacyRecordFileExists(descriptor, recordId);
        if (Compared)
        {
            ThrowIfPresenceIsNotListed(
                GetLegacyEntityDirectoryName(descriptor), recordId, GetRecordPath(descriptor, recordId), exists);
        }

        return exists;
    }

    /// <summary>The path of the old layout's file of a record, or null when there is none.</summary>
    internal string? GetExistingRecordPath(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        if (!RecordExists(descriptor, recordId))
            return null;

        var path = GetRecordPath(descriptor, recordId);
        if (Compared)
        {
            ThrowIfNotAsListed(
                GetLegacyEntityDirectoryName(descriptor), recordId, path, JsonColdStoreSafeFiles.ReadAllBytes(_options.RootDirectory, path));
        }

        return path;
    }

    internal async Task<byte[]> ReadRecordAsync(
        JsonColdStoreEntityDescriptor descriptor,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateLegacyRecordId(recordId);
        ThrowIfExistingLegacyDirectoryIsReparsePoint(
            GetEntityDirectory(descriptor),
            "The legacy entity directory cannot be a reparse point.");

        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(
            _options,
            GetRecordPath(descriptor, recordId),
            cancellationToken);
        ThrowIfNotAsListed(
            GetLegacyEntityDirectoryName(descriptor), recordId, GetRecordPath(descriptor, recordId), bytes);
        return Decode(bytes);
    }

    internal async IAsyncEnumerable<JsonColdStoreLegacyRecord> ReadAllRecordsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (descriptor.IsSharedType)
        {
            await foreach (var row in ReadAllSharedRowsAsync(
                descriptor,
                cancellationToken))
            {
                yield return new JsonColdStoreLegacyRecord(row.RecordId, row.Payload);
            }

            yield break;
        }

        var entityDirectory = GetEntityDirectory(descriptor);
        var folder = GetLegacyEntityDirectoryName(descriptor);
        ThrowIfNotWhatIsListed(folder);
        if (!LegacyDirectoryExistsAndIsSafe(entityDirectory))
            yield break;

        var names = JsonColdStoreRecordNames.ForOldLayout(_options, folder);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(entityDirectory, "*.json").Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!JsonColdStoreLegacyRecordNames.TryGetRecordIdFromFileName(
                    Path.GetFileName(file),
                    out var stem))
            {
                continue;
            }

            var recordId = names.OldLayoutId(stem);
            if (!listed.Add(recordId))
                continue;

            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, file, cancellationToken);
            ThrowIfNotAsListed(folder, recordId, file, bytes);
            yield return new JsonColdStoreLegacyRecord(
                recordId,
                Decode(bytes));
        }
    }

    internal bool SharedRowsDocumentExists(JsonColdStoreEntityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsSharedType)
            return false;

        var exists = LegacyDirectoryExistsAndIsSafe(GetSharedRowsDirectory(descriptor))
            && SharedRowsFileExists(descriptor);
        ThrowIfPresenceIsNotListed(descriptor.EntityName, SharedRowsFileName, GetSharedRowsPath(descriptor), exists);
        return exists;
    }

    internal async IAsyncEnumerable<JsonColdStoreLegacySharedRow> ReadAllSharedRowsAsync(
        JsonColdStoreEntityDescriptor descriptor,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsSharedType)
            yield break;

        var rowsPath = GetSharedRowsPath(descriptor);
        if (!SharedRowsDocumentExists(descriptor))
            yield break;

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, rowsPath, cancellationToken);
        ThrowIfNotAsListed(descriptor.EntityName, SharedRowsFileName, rowsPath, bytes);
        var payload = Decode(bytes);

        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                $"The legacy JSONColdStore shared rows document for '{descriptor.EntityName}' must be a JSON array.");
        }

        var rowIndex = 0;
        foreach (var row in document.RootElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            rowIndex++;
            var entity = CreateSharedRowEntity(descriptor, row, rowIndex);
            var recordId = descriptor.CreateRecordIdFromEntity(entity);
            var normalizedPayload = JsonSerializer.SerializeToUtf8Bytes(entity, SharedRowsJsonOptions);
            yield return new JsonColdStoreLegacySharedRow(recordId, entity, normalizedPayload);
        }
    }

    internal async Task<JsonColdStoreLegacyIndexLookup> LookupIndexAsync(
        JsonColdStoreEntityDescriptor descriptor,
        JsonColdStoreIndexDescriptor index,
        string indexKey,
        object indexValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(index);

        // The old layout's index files are plain. With RequireEncryptedStore the records answer instead.
        // Nor are they listed: where files are compared with what was saved, the records answer too.
        if (_options.Encryption?.RequireEncryptedStore == true || Compared)
            return JsonColdStoreLegacyIndexLookup.FallbackToScan;

        var entityDirectory = GetEntityDirectory(descriptor);
        if (!LegacyDirectoryExistsAndIsSafe(entityDirectory))
            return JsonColdStoreLegacyIndexLookup.FallbackToScan;

        var keyScoped = await TryReadKeyScopedIndexAsync(
            entityDirectory,
            index.StorageName,
            indexValue,
            cancellationToken);
        if (keyScoped is not null)
            return keyScoped;

        var shardPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            descriptor.ClrType.Name,
            $"_index_{index.StorageName}.json");
        if (!LegacyIndexShardFileExists(shardPath))
            return JsonColdStoreLegacyIndexLookup.FallbackToScan;

        Dictionary<string, List<string>>? shard;
        try
        {
            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, shardPath, cancellationToken);
            shard = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
                bytes,
                IndexJsonOptions);
        }
        catch (Exception ex) when (IsRecoverableLegacyIndexReadFailure(ex))
        {
            return JsonColdStoreLegacyIndexLookup.FallbackToScan;
        }

        if (shard is not null && shard.TryGetValue(indexKey, out var recordIds))
            return CreateLookupFromIndex(recordIds);

        return JsonColdStoreLegacyIndexLookup.FallbackToScan;
    }

    internal void DeleteRecordIfExists(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId))
            return;

        var recordPath = GetRecordPath(descriptor, recordId);
        if (File.Exists(recordPath))
            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, recordPath);
    }

    /// <summary>Stages the removal of the record's old-layout file, with its line in the list, when it has one.</summary>
    internal void StageDelete(
        JsonColdStoreJournalBatch batch,
        JsonColdStoreEntityDescriptor descriptor,
        string recordId)
    {
        if (GetExistingRecordPath(descriptor, recordId) is { } path)
            StageDelete(batch, GetLegacyEntityDirectoryName(descriptor), recordId, path);
    }

    /// <summary>The same for the one document of a shared type.</summary>
    internal void StageDeleteSharedRows(JsonColdStoreJournalBatch batch, JsonColdStoreEntityDescriptor descriptor)
    {
        if (SharedRowsDocumentExists(descriptor))
            StageDelete(batch, descriptor.EntityName, SharedRowsFileName, GetSharedRowsPath(descriptor));
    }

    private void StageDelete(JsonColdStoreJournalBatch batch, string folder, string recordId, string path)
    {
        var listed = Compared ? Listed(folder, batch) : null;
        batch.Delete(JsonColdStoreFilePath.In(_options.DatabaseDirectory, path).Value.Split('/'));
        if (listed is null)
            return;

        var left = new SortedDictionary<string, string>(listed, StringComparer.Ordinal);
        left.Remove(recordId);
        // With the last file the list goes too.
        var segments = JsonColdStoreOldLayout.Segments(folder);
        if (left.Count == 0)
            batch.Delete(segments);
        else
            batch.Stage(segments, JsonColdStoreHeads.EncodeList(_options, segments, left));
    }

    // Whether old-layout files are compared with what was saved.
    private bool Compared => JsonColdStoreHeads.Applies(_options);

    private Dictionary<string, string> Listed(string folder, JsonColdStoreJournalBatch? batch = null, bool reload = false)
    {
        var segments = JsonColdStoreOldLayout.Segments(folder);
        if (batch is null || !batch.TryGet(segments, out var staged))
            return JsonColdStoreHeads.OldLayoutHashes(_options, folder, reload);

        return staged is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonColdStoreHeads.DecodeHashes(_options, segments, staged);
    }

    private void ThrowIfPresenceIsNotListed(string folder, string recordId, string path, bool exists)
    {
        // The list read for the last commit is read again before a file is refused.
        if (Compared
            && Listed(folder).ContainsKey(recordId) != exists
            && Listed(folder, reload: true).ContainsKey(recordId) != exists)
        {
            throw JsonColdStoreHeads.Changed(_options, path);
        }
    }

    private void ThrowIfNotAsListed(string folder, string recordId, string path, byte[] bytes)
    {
        if (!Compared)
            return;

        var hash = JsonColdStoreHashStore.ComputeHash(bytes);
        if (!string.Equals(Listed(folder).GetValueOrDefault(recordId), hash, StringComparison.Ordinal)
            && !string.Equals(Listed(folder, reload: true).GetValueOrDefault(recordId), hash, StringComparison.Ordinal))
        {
            throw JsonColdStoreHeads.Changed(_options, path);
        }
    }

    // For a listing: the folder's files are the ones the list names, no more and no fewer.
    private void ThrowIfNotWhatIsListed(string folder)
    {
        if (!Compared)
            return;

        var names = JsonColdStoreRecordNames.ForOldLayout(_options, folder);
        var listed = new Dictionary<string, string>(Listed(folder), StringComparer.Ordinal);
        foreach (var (recordId, path) in JsonColdStoreOldLayout.Files(_options, folder, names))
        {
            if (recordId is null || !listed.Remove(recordId))
                throw JsonColdStoreHeads.Changed(_options, path);
        }

        if (listed.Count > 0)
            throw JsonColdStoreHeads.Changed(_options, JsonColdStoreOldLayout.PathOf(_options, folder, names, listed.Keys.First()));
    }

    internal void DeleteSharedRowsIfExists(JsonColdStoreEntityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsSharedType)
            return;

        var rowsPath = GetSharedRowsPath(descriptor);
        if (File.Exists(rowsPath))
            JsonColdStoreSafeFiles.DeleteFile(_options.RootDirectory, rowsPath);
    }

    private static Dictionary<string, object?> CreateSharedRowEntity(
        JsonColdStoreEntityDescriptor descriptor,
        JsonElement row,
        int rowIndex)
    {
        if (row.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"Legacy JSONColdStore shared row {rowIndex} for '{descriptor.EntityName}' must be a JSON object.");
        }

        var entity = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in descriptor.Properties)
        {
            if (!TryGetSharedRowProperty(row, property.Name, out var value))
            {
                throw new InvalidDataException(
                    $"Legacy JSONColdStore shared row {rowIndex} for '{descriptor.EntityName}' is missing '{property.Name}'.");
            }

            entity[property.Name] = ConvertSharedRowValue(
                value,
                property.ClrType,
                descriptor.EntityName,
                property.Name,
                rowIndex);
        }

        return entity;
    }

    private static bool TryGetSharedRowProperty(JsonElement row, string propertyName, out JsonElement value)
    {
        if (row.TryGetProperty(propertyName, out value))
            return true;

        foreach (var property in row.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static object? ConvertSharedRowValue(
        JsonElement value,
        Type propertyType,
        string entityName,
        string propertyName,
        int rowIndex)
    {
        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (Nullable.GetUnderlyingType(propertyType) is not null || !propertyType.IsValueType)
                return null;

            throw new InvalidDataException(
                $"Legacy JSONColdStore shared row {rowIndex} for '{entityName}' has null for non-null '{propertyName}'.");
        }

        try
        {
            if (targetType == typeof(string))
                return value.GetString();

            if (targetType == typeof(Guid))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetGuid()
                    : JsonSerializer.Deserialize<Guid>(value.GetRawText(), SharedRowsJsonOptions);
            }

            if (targetType == typeof(DateTime))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetDateTime()
                    : JsonSerializer.Deserialize<DateTime>(value.GetRawText(), SharedRowsJsonOptions);
            }

            if (targetType == typeof(DateTimeOffset))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetDateTimeOffset()
                    : JsonSerializer.Deserialize<DateTimeOffset>(value.GetRawText(), SharedRowsJsonOptions);
            }

            if (targetType.IsEnum)
            {
                return value.ValueKind == JsonValueKind.String
                    ? Enum.Parse(targetType, value.GetString()!, ignoreCase: true)
                    : Enum.ToObject(targetType, value.GetInt32());
            }

            return JsonSerializer.Deserialize(value.GetRawText(), targetType, SharedRowsJsonOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            throw new InvalidDataException(
                $"Legacy JSONColdStore shared row {rowIndex} for '{entityName}' has invalid '{propertyName}'.",
                ex);
        }
    }

    private async Task<JsonColdStoreLegacyIndexLookup?> TryReadKeyScopedIndexAsync(
        string entityDirectory,
        string indexName,
        object indexValue,
        CancellationToken cancellationToken)
    {
        var keyScopedDirectory = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            Path.GetFileName(entityDirectory),
            $"_index_{indexName}");
        if (!LegacyDirectoryExistsAndIsSafe(keyScopedDirectory))
            return null;

        var key = Convert.ToString(indexValue, System.Globalization.CultureInfo.InvariantCulture);
        if (!Guid.TryParse(key, out var guidKey))
            return JsonColdStoreLegacyIndexLookup.FromIndex([]);

        var shardPath = JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            Path.GetFileName(entityDirectory),
            $"_index_{indexName}",
            $"{guidKey:D}.json");
        if (!LegacyIndexShardFileExists(shardPath))
            return JsonColdStoreLegacyIndexLookup.FromIndex([]);

        List<string>? recordIds;
        try
        {
            var bytes = await JsonColdStoreFileReader.ReadAllBytesAsync(_options, shardPath, cancellationToken);
            recordIds = JsonSerializer.Deserialize<List<string>>(
                bytes,
                IndexJsonOptions);
        }
        catch (Exception ex) when (IsRecoverableLegacyIndexReadFailure(ex))
        {
            return JsonColdStoreLegacyIndexLookup.FallbackToScan;
        }

        return CreateLookupFromIndex(recordIds ?? []);
    }

    private static bool IsRecoverableLegacyIndexReadFailure(Exception exception) =>
        exception is not JsonColdStoreUnsafePathException
        && exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidDataException;

    private static JsonColdStoreLegacyIndexLookup CreateLookupFromIndex(IEnumerable<string> recordIds)
    {
        var safeRecordIds = new List<string>();
        foreach (var recordId in recordIds)
        {
            if (!JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId))
                return JsonColdStoreLegacyIndexLookup.FallbackToScan;

            safeRecordIds.Add(recordId);
        }

        return JsonColdStoreLegacyIndexLookup.FromIndex(safeRecordIds);
    }

    private static void ValidateLegacyRecordId(string recordId)
    {
        if (!JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId))
            throw new InvalidDataException("The legacy JSONColdStore record id is not a safe file name.");
    }

    internal byte[] Decode(ReadOnlySpan<byte> bytes)
    {
        byte[] plaintext;
        if (bytes.Length >= MinimumEncryptedEnvelopeLength && bytes[0] == LegacyEnvelopeVersion)
        {
            if (_options.Encryption is null)
                throw new InvalidOperationException("An encryption key is required to read this legacy JSON payload.");

            plaintext = Decrypt(bytes);
        }
        else
        {
            if (_options.Encryption?.RequireEncryptedStore == true)
            {
                throw new InvalidOperationException(
                    "The store requires encrypted legacy JSON payloads.");
            }

            plaintext = bytes.ToArray();
        }

        return StripUtf8Bom(plaintext);
    }

    /// <summary>Whether the bytes are in the legacy encrypted layout: version byte, nonce, ciphertext, tag.</summary>
    internal static bool IsEncrypted(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= MinimumEncryptedEnvelopeLength && bytes[0] == LegacyEnvelopeVersion;

    /// <summary>The legacy encrypted layout of the bytes, which <see cref="Decode"/> reads back.</summary>
    internal byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        var keyBytes = _options.Encryption!.Key.CopyBytes();
        try
        {
            var output = new byte[1 + NonceLength + plaintext.Length + TagLength];
            output[0] = LegacyEnvelopeVersion;
            var nonce = output.AsSpan(1, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(keyBytes, TagLength);
            aes.Encrypt(
                nonce,
                plaintext,
                output.AsSpan(1 + NonceLength, plaintext.Length),
                output.AsSpan(output.Length - TagLength));
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private byte[] Decrypt(ReadOnlySpan<byte> envelope)
    {
        var keyBytes = _options.Encryption!.Key.CopyBytes();
        try
        {
            var nonce = envelope.Slice(1, NonceLength);
            var ciphertext = envelope.Slice(1 + NonceLength, envelope.Length - 1 - NonceLength - TagLength);
            var tag = envelope[^TagLength..];
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(keyBytes, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static byte[] StripUtf8Bom(byte[] bytes)
    {
        return bytes.AsSpan().StartsWith(Utf8Bom)
            ? bytes[Utf8Bom.Length..]
            : bytes;
    }

    private string GetRecordPath(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("A record id is required.", nameof(recordId));

        var folder = GetLegacyEntityDirectoryName(descriptor);
        var names = JsonColdStoreRecordNames.ForOldLayout(_options, folder);
        if (names.Sealed)
        {
            var sealedPath = JsonColdStorePathValidator.GetSafeChildPath(
                _options.DatabaseDirectory,
                folder,
                names.OldLayoutName(recordId) + ".json");
            if (File.Exists(sealedPath))
                return sealedPath;
        }

        // Also the path of a record that is not there.
        return JsonColdStorePathValidator.GetSafeChildPath(_options.DatabaseDirectory, folder, recordId + ".json");
    }

    private bool LegacyRecordFileExists(JsonColdStoreEntityDescriptor descriptor, string recordId)
    {
        var recordPath = GetRecordPath(descriptor, recordId);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            recordPath,
            "The legacy record existence target cannot be a reparse point.");
        return File.Exists(recordPath);
    }

    private bool SharedRowsFileExists(JsonColdStoreEntityDescriptor descriptor)
    {
        var rowsPath = GetSharedRowsPath(descriptor);
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            rowsPath,
            "The legacy shared rows existence target cannot be a reparse point.");
        return File.Exists(rowsPath);
    }

    private static bool LegacyIndexShardFileExists(string shardPath)
    {
        JsonColdStoreFileGuard.ThrowIfReparsePoint(
            shardPath,
            "The legacy index shard existence target cannot be a reparse point.");
        return File.Exists(shardPath);
    }

    private string GetEntityDirectory(JsonColdStoreEntityDescriptor descriptor) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            GetLegacyEntityDirectoryName(descriptor));

    private string GetSharedRowsDirectory(JsonColdStoreEntityDescriptor descriptor) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            descriptor.EntityName);

    private string GetSharedRowsPath(JsonColdStoreEntityDescriptor descriptor) =>
        JsonColdStorePathValidator.GetSafeChildPath(
            _options.DatabaseDirectory,
            descriptor.EntityName,
            SharedRowsFileName);

    private bool LegacyDirectoryExistsAndIsSafe(string directory)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(directory);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        // A link is an error, since a result without what it leads to would be short with nobody knowing.
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw LinkedFolder(_options.DatabaseDirectory, directory);

        return (attributes & FileAttributes.Directory) != 0;
    }

    /// <summary>The error for a folder of the old layout that is a link; it names the folder inside the store.</summary>
    internal static JsonColdStoreUnsafePathException LinkedFolder(string databaseDirectory, string folder)
    {
        var name = Path.GetRelativePath(JsonColdStorePathValidator.GetSafeChildPath(databaseDirectory), folder)
            .Replace(Path.DirectorySeparatorChar, '/');
        return new JsonColdStoreUnsafePathException(
            $"The folder '{name}' in the JSONColdStore store is a link, and links aren't followed. "
            + "Put the folder itself there.");
    }

    private static void ThrowIfExistingLegacyDirectoryIsReparsePoint(
        string directory,
        string message)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(directory);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (IOException)
        {
            throw new JsonColdStoreUnsafePathException(message);
        }
        catch (UnauthorizedAccessException)
        {
            throw new JsonColdStoreUnsafePathException(message);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new JsonColdStoreUnsafePathException(message);
    }

    internal static string GetLegacyEntityDirectoryName(JsonColdStoreEntityDescriptor descriptor) =>
        descriptor.IsSharedType
            ? descriptor.EntityName
            : descriptor.ClrType.Name;

    internal static string[] GetLegacyFolderNames(JsonColdStoreModelDescriptor model) =>
        [.. model.Entities.Select(GetLegacyEntityDirectoryName).Distinct(StringComparer.Ordinal)];
}

internal sealed record JsonColdStoreLegacyRecord(string RecordId, byte[] Payload);

internal sealed record JsonColdStoreLegacySharedRow(
    string RecordId,
    IReadOnlyDictionary<string, object?> Entity,
    byte[] Payload);

internal sealed record JsonColdStoreLegacyIndexLookup(bool UseIndex, IReadOnlyList<string> RecordIds)
{
    internal static JsonColdStoreLegacyIndexLookup FallbackToScan { get; } = new(false, []);

    internal static JsonColdStoreLegacyIndexLookup FromIndex(IEnumerable<string> recordIds) =>
        new(
            true,
            recordIds
                .Where(recordId => !string.IsNullOrWhiteSpace(recordId))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray());
}
