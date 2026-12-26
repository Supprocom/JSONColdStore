using System.Runtime.InteropServices;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

// A process that is being started holds a copy of every open file of its parent until it runs its program, and a
// lock goes with the copy. So a file the library has closed must not stay locked: it opens it again a moment later.
// dup gives the same kind of copy as starting a process does, and keeps it for as long as the test wants.
public sealed class JsonColdStoreClosedFileLockTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jsoncoldstore-closed-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWrittenFileCanBeReadWhileAProcessIsBeingStarted(bool async)
    {
        if (OperatingSystem.IsWindows())
            return; // The handles are not inherited there.

        var path = Path.Combine(_root, "record.json");
        var stream = JsonColdStoreSafeFiles.CreateNew(_root, path);
        stream.Write([1, 2, 3]);
        using var copy = Copy.Of(stream);
        if (async)
            await stream.DisposeAsync();
        else
            stream.Dispose();

        Assert.Equal([1, 2, 3], JsonColdStoreSafeFiles.ReadAllBytes(_root, path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClosedFileCanBeLockedWhileAProcessIsBeingStarted(bool readBefore)
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = Path.Combine(_root, "lock");
        File.WriteAllBytes(path, [1]);
        var stream = readBefore
            ? JsonColdStoreSafeFiles.OpenRead(_root, path)
            : JsonColdStoreSafeFiles.OpenOrCreate(_root, path, exclusive: true);
        using var copy = Copy.Of(stream);
        stream.Dispose();

        using var again = JsonColdStoreSafeFiles.OpenOrCreate(_root, path, exclusive: true);
        Assert.Equal(1, again.Length);
    }

    private sealed class Copy(int number) : IDisposable
    {
        public static Copy Of(FileStream stream)
        {
            var copy = Duplicate((int)stream.SafeFileHandle.DangerousGetHandle());
            Assert.True(copy >= 0, "dup failed: " + Marshal.GetLastPInvokeError());
            return new Copy(copy);
        }

        public void Dispose() => Assert.Equal(0, Close(number));

        [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
        private static extern int Duplicate(int file);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int Close(int file);
    }
}
