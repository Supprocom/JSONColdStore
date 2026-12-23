using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Infrastructure;

/// <summary>
/// Stored names that the model has no property for (a renamed or removed property, one the model ignores) stay in
/// the record with their values when it is written again, at every depth. A name that is a navigation of the type is
/// not kept: a record of the old layout can hold a copy of related records there. Warnings name types and names,
/// never values.
/// </summary>
internal static class JsonColdStoreUnknownNames
{
    internal static readonly EventId NamesWithoutProperty = new(63081, "JsonColdStore.StoredNamesWithoutProperty");
    internal static readonly EventId CollectionsWithoutClass = new(63082, "JsonColdStore.StoredTypesWithoutClass");
    internal static readonly EventId NamesNotKept = new(63083, "JsonColdStore.StoredNamesNotKept");

    private static readonly ConcurrentDictionary<(Type Context, string Entity), byte> ReportedNames = new();
    private static readonly ConcurrentDictionary<(Type Context, string Folder), byte> LookedForClasses = new();
    private static readonly ConditionalWeakTable<JsonColdStoreEntityDescriptor, Dictionary<string, Member>> EntityMembers = new();

    // Looked up for every record that is read, so both are built once.
    private static readonly ConditionalWeakTable<JsonColdStoreEntityDescriptor, HashSet<string>> EntityNavigations = new();
    private static readonly ConditionalWeakTable<IComplexType, Dictionary<string, Member>> ComplexMembers = new();

    private static readonly ConditionalWeakTable<Type, HashSet<string>> ComputedMembers = new();

    private sealed record Member(Type Type, IComplexProperty? Complex);

    private sealed class Walk(bool writing)
    {
        internal bool Writing => writing;

        // The paths of the names without a property, and whether some could not be carried over.
        internal List<string> Names { get; } = [];

        internal bool Lost { get; set; }
    }

    /// <summary>
    /// The added entries that are owned objects taking the place of stored ones. Any other added record starts new,
    /// also one removed and added again under the same key, and so do the owned objects of a new owner.
    /// </summary>
    internal static HashSet<IUpdateEntry> ReplacedOwned(IList<IUpdateEntry> entries)
    {
        var replaced = new HashSet<IUpdateEntry>();
        var added = entries.Where(entry => entry.EntityState == EntityState.Added).ToArray();
        // The added owners of each ownership by their key values, built once for the save.
        var owners = new Dictionary<IForeignKey, Dictionary<object?[], IUpdateEntry>>();

        IUpdateEntry? AddedOwner(IUpdateEntry entry, IForeignKey ownership)
        {
            if (!owners.TryGetValue(ownership, out var byKey))
            {
                owners[ownership] = byKey = new Dictionary<object?[], IUpdateEntry>(KeyValuesComparer.Instance);
                foreach (var owner in added.Where(one => ownership.PrincipalEntityType.IsAssignableFrom(one.EntityType)))
                {
                    byKey.TryAdd(
                        ownership.PrincipalKey.Properties.Select(property => owner.GetCurrentValue(property)).ToArray(),
                        owner);
                }
            }

            return byKey.GetValueOrDefault(
                ownership.Properties.Select(property => entry.GetCurrentValue(property)).ToArray());
        }

        static IForeignKey? Ownership(IUpdateEntry entry) =>
            entry.EntityType.GetForeignKeys().FirstOrDefault(key => key.IsOwnership);

        foreach (var entry in added)
        {
            // Up through the added owners: a new record at the top makes all of it new.
            var current = entry;
            var ownership = Ownership(current);
            var owned = ownership is not null;
            while (ownership is not null && AddedOwner(current, ownership) is { } owner)
            {
                current = owner;
                ownership = Ownership(current);
                if (ownership is null)
                    owned = false;
            }

            if (owned)
                replaced.Add(entry);
        }

        return replaced;
    }

    private sealed class KeyValuesComparer : IEqualityComparer<object?[]>
    {
        internal static readonly KeyValuesComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y) =>
            StructuralComparisons.StructuralEqualityComparer.Equals(x, y);

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                hash.Add(value is null ? 0 : StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
            return hash.ToHashCode();
        }
    }

    /// <summary>The payload with the names of the stored record that the model has no property for.</summary>
    internal static byte[] Keep(JsonColdStoreEntityDescriptor descriptor, JsonElement stored, byte[] payload)
    {
        if (stored.ValueKind != JsonValueKind.Object || JsonNode.Parse(payload) is not JsonObject target)
            return payload;

        var walk = new Walk(writing: true);
        WalkObject(walk, stored, target, descriptor.ClrType, MembersOf(descriptor), Navigations(descriptor), "");
        if (walk.Lost)
        {
            Warn(
                descriptor.Context,
                NamesNotKept,
                $"A record of '{descriptor.EntityName}' is written without some stored names that have no property: "
                + "they are in items of a collection that changed, and nothing says which new item is which.");
        }

        return walk.Names.Count == 0 ? payload : Encoding.UTF8.GetBytes(target.ToJsonString());
    }

    /// <summary>Warns once for a type and context type about stored names that no property reads.</summary>
    internal static void ReportOnRead(JsonColdStoreEntityDescriptor descriptor, JsonElement stored)
    {
        if (descriptor.Context is not { } context || stored.ValueKind != JsonValueKind.Object)
            return;

        var type = (context.GetType(), descriptor.EntityName);
        if (ReportedNames.ContainsKey(type))
            return;

        var walk = new Walk(writing: false);
        WalkObject(walk, stored, null, descriptor.ClrType, MembersOf(descriptor), Navigations(descriptor), "");
        if (walk.Names.Count == 0 || !ReportedNames.TryAdd(type, 0))
            return;

        Warn(
            context,
            NamesWithoutProperty,
            $"Records of '{descriptor.EntityName}' hold names that the model has no property for: "
            + string.Join(", ", walk.Names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            + ". Their values are not read. They stay in the records until the records are removed.");
    }

    /// <summary>
    /// Warns once for a store and context type about stored types that no class of the model has, each with the
    /// number of its records, counted from the file names.
    /// </summary>
    internal static void ReportCollectionsWithoutClass(
        JsonColdStoreRecordStore records,
        JsonColdStoreModelDescriptor model,
        string folder)
    {
        if (model.Entities.Count == 0 || model.Entities[0].Context is not { } context
            || !LookedForClasses.TryAdd((context.GetType(), folder), 0))
        {
            return;
        }

        var known = model.Entities
            .Select(entity => JsonColdStoreEntityNames.WithoutAssemblyParts(entity.EntityName))
            .ToHashSet(StringComparer.Ordinal);
        var found = new List<string>();
        try
        {
            var entities = new DirectoryInfo(Path.Combine(folder, "entities"));
            if (!entities.Exists)
                return;

            foreach (var directory in entities.EnumerateDirectories())
            {
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                string name;
                try
                {
                    name = JsonColdStoreNameEncoder.DecodePathSegment(directory.Name);
                }
                catch (InvalidDataException)
                {
                    // Not a folder of a type.
                    continue;
                }

                if (known.Contains(JsonColdStoreEntityNames.WithoutAssemblyParts(name)))
                    continue;

                try
                {
                    var count = records.ListRecordIds(name).Count();
                    if (count > 0)
                        found.Add($"'{name}' ({count} records)");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    found.Add($"'{name}' (its records can't be listed)");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The store itself reports a folder it can't read.
            return;
        }

        if (found.Count > 0)
        {
            Warn(
                context,
                CollectionsWithoutClass,
                "The store holds records that no class of the model has: "
                + string.Join(", ", found.Order(StringComparer.Ordinal))
                + ". They are not read and stay as they are. A class that was renamed finds them under its old name.");
        }
    }

    // Never throws: also an app that turns warnings into errors works on.
    private static void Warn(DbContext? context, EventId eventId, string detail)
    {
        if (context is null)
            return;

        try
        {
            var folder = context.GetService<IDbContextOptions>()
                .FindExtension<JsonColdStoreOptionsExtension>()?.Options.DatabaseDirectory ?? "";
            JsonColdStoreWarnings.Warn(
                context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>(),
                eventId,
                "{Detail}",
                folder,
                detail,
                afterCommit: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.Error.WriteLine("warn: " + eventId.Name + ": " + detail);
        }
    }

    // The readable properties without any setter, such as computed ones. The serializer of the old layout wrote
    // them; where the model doesn't map one, it is neither kept nor reported.
    private static HashSet<string> ComputedOf(Type type) =>
        ComputedMembers.GetValue(type, static own => JsonColdStoreMembers.IsFrameworkType(own)
            ? []
            : own.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0
                    && property.DeclaringType!
                        .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                        .Any(declared => declared.Name == property.Name && declared.SetMethod is null))
                .Select(property => property.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static Dictionary<string, Member> MembersOf(JsonColdStoreEntityDescriptor descriptor) =>
        EntityMembers.GetValue(descriptor, static entity =>
        {
            var members = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in entity.Properties)
                members[property.Name] = new Member(property.StoredType, null);

            foreach (var complex in entity.EntityType?.GetComplexProperties() ?? [])
                members[complex.Name] = new Member(complex.ClrType, complex);

            return members;
        });

    private static HashSet<string> Navigations(JsonColdStoreEntityDescriptor descriptor) =>
        EntityNavigations.GetValue(descriptor, static entity => entity.EntityType is { } type
            ? type.GetNavigations().Cast<IReadOnlyNavigationBase>()
                .Concat(type.GetSkipNavigations())
                .Concat(type.GetDerivedTypes().SelectMany(derived => derived.GetDeclaredNavigations()))
                .Concat(type.GetDerivedTypes().SelectMany(derived => derived.GetDeclaredSkipNavigations()))
                .Select(navigation => navigation.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : []);

    private static void WalkObject(
        Walk walk,
        JsonElement stored,
        JsonObject? target,
        Type type,
        IReadOnlyDictionary<string, Member> members,
        IReadOnlySet<string>? navigations,
        string path)
    {
        foreach (var property in stored.EnumerateObject())
        {
            if (members.TryGetValue(property.Name, out var member))
            {
                var node = target is null ? null : Find(target, property.Name);
                if (!walk.Writing || node is not null)
                    WalkValue(walk, property.Value, node, member, path + property.Name);
            }
            else if (!property.Name.StartsWith('$') && navigations?.Contains(property.Name) != true
                     && !ComputedOf(type).Contains(property.Name))
            {
                walk.Names.Add(path + property.Name);
                if (target is not null)
                {
                    // A hand-edited plain record may hold comments and trailing commas inside the value.
                    target[property.Name] = JsonNode.Parse(
                        property.Value.GetRawText(),
                        documentOptions: JsonColdStorePlainRecord.ReadOptions);
                }
            }
        }
    }

    private static void WalkValue(Walk walk, JsonElement stored, JsonNode? target, Member member, string path)
    {
        if (member.Complex is { } complex)
        {
            var members = MembersOf(complex.ComplexType);
            if (complex.IsCollection)
            {
                WalkList(walk, stored, target, members.ContainsKey("Id"), (item, node) =>
                    WalkComplex(walk, item, node, complex.ComplexType.ClrType, members, path + "[]."));
            }
            else
            {
                WalkComplex(walk, stored, target, complex.ComplexType.ClrType, members, path + ".");
            }

            return;
        }

        WalkType(walk, stored, target, member.Type, path);
    }

    private static void WalkComplex(
        Walk walk,
        JsonElement stored,
        JsonNode? target,
        Type type,
        IReadOnlyDictionary<string, Member> members,
        string path)
    {
        if (stored.ValueKind == JsonValueKind.Object && (!walk.Writing || target is JsonObject))
            WalkObject(walk, stored, target as JsonObject, type, members, null, path);
    }

    private static Dictionary<string, Member> MembersOf(IComplexType complexType) =>
        ComplexMembers.GetValue(complexType, static type =>
        {
            var members = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in type.GetProperties())
                members[property.Name] = new Member(property.ClrType, null);

            foreach (var nested in type.GetComplexProperties())
                members[nested.Name] = new Member(nested.ClrType, nested);

            return members;
        });

    // A value of the app's own class, or a collection or dictionary of them, as the serializer sees it.
    private static void WalkType(Walk walk, JsonElement stored, JsonNode? target, Type type, string path)
    {
        if (stored.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
            || TypeOf(Nullable.GetUnderlyingType(type) ?? type) is not { } info)
        {
            return;
        }

        if (info.Kind == JsonTypeInfoKind.Enumerable && info.ElementType is { } element)
        {
            var hasId = TypeOf(element) is { Kind: JsonTypeInfoKind.Object } item
                && item.Properties.Any(property => string.Equals(property.Name, "Id", StringComparison.OrdinalIgnoreCase));
            WalkList(walk, stored, target, hasId, (value, node) => WalkType(walk, value, node, element, path + "[]"));
        }
        else if (info.Kind == JsonTypeInfoKind.Dictionary && info.ElementType is { } entry
                 && stored.ValueKind == JsonValueKind.Object)
        {
            // The keys of a dictionary are data: a key that is gone stays gone.
            foreach (var property in stored.EnumerateObject())
            {
                var node = (target as JsonObject)?[property.Name];
                if (!walk.Writing || node is not null)
                    WalkType(walk, property.Value, node, entry, path + "[]");
            }
        }
        else if (info.Kind == JsonTypeInfoKind.Object && stored.ValueKind == JsonValueKind.Object
                 && (!walk.Writing || target is JsonObject)
                 && Concrete(info, stored, target as JsonObject) is { } concrete
                 // A class with [JsonExtensionData] holds its other names itself.
                 && !concrete.Properties.Any(property => property.IsExtensionData))
        {
            var members = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in concrete.Properties.Where(property => property.Get is not null))
                members[property.Name] = new Member(property.PropertyType, null);

            WalkObject(walk, stored, target as JsonObject, concrete.Type, members, null, path + ".");
        }
    }

    // The type whose names the object has: of a polymorphic type, the one its discriminator says, when the new value
    // is of the same one.
    private static JsonTypeInfo? Concrete(JsonTypeInfo info, JsonElement stored, JsonObject? target)
    {
        if (info.PolymorphismOptions is not { } options)
            return info.Type == typeof(object) || info.Type.IsInterface || info.Type.IsAbstract ? null : info;

        var name = options.TypeDiscriminatorPropertyName;
        var text = stored.TryGetProperty(name, out var discriminator) ? discriminator.GetRawText() : null;
        if (target is not null && target[name]?.ToJsonString() != text)
            return null;

        if (text is null)
            return info;

        return options.DerivedTypes
            .Where(candidate => JsonSerializer.Serialize(candidate.TypeDiscriminator) == text)
            .Select(candidate => TypeOf(candidate.DerivedType))
            .FirstOrDefault();
    }

    private static JsonTypeInfo? TypeOf(Type type)
    {
        try
        {
            return JsonColdStoreEntityRecordStore.ReadTypeInfo(type);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // Unknown names belong to their item. Items are matched by "Id" where they have one, else by position as long as
    // the items before them, or after them, are the same before and after the save.
    private static void WalkList(
        Walk walk,
        JsonElement stored,
        JsonNode? target,
        bool hasId,
        Action<JsonElement, JsonNode?> walkItem)
    {
        if (stored.ValueKind != JsonValueKind.Array)
            return;

        var old = stored.EnumerateArray().ToArray();
        if (!walk.Writing)
        {
            foreach (var item in old)
                walkItem(item, null);
            return;
        }

        if (target is not JsonArray items)
            return;

        if (hasId && IdsOf(old.Select(IdOfStored)) is { } oldIds && IdsOf(items.Select(IdOfNew)) is { } newIds)
        {
            for (var index = 0; index < newIds.Length; index++)
            {
                var position = Array.IndexOf(oldIds, newIds[index]);
                if (position >= 0)
                    walkItem(old[position], items[index]);
            }

            return;
        }

        var shorter = Math.Min(old.Length, items.Count);
        // Where items were added or removed, two items are the same only if they share something to tell them by.
        bool Matches(int was, int now) => Same(old[was], items[now])
            && (old.Length == items.Count || Shares(old[was], items[now]));
        var first = 0;
        while (first < shorter && Matches(first, first))
            first++;
        var last = 0;
        while (last < shorter - first && Matches(old.Length - 1 - last, items.Count - 1 - last))
            last++;

        for (var index = 0; index < first; index++)
            walkItem(old[index], items[index]);
        for (var index = 0; index < last; index++)
            walkItem(old[old.Length - 1 - index], items[items.Count - 1 - index]);

        foreach (var item in old[first..(old.Length - last)])
        {
            var before = walk.Names.Count;
            walkItem(item, null);
            if (walk.Names.Count > before)
            {
                walk.Names.RemoveRange(before, walk.Names.Count - before);
                walk.Lost = true;
            }
        }
    }

    private static string? IdOfStored(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object
        && JsonColdStoreEntityRecordStore.TryGetJsonProperty(item, "Id", out var id)
        && id.ValueKind != JsonValueKind.Null
            ? id.GetRawText()
            : null;

    private static string? IdOfNew(JsonNode? item) =>
        item is JsonObject value ? Find(value, "Id")?.ToJsonString() : null;

    // The identities, when every item has one of its own.
    private static string[]? IdsOf(IEnumerable<string?> ids)
    {
        var all = ids.ToArray();
        return all.All(id => id is not null) && all.Distinct(StringComparer.Ordinal).Count() == all.Length
            ? all.OfType<string>().ToArray()
            : null;
    }

    private static JsonNode? Find(JsonObject target, string name) =>
        target.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    // The same in every name that both have.
    private static bool Same(JsonElement old, JsonNode? item)
    {
        if (item is null)
            return old.ValueKind == JsonValueKind.Null;

        if (item is JsonObject value)
        {
            return old.ValueKind == JsonValueKind.Object && value.All(pair =>
                !JsonColdStoreEntityRecordStore.TryGetJsonProperty(old, pair.Key, out var was) || Same(was, pair.Value));
        }

        if (item is JsonArray array)
        {
            return old.ValueKind == JsonValueKind.Array && old.GetArrayLength() == array.Count
                && old.EnumerateArray().Select((was, index) => Same(was, array[index])).All(same => same);
        }

        using var scalar = JsonDocument.Parse(item.ToJsonString());
        return JsonElement.DeepEquals(old, scalar.RootElement);
    }

    private static bool Shares(JsonElement old, JsonNode? item) =>
        item is not JsonObject value || (old.ValueKind == JsonValueKind.Object && value.Any(pair =>
            pair.Value is not null && JsonColdStoreEntityRecordStore.TryGetJsonProperty(old, pair.Key, out _)));
}
