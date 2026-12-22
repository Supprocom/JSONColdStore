using System.Runtime.InteropServices;
using System.Text;

namespace JSONColdStore.Storage;

/// <summary>
/// Tells whether the folder at a path is still the same folder: one moved away and another put under its name
/// raises no notification when it is the watched folder or above it. On Linux it is the folder's device, number
/// and time of birth (the creation time .NET reports there changes with the folder's content); elsewhere its
/// creation time.
/// </summary>
internal readonly record struct JsonColdStoreFolderIdentity(ulong Device, ulong Number, long Born, uint BornFraction)
{
    private const int FromWorkingDirectory = -100;
    private const uint WantNumber = 0x100;
    private const uint WantBirth = 0x800;

    // struct statx has one layout on every architecture.
    private delegate int StatxCall(int directory, byte[] path, int flags, uint mask, byte[] result);

    private static readonly StatxCall? Statx = FindStatx();

    /// <summary>Null when there is no folder, or the system gives no way to tell one from another.</summary>
    internal static JsonColdStoreFolderIdentity? Of(string path)
    {
        if (!Directory.Exists(path))
            return null;

        if (!OperatingSystem.IsLinux())
            return new JsonColdStoreFolderIdentity(0, 0, Directory.GetCreationTimeUtc(path).Ticks, 0);

        var result = new byte[256];
        if (Statx is null
            || Statx(FromWorkingDirectory, Encoding.UTF8.GetBytes(path + '\0'), 0, WantNumber | WantBirth, result) != 0)
        {
            return null;
        }

        var given = BitConverter.ToUInt32(result, 0);
        if ((given & WantNumber) == 0)
            return null;

        var born = (given & WantBirth) != 0;
        return new JsonColdStoreFolderIdentity(
            ((ulong)BitConverter.ToUInt32(result, 136) << 32) | BitConverter.ToUInt32(result, 140),
            BitConverter.ToUInt64(result, 32),
            born ? BitConverter.ToInt64(result, 80) : 0,
            born ? BitConverter.ToUInt32(result, 88) : 0);
    }

    private static StatxCall? FindStatx() =>
        OperatingSystem.IsLinux()
        && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "statx", out var address)
            ? Marshal.GetDelegateForFunctionPointer<StatxCall>(address)
            : null;
}
