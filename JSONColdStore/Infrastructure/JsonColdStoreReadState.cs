using System.Runtime.CompilerServices;

namespace JSONColdStore.Infrastructure;

// The content of the file each instance was read from (or last saved to), in a plain store: a save compares it, so
// that it doesn't write over a change somebody made by hand in between.
internal static class JsonColdStoreReadState
{
    private static readonly ConditionalWeakTable<object, string> FileHashes = new();

    internal static void Remember(object instance, string fileHash) => FileHashes.AddOrUpdate(instance, fileHash);

    internal static bool TryGet(object instance, out string? fileHash) => FileHashes.TryGetValue(instance, out fileHash);
}
