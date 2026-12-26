using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JSONColdStore.Storage;

/// <summary>
/// The one way to a file or folder inside the store: opened, written, moved and deleted without following a link.
/// The store's folder is opened first, then each folder below it from the opened one before, and the file from its
/// opened folder. A path is never looked at and then used, so an exchange in between leads nowhere else. What is
/// above the store's folder belongs to the system and is trusted. Linux and macOS do this through libc, Windows
/// through ntdll; other systems look at the path before each use.
/// </summary>
/// <remarks>
/// A link is a <see cref="JsonColdStoreUnsafePathException"/>, and so is what is neither file nor folder. Everything
/// else is the exception that <see cref="File"/> and <see cref="Directory"/> throw. A listing of a folder is not made
/// here: it only gives names.
/// </remarks>
internal static class JsonColdStoreSafeFiles
{
    private const string LinkedRoot = "The configured JSONColdStore database directory cannot be a reparse point.";
    private const string LinkedFolder = "The JSONColdStore path cannot contain reparse-point child directories.";
    private const string LinkedName = "The JSONColdStore file cannot be a reparse point.";

    /// <summary>
    /// Called with the full path when its folder is open and the file or folder in it is not yet; in a deletion with
    /// all that a folder holds, also with each folder before its content is listed.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> BetweenFolderAndFileForTests = new();

    // ----- files --------------------------------------------------------------------------------

    /// <summary>Opens a file for reading without stopping a writer that replaces or deletes it.</summary>
    internal static FileStream OpenRead(string root, string path) => OpenStream(root, path, Use.Read);

    internal static byte[] ReadAllBytes(string root, string path)
    {
        using var stream = OpenRead(root, path);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static async Task<byte[]> ReadAllBytesAsync(
        string root,
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenRead(root, path);
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>Creates a file for writing. An <see cref="IOException"/> when the name is taken.</summary>
    internal static FileStream CreateNew(string root, string path) => OpenStream(root, path, Use.CreateNew);

    /// <summary>
    /// Opens a file for writing and creates it where it is missing. Exclusive: to read and write, and an
    /// <see cref="IOException"/> while somebody else holds it, as with <see cref="FileShare.None"/>. Otherwise the
    /// stream is at the end of the file.
    /// </summary>
    internal static FileStream OpenOrCreate(string root, string path, bool exclusive) =>
        OpenStream(root, path, exclusive ? Use.Exclusive : Use.Append);

    /// <summary>The time of the last write; for what isn't there the same early time as from <see cref="File"/>.</summary>
    internal static DateTime GetLastWriteTimeUtc(string root, string path)
    {
        try
        {
            using var folder = OpenFolderOf(root, path, out var name);
            using var handle = folder.OpenFile(name, Use.GetTime);
            return File.GetLastWriteTimeUtc(handle);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return DateTime.FromFileTimeUtc(0);
        }
    }

    internal static void SetLastWriteTimeUtc(string root, string path, DateTime time)
    {
        using var folder = OpenFolderOf(root, path, out var name);
        using var handle = folder.OpenFile(name, Use.SetTime);
        File.SetLastWriteTimeUtc(handle, time);
    }

    /// <summary>Deletes a file. False when it, or a folder above it, isn't there.</summary>
    internal static bool DeleteFile(string root, string path)
    {
        Folder folder;
        string name;
        try
        {
            folder = OpenFolderOf(root, path, out name);
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        using (folder)
        {
            if (folder.IsLink(name))
                throw new JsonColdStoreUnsafePathException(LinkedName);

            return folder.Delete(name, isFolder: false);
        }
    }

    // ----- files and folders --------------------------------------------------------------------

    /// <summary>
    /// Moves a file or folder. Without <paramref name="overwrite"/> an <see cref="IOException"/> when the new name
    /// is taken. A file, but no folder, can also go to another file system that is mounted inside the store.
    /// </summary>
    internal static void Move(string root, string from, string to, bool overwrite)
    {
        using (var source = OpenFolder(root, from, out var fromName))
        using (var target = OpenFolder(root, to, out var toName))
        {
            BetweenFolderAndFileForTests.Value?.Invoke(from);
            BetweenFolderAndFileForTests.Value?.Invoke(to);
            if (source.IsLink(fromName) || target.IsLink(toName))
                throw new JsonColdStoreUnsafePathException(LinkedName);
            if (!overwrite && target.Exists(toName))
                throw new IOException($"Cannot create '{to}' because a file or directory with the same name already exists.");
            if (source.Rename(fromName, target, toName, overwrite))
                return;
        }

        MoveToOtherFileSystem(root, from, to, overwrite);
    }

    // The copy gets its name only when it is complete, and the file goes only after that.
    private static void MoveToOtherFileSystem(string root, string from, string to, bool overwrite)
    {
        var copy = Path.Combine(Path.GetDirectoryName(to)!, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var source = OpenRead(root, from))
            using (var target = CreateNew(root, copy))
            {
                source.CopyTo(target);
                target.Flush(flushToDisk: true);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(target.SafeFileHandle, File.GetUnixFileMode(source.SafeFileHandle));
                File.SetLastWriteTimeUtc(target.SafeFileHandle, File.GetLastWriteTimeUtc(source.SafeFileHandle));
            }

            Move(root, copy, to, overwrite);
        }
        catch
        {
            try
            {
                DeleteFile(root, copy);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        DeleteFile(root, from);
    }

    /// <summary>Creates every missing folder on the path below the store's folder, which must be there.</summary>
    internal static void CreateFolder(string root, string path)
    {
        var names = Names(root, path, out var fullRoot);
        var folder = Folder.OpenRoot(fullRoot);
        try
        {
            foreach (var name in names)
            {
                var next = folder.TryOpenFolder(name, out var found);
                if (found == Found.Nothing)
                {
                    BetweenFolderAndFileForTests.Value?.Invoke(folder.PathOf(name));
                    folder.CreateFolder(name);
                    next = folder.TryOpenFolder(name, out found);
                }

                if (found == Found.File)
                {
                    throw new IOException(
                        $"Cannot create '{folder.PathOf(name)}' because a file or directory with the same name already exists.");
                }

                next = OpenedOrThrow(next, found, folder, name);
                folder.Dispose();
                folder = next;
            }
        }
        finally
        {
            folder.Dispose();
        }
    }

    /// <summary>
    /// Creates the store's own folder and those above it where they are missing. For its owner only on Linux and
    /// macOS, when asked for; a folder that is there keeps its permissions.
    /// </summary>
    internal static void CreateRoot(string root, bool ownerOnly)
    {
        if (ownerOnly && !OperatingSystem.IsWindows() && !JsonColdStoreFileSystem.DirectoryExists(root))
        {
            // The folders above it are created as usual.
            if (Path.GetDirectoryName(root) is { } parent)
                Directory.CreateDirectory(parent);
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(root);
        }
    }

    /// <summary>
    /// Deletes a folder, also the store's own; recursive with all it holds. A link inside it is deleted itself, and
    /// what it leads to stays. What can't be deleted doesn't stop the rest and is thrown at the end.
    /// </summary>
    internal static void DeleteFolder(string root, string path, bool recursive)
    {
        if (Names(root, path, out var fullRoot).Length == 0)
        {
            using (var store = Folder.OpenRoot(fullRoot))
            {
                if (recursive)
                    Empty(store);
            }

            Folder.DeleteRoot(fullRoot);
            return;
        }

        using var folder = OpenFolderOf(root, path, out var name);
        using (var opened = OpenedOrThrow(folder.TryOpenFolder(name, out var found), found, folder, name))
        {
            if (recursive)
                Empty(opened);
        }

        if (!folder.Delete(name, isFolder: true))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{path}'.");
    }

    private static void Empty(Folder folder)
    {
        Exception? first = null;
        Empty(folder, ref first);
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
    }

    private static void Empty(Folder folder, ref Exception? first)
    {
        BetweenFolderAndFileForTests.Value?.Invoke(folder.Path);
        string[] names;
        try
        {
            // Only names: each is opened or deleted in the opened folder, whatever the path leads to by now.
            names = [.. Directory.EnumerateFileSystemEntries(folder.Path).Select(entry => Path.GetFileName(entry))];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            first ??= exception;
            return;
        }

        foreach (var name in names)
        {
            try
            {
                var inner = folder.TryOpenFolder(name, out _);
                if (inner is not null)
                {
                    using (inner)
                        Empty(inner, ref first);
                }

                folder.Delete(name, isFolder: inner is not null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                first ??= exception;
            }
        }
    }

    // ----- the way to a file --------------------------------------------------------------------

    private enum Use
    {
        Read,
        CreateNew,
        Exclusive,
        Append,
        GetTime,
        SetTime,
    }

    private enum Found
    {
        Nothing,
        Folder,
        Link,
        File,
    }

    private static FileStream OpenStream(string root, string path, Use use)
    {
        using var folder = OpenFolderOf(root, path, out var name);
        var handle = folder.OpenFile(name, use);
        FileStream? stream = null;
        try
        {
            var attributes = File.GetAttributes(handle);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new JsonColdStoreUnsafePathException(LinkedName);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");

            stream = folder.Stream(
                handle,
                use switch
                {
                    Use.Read => FileAccess.Read,
                    Use.Exclusive => FileAccess.ReadWrite,
                    _ => FileAccess.Write,
                });
            // A pipe, a socket or a terminal: reading it could wait for ever.
            if (!stream.CanSeek)
                throw new JsonColdStoreUnsafePathException($"The JSONColdStore file '{path}' is not an ordinary file.");
            if (use == Use.Append)
                stream.Seek(0, SeekOrigin.End);

            return stream;
        }
        catch
        {
            stream?.Dispose();
            handle.Dispose();
            throw;
        }
    }

    private static Folder OpenFolderOf(string root, string path, out string name)
    {
        var folder = OpenFolder(root, path, out name);
        try
        {
            BetweenFolderAndFileForTests.Value?.Invoke(path);
            return folder;
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    // The opened folder that the last name of the path is in.
    private static Folder OpenFolder(string root, string path, out string name)
    {
        var names = Names(root, path, out var fullRoot);
        if (names.Length == 0)
            throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");

        name = names[^1];
        var folder = Folder.OpenRoot(fullRoot);
        try
        {
            foreach (var part in names.AsSpan(0, names.Length - 1))
            {
                var next = OpenedOrThrow(folder.TryOpenFolder(part, out var found), found, folder, part);
                folder.Dispose();
                folder = next;
            }

            return folder;
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    private static Folder OpenedOrThrow(Folder? opened, Found found, Folder folder, string name) =>
        opened ?? throw (found == Found.Link
            ? (Exception)new JsonColdStoreUnsafePathException(LinkedFolder)
            : new DirectoryNotFoundException($"Could not find a part of the path '{folder.PathOf(name)}'."));

    // The names from the store's folder to the path.
    private static string[] Names(string root, string path, out string fullRoot)
    {
        // With a separator behind it, a link would be followed.
        fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(fullPath, fullRoot, comparison))
            return [];

        var start = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(start, comparison))
            throw new JsonColdStoreUnsafePathException($"The path '{path}' is not in the store's folder.");

        return fullPath[start.Length..].Split(Path.DirectorySeparatorChar);
    }

    /// <summary>An opened folder. Every name is one part of a path and is looked up in this folder, not from its path.</summary>
    private abstract class Folder(string path) : IDisposable
    {
        internal string Path { get; } = path;

        internal static Folder OpenRoot(string root) =>
            OperatingSystem.IsWindows() ? WindowsFolder.Open(root)
            : UnixFolder.IsSupported ? UnixFolder.Open(root)
            : FolderByPath.Open(root);

        /// <summary>Deletes the store's own folder, which has to be empty.</summary>
        internal static void DeleteRoot(string root)
        {
            if (UnixFolder.IsSupported)
                UnixFolder.DeleteEmptyRoot(root);
            else
                Directory.Delete(root, recursive: false);
        }

        internal string PathOf(string name) => System.IO.Path.Combine(Path, name);

        /// <summary>Null when there is no folder of that name; <paramref name="found"/> says what there is.</summary>
        internal abstract Folder? TryOpenFolder(string name, out Found found);

        /// <summary>Creates a folder. One that is there already is no error.</summary>
        internal abstract void CreateFolder(string name);

        internal abstract SafeFileHandle OpenFile(string name, Use use);

        /// <summary>The stream over a handle that <see cref="OpenFile"/> gave.</summary>
        internal virtual FileStream Stream(SafeFileHandle handle, FileAccess access) => new(handle, access, bufferSize: 4096);

        internal abstract bool IsLink(string name);

        internal abstract bool Exists(string name);

        /// <summary>False when the target is on another file system.</summary>
        internal abstract bool Rename(string name, Folder target, string targetName, bool overwrite);

        /// <summary>Deletes a file, a link itself or an empty folder. False when it isn't there.</summary>
        internal abstract bool Delete(string name, bool isFolder);

        public abstract void Dispose();
    }

    // ----- Linux and macOS ----------------------------------------------------------------------

    private sealed class UnixFolder : Folder
    {
        private const int NoEntry = 2;
        private const int Interrupted = 4;
        private const int BadHandle = 9;
        private const int NoAccess = 13;
        private const int AlreadyExists = 17;
        private const int OtherFileSystem = 18;
        private const int NotAFolder = 20;
        private const int IsAFolder = 21;
        private const int NotPermitted = 1;

        // The numbers of both systems, from their headers. On arm and ppc64le Linux has its own for two of them.
        private static readonly bool Mac = OperatingSystem.IsMacOS();
        private static readonly bool OwnNumbers = !Mac
            && RuntimeInformation.ProcessArchitecture
                is Architecture.Arm or Architecture.Armv6 or Architecture.Arm64 or Architecture.Ppc64le;

        private static readonly int WouldBlock = Mac ? 35 : 11;
        private static readonly int LinkInTheWay = Mac ? 62 : 40;
        private static readonly int NameTooLong = Mac ? 63 : 36;

        private const int WriteOnly = 1;
        private const int ReadWrite = 2;
        private static readonly int Create = Mac ? 0x200 : 0x40;
        private static readonly int Exclusive = Mac ? 0x800 : 0x80;
        private static readonly int Append = Mac ? 0x8 : 0x400;
        private static readonly int DontWait = Mac ? 0x4 : 0x800;
        private static readonly int DontInherit = Mac ? 0x1000000 : 0x80000;
        private static readonly int DontFollow = Mac ? 0x100 : OwnNumbers ? 0x8000 : 0x20000;
        private static readonly int FolderOnly = Mac ? 0x100000 : OwnNumbers ? 0x4000 : 0x10000;

        // Linux: only as a place to look names up in, which needs no permission to list the folder.
        private static readonly int PlaceOnly = Mac ? 0 : 0x200000;

        private static readonly int FromWorkingDirectory = Mac ? -2 : -100;
        private static readonly int RemoveFolder = Mac ? 0x80 : 0x200;

        private const int LockShared = 1;
        private const int LockExclusive = 2;
        private const int LockDontWait = 4;
        private const int LockRelease = 8;

        // Less the umask, as .NET creates them.
        private const uint NewFile = 0x1B6;
        private const uint NewFolder = 0x1FF;

        private readonly SafeFileHandle _handle;

        private UnixFolder(string path, SafeFileHandle handle)
            : base(path) => _handle = handle;

        internal static bool IsSupported { get; } = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

        // Good for as long as this folder is not disposed.
        private int Number => (int)_handle.DangerousGetHandle();

        internal static UnixFolder Open(string root) =>
            TryOpen(FromWorkingDirectory, root, root, out var found)
            ?? throw (found == Found.Link
                ? (Exception)new JsonColdStoreUnsafePathException(LinkedRoot)
                : new DirectoryNotFoundException($"Could not find a part of the path '{root}'."));

        internal static void DeleteEmptyRoot(string root)
        {
            var name = Bytes(root);
            if (Call(() => unlinkat(FromWorkingDirectory, name, RemoveFolder), out var error) < 0)
                throw Error(error, root, isFolder: true);
        }

        internal override Folder? TryOpenFolder(string name, out Found found) =>
            TryOpen(Number, name, PathOf(name), out found);

        private static UnixFolder? TryOpen(int from, string name, string path, out Found found)
        {
            var opened = OpenAt(from, name, PlaceOnly | FolderOnly | DontFollow | DontInherit, 0, out var error);
            if (opened >= 0)
            {
                found = Found.Folder;
                return new UnixFolder(path, new SafeFileHandle(opened, ownsHandle: true));
            }

            // A link is "no folder" or "a link in the way", depending on the system.
            if (error == NotAFolder || error == LinkInTheWay)
                found = IsLink(from, name) ? Found.Link : Found.File;
            else if (error == NoEntry)
                found = Found.Nothing;
            else
                throw Error(error, path, isFolder: true);

            return null;
        }

        internal override void CreateFolder(string name)
        {
            var bytes = Bytes(name);
            if (Call(() => mkdirat(Number, bytes, NewFolder), out var error) < 0 && error != AlreadyExists)
                throw Error(error, PathOf(name), isFolder: true);
        }

        internal override SafeFileHandle OpenFile(string name, Use use)
        {
            var flags = use switch
            {
                Use.CreateNew => WriteOnly | Create | Exclusive,
                Use.Exclusive => ReadWrite | Create,
                Use.Append => WriteOnly | Create | Append,
                _ => 0,
            };
            // Without "don't wait", opening a pipe waits for its other end.
            var opened = OpenAt(Number, name, flags | DontFollow | DontInherit | DontWait, NewFile, out var error);
            if (opened < 0)
            {
                throw error == LinkInTheWay ? new JsonColdStoreUnsafePathException(LinkedName)
                    : error == IsAFolder ? Error(NoAccess, PathOf(name), isFolder: false)
                    : Error(error, PathOf(name), isFolder: false);
            }

            var handle = new SafeFileHandle(opened, ownsHandle: true);

            // The locks that .NET takes for a stream it opens itself. As there, a file system without locks is no error.
            var wanted = use switch
            {
                Use.Read => LockShared,
                Use.CreateNew or Use.Exclusive => LockExclusive,
                _ => 0,
            };
            if (wanted != 0
                && Call(() => flock(opened, wanted | LockDontWait), out error) < 0
                && error == WouldBlock)
            {
                handle.Dispose();
                throw Error(error, PathOf(name), isFolder: false);
            }

            return handle;
        }

        internal override FileStream Stream(SafeFileHandle handle, FileAccess access) => new UnlockingStream(handle, access);

        // Releases the lock before the file is closed, as .NET does for a file it opened itself. Closing alone is not
        // enough: a process that is being started holds a copy of the handle until it runs its program, and the lock
        // stays with the copy. The next open of the file would be refused meanwhile.
        private sealed class UnlockingStream(SafeFileHandle handle, FileAccess access)
            : FileStream(handle, access, bufferSize: 4096)
        {
            private readonly SafeFileHandle _handle = handle;

            protected override void Dispose(bool disposing)
            {
                try
                {
                    if (disposing && !_handle.IsClosed)
                    {
                        try
                        {
                            Flush();
                        }
                        finally
                        {
                            // A failure leaves the lock to the close, as before.
                            _ = Call(() => flock((int)_handle.DangerousGetHandle(), LockRelease), out _);
                        }
                    }
                }
                finally
                {
                    base.Dispose(disposing);
                }
            }
        }

        internal override bool IsLink(string name) => IsLink(Number, name);

        private static bool IsLink(int folder, string name)
        {
            var bytes = Bytes(name);
            var start = new byte[1];
            return Call(() => (int)readlinkat(folder, bytes, start, 1), out _) >= 0;
        }

        internal override bool Exists(string name)
        {
            var bytes = Bytes(name);
            return Call(() => faccessat(Number, bytes, 0, 0), out _) >= 0;
        }

        internal override bool Rename(string name, Folder target, string targetName, bool overwrite)
        {
            var from = Bytes(name);
            var to = Bytes(targetName);
            var toFolder = ((UnixFolder)target).Number;
            if (Call(() => renameat(Number, from, toFolder, to), out var error) >= 0)
                return true;

            return error == OtherFileSystem
                ? false
                : throw Error(error, PathOf(name), isFolder: false);
        }

        internal override bool Delete(string name, bool isFolder)
        {
            var bytes = Bytes(name);
            if (Call(() => unlinkat(Number, bytes, isFolder ? RemoveFolder : 0), out var error) >= 0)
                return true;

            return error == NoEntry
                ? false
                : throw Error(error == IsAFolder ? NoAccess : error, PathOf(name), isFolder);
        }

        public override void Dispose() => _handle.Dispose();

        private static byte[] Bytes(string name) => Encoding.UTF8.GetBytes(name + '\0');

        private static int OpenAt(int folder, string name, int flags, uint mode, out int error)
        {
            var bytes = Bytes(name);
            // The mode is a variable argument. macOS on arm64 passes those on the stack, after the eight registers.
            return Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? Call(() => openatWithModeOnStack(folder, bytes, flags, 0, 0, 0, 0, 0, (nint)mode), out error)
                : Call(() => openat(folder, bytes, flags, mode), out error);
        }

        private static int Call(Func<int> call, out int error)
        {
            while (true)
            {
                var result = call();
                error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
                if (error != Interrupted)
                    return result;
            }
        }

        // The exceptions that .NET makes of the same errors.
        private static Exception Error(int error, string path, bool isFolder)
        {
            var reason = Marshal.GetPInvokeErrorMessage(error);
            if (error == NameTooLong)
                return new PathTooLongException($"The path '{path}' is too long, or a component of the specified path is too long.");
            if (error == WouldBlock)
                return new IOException($"The process cannot access the file '{path}' because it is being used by another process.", error);

            return error switch
            {
                NoEntry when !isFolder => new FileNotFoundException($"Could not find file '{path}'.", path),
                NoEntry or NotAFolder => new DirectoryNotFoundException($"Could not find a part of the path '{path}'."),
                NoAccess or NotPermitted or BadHandle => new UnauthorizedAccessException(
                    $"Access to the path '{path}' is denied.",
                    new IOException(reason, error)),
                _ => new IOException($"{reason} : '{path}'", error),
            };
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int openat(int folder, byte[] name, int flags, uint mode);

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int openatWithModeOnStack(
            int folder, byte[] name, int flags, nint unused4, nint unused5, nint unused6, nint unused7, nint unused8, nint mode);

        [DllImport("libc", SetLastError = true)]
        private static extern int mkdirat(int folder, byte[] name, uint mode);

        [DllImport("libc", SetLastError = true)]
        private static extern int renameat(int fromFolder, byte[] from, int toFolder, byte[] to);

        [DllImport("libc", SetLastError = true)]
        private static extern int unlinkat(int folder, byte[] name, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern nint readlinkat(int folder, byte[] name, byte[] target, nuint size);

        [DllImport("libc", SetLastError = true)]
        private static extern int faccessat(int folder, byte[] name, int mode, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int flock(int file, int operation);
    }

    // ----- Windows ------------------------------------------------------------------------------

    private sealed class WindowsFolder : Folder
    {
        // Access rights.
        private const uint ListFolder = 0x1;
        private const uint LookUpInFolder = 0x20;
        private const uint ReadAttributes = 0x80;
        private const uint WriteAttributes = 0x100;
        private const uint DeleteIt = 0x10000;
        private const uint Synchronize = 0x100000;
        private const uint ReadIt = 0x120089;
        private const uint WriteIt = 0x120116;
        private const uint OpenedFolder = ListFolder | LookUpInFolder | ReadAttributes | Synchronize;

        private const uint ShareRead = 1;
        private const uint ShareWrite = 2;
        private const uint ShareDelete = 4;
        private const uint ShareAll = ShareRead | ShareWrite | ShareDelete;

        // What to do: open what is there, create what isn't, or either.
        private const uint OpenExisting = 1;
        private const uint CreateOnly = 2;
        private const uint OpenOrCreateIt = 3;

        private const uint FolderOption = 0x1;
        private const uint SynchronousOption = 0x20;
        private const uint LinkItselfOption = 0x200000;

        private const uint NormalFile = 0x80;
        private const uint IgnoreCase = 0x40;

        private const int NotAFolder = unchecked((int)0xC0000103);
        private const int OtherFileSystem = unchecked((int)0xC00000D4);

        private const int FileNotFound = 2;
        private const int PathNotFound = 3;
        private const int AccessDenied = 5;
        // The answer for a name that no file can have, such as one that is too long.
        private const int InvalidName = 123;
        private const int AlreadyExists = 183;
        private const int FileNameTooLong = 206;
        private const int NotAFolderName = 267;

        private readonly SafeFileHandle _handle;

        private WindowsFolder(string path, SafeFileHandle handle)
            : base(path) => _handle = handle;

        internal static WindowsFolder Open(string root)
        {
            const uint openExisting = 3;
            const uint folderAndLinkItself = 0x02000000 | 0x00200000;
            var handle = CreateFileW(LongName(root), OpenedFolder, ShareAll, 0, openExisting, folderAndLinkItself, 0);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw Error(error, root, isFolder: true);
            }

            var attributes = AttributesOrDispose(handle);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                handle.Dispose();
                throw new JsonColdStoreUnsafePathException(LinkedRoot);
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                handle.Dispose();
                throw new DirectoryNotFoundException($"Could not find a part of the path '{root}'.");
            }

            return new WindowsFolder(root, handle);
        }

        internal override Folder? TryOpenFolder(string name, out Found found)
        {
            var handle = TryOpen(name, OpenedFolder, ShareAll, OpenExisting, FolderOption, out var status);
            if (handle is null)
            {
                if (status == NotAFolder)
                {
                    found = IsLink(name) ? Found.Link : Found.File;
                    return null;
                }

                var error = RtlNtStatusToDosError(status);
                if (error is not (FileNotFound or PathNotFound or InvalidName))
                    throw Error(error, PathOf(name), isFolder: true);

                found = Found.Nothing;
                return null;
            }

            if ((AttributesOrDispose(handle) & FileAttributes.ReparsePoint) != 0)
            {
                handle.Dispose();
                found = Found.Link;
                return null;
            }

            found = Found.Folder;
            return new WindowsFolder(PathOf(name), handle);
        }

        internal override void CreateFolder(string name)
        {
            using var handle = TryOpen(name, OpenedFolder, ShareAll, CreateOnly, FolderOption, out var status);
            if (handle is null && RtlNtStatusToDosError(status) is var error and not AlreadyExists)
                throw Error(error, PathOf(name), isFolder: true);
        }

        internal override SafeFileHandle OpenFile(string name, Use use)
        {
            var (access, share, what) = use switch
            {
                Use.Read => (ReadIt, ShareAll, OpenExisting),
                Use.CreateNew => (WriteIt | ReadAttributes, 0u, CreateOnly),
                // The holder deletes the file before it releases it.
                Use.Exclusive => (ReadIt | WriteIt, ShareRead | ShareDelete, OpenOrCreateIt),
                Use.Append => (WriteIt | ReadAttributes, ShareRead, OpenOrCreateIt),
                Use.GetTime => (ReadAttributes | Synchronize, ShareAll, OpenExisting),
                _ => (ReadAttributes | WriteAttributes | Synchronize, ShareAll, OpenExisting),
            };
            var handle = TryOpen(name, access, share, what, 0, out var status);
            if (handle is null)
            {
                var error = RtlNtStatusToDosError(status);
                // To open what is there, a name that no file can have is a file that isn't there.
                throw Error(error == InvalidName && what == OpenExisting ? FileNotFound : error, PathOf(name), isFolder: false);
            }

            if ((AttributesOrDispose(handle) & FileAttributes.ReparsePoint) == 0)
                return handle;

            handle.Dispose();
            throw new JsonColdStoreUnsafePathException(LinkedName);
        }

        internal override bool IsLink(string name)
        {
            using var handle = TryOpen(name, ReadAttributes | Synchronize, ShareAll, OpenExisting, 0, out _);
            return handle is not null && (File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0;
        }

        internal override bool Exists(string name)
        {
            using var handle = TryOpen(name, ReadAttributes | Synchronize, ShareAll, OpenExisting, 0, out var status);
            return handle is not null || RtlNtStatusToDosError(status) is not (FileNotFound or PathNotFound or InvalidName);
        }

        internal override bool Rename(string name, Folder target, string targetName, bool overwrite)
        {
            using var handle = TryOpen(name, DeleteIt | ReadAttributes | Synchronize, ShareAll, OpenExisting, 0, out var status)
                ?? throw Error(RtlNtStatusToDosError(status), PathOf(name), isFolder: false);

            // Flags or a yes/no, the target's folder, the length of the name in bytes, the name.
            var folderAt = nint.Size;
            var lengthAt = folderAt + nint.Size;
            var nameAt = lengthAt + sizeof(int);
            var text = Encoding.Unicode.GetBytes(targetName);
            var size = Math.Max(nameAt + text.Length + sizeof(char), lengthAt + nint.Size);
            var information = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, information, size);
                Marshal.WriteIntPtr(information, folderAt, ((WindowsFolder)target)._handle.DangerousGetHandle());
                Marshal.WriteInt32(information, lengthAt, text.Length);
                Marshal.Copy(text, 0, information + nameAt, text.Length);

                const int replace = 1;
                const int evenIfOpen = 2;
                Marshal.WriteInt32(information, evenIfOpen | (overwrite ? replace : 0));
                status = NtSetInformationFile(handle, out _, information, (uint)size, RenameWithFlags);
                if (IsUnknown(status))
                {
                    Marshal.WriteInt32(information, overwrite ? replace : 0);
                    status = NtSetInformationFile(handle, out _, information, (uint)size, RenameOnly);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(information);
            }

            if (status >= 0)
                return true;

            return status == OtherFileSystem
                ? false
                : throw Error(RtlNtStatusToDosError(status), PathOf(name), isFolder: false);
        }

        internal override bool Delete(string name, bool isFolder)
        {
            using var handle = TryOpen(name, DeleteIt | ReadAttributes | Synchronize, ShareAll, OpenExisting, 0, out var status);
            if (handle is null)
            {
                var error = RtlNtStatusToDosError(status);
                return error is FileNotFound or PathNotFound or InvalidName
                    ? false
                    : throw Error(error, PathOf(name), isFolder);
            }

            var attributes = File.GetAttributes(handle);
            if (!isFolder && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                throw Error(AccessDenied, PathOf(name), isFolder);

            const int delete = 1;
            const int evenIfOpen = 2;
            var information = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(information, delete | evenIfOpen);
                status = NtSetInformationFile(handle, out _, information, sizeof(int), DeleteWithFlags);
                if (IsUnknown(status))
                {
                    Marshal.WriteInt32(information, delete);
                    status = NtSetInformationFile(handle, out _, information, 1, DeleteOnly);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(information);
            }

            return status >= 0 ? true : throw Error(RtlNtStatusToDosError(status), PathOf(name), isFolder);
        }

        public override void Dispose() => _handle.Dispose();

        private SafeFileHandle? TryOpen(string name, uint access, uint share, uint what, uint options, out int status)
        {
            var text = Marshal.StringToHGlobalUni(name);
            var counted = Marshal.AllocHGlobal(Marshal.SizeOf<CountedText>());
            try
            {
                var length = (ushort)checked(name.Length * sizeof(char));
                Marshal.StructureToPtr(new CountedText { Length = length, Size = length, Text = text }, counted, fDeleteOld: false);
                var place = new Place
                {
                    Length = (uint)Marshal.SizeOf<Place>(),
                    Folder = _handle.DangerousGetHandle(),
                    Name = counted,
                    Attributes = IgnoreCase,
                };
                status = NtCreateFile(
                    out var handle,
                    access,
                    ref place,
                    out _,
                    0,
                    NormalFile,
                    share,
                    what,
                    options | SynchronousOption | LinkItselfOption,
                    0,
                    0);
                return status >= 0 ? new SafeFileHandle(handle, ownsHandle: true) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(counted);
                Marshal.FreeHGlobal(text);
            }
        }

        private static FileAttributes AttributesOrDispose(SafeFileHandle handle)
        {
            try
            {
                return File.GetAttributes(handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static string LongName(string path)
        {
            const int longest = 247;
            if (path.Length <= longest || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path;

            return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        }

        // What an older Windows or a file system without the newer way answers.
        private static bool IsUnknown(int status) => (uint)status is 0xC0000003 or 0xC000000D or 0xC0000010 or 0xC00000BB;

        // The exceptions that .NET makes of the same errors.
        private static Exception Error(int error, string path, bool isFolder)
        {
            var code = unchecked((int)0x80070000) | error;
            var reason = new Win32Exception(error).Message;
            return error switch
            {
                FileNotFound when !isFolder => new FileNotFoundException($"Could not find file '{path}'.", path),
                FileNotFound or PathNotFound or NotAFolderName =>
                    new DirectoryNotFoundException($"Could not find a part of the path '{path}'."),
                AccessDenied => new UnauthorizedAccessException($"Access to the path '{path}' is denied."),
                FileNameTooLong => new PathTooLongException(
                    $"The path '{path}' is too long, or a component of the specified path is too long."),
                _ => new IOException($"{reason} : '{path}'", code),
            };
        }

        private const int RenameOnly = 10;
        private const int DeleteOnly = 13;
        private const int DeleteWithFlags = 64;
        private const int RenameWithFlags = 65;

        [StructLayout(LayoutKind.Sequential)]
        private struct CountedText
        {
            internal ushort Length;
            internal ushort Size;
            internal nint Text;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Place
        {
            internal uint Length;
            internal nint Folder;
            internal nint Name;
            internal uint Attributes;
            internal nint Security;
            internal nint SecurityQuality;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Outcome
        {
            internal nint Status;
            internal nint Information;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string path, uint access, uint share, nint security, uint what, uint flags, nint template);

        [DllImport("ntdll", ExactSpelling = true)]
        private static extern int NtCreateFile(
            out nint handle,
            uint access,
            ref Place place,
            out Outcome outcome,
            nint size,
            uint attributes,
            uint share,
            uint what,
            uint options,
            nint extended,
            uint extendedLength);

        [DllImport("ntdll", ExactSpelling = true)]
        private static extern int NtSetInformationFile(
            SafeFileHandle file, out Outcome outcome, nint information, uint length, int kind);

        [DllImport("ntdll", ExactSpelling = true)]
        private static extern int RtlNtStatusToDosError(int status);
    }

    // ----- other systems ------------------------------------------------------------------------

    // Without a way to open a name in an opened folder: each use looks at the path first.
    private sealed class FolderByPath : Folder
    {
        private FolderByPath(string path)
            : base(path)
        {
        }

        internal static FolderByPath Open(string root)
        {
            JsonColdStoreFileGuard.ThrowIfReparsePoint(root, LinkedRoot);
            return JsonColdStoreFileSystem.DirectoryExists(root)
                ? new FolderByPath(root)
                : throw new DirectoryNotFoundException($"Could not find a part of the path '{root}'.");
        }

        internal override Folder? TryOpenFolder(string name, out Found found)
        {
            var path = PathOf(name);
            found = JsonColdStoreFileSystem.TryGetAttributes(path) switch
            {
                null => Found.Nothing,
                { } attributes when (attributes & FileAttributes.ReparsePoint) != 0 => Found.Link,
                { } attributes when (attributes & FileAttributes.Directory) != 0 => Found.Folder,
                _ => Found.File,
            };
            return found == Found.Folder ? new FolderByPath(path) : null;
        }

        internal override void CreateFolder(string name) => Directory.CreateDirectory(PathOf(name));

        internal override SafeFileHandle OpenFile(string name, Use use)
        {
            var path = PathOf(name);
            JsonColdStoreFileGuard.ThrowIfReparsePoint(path, LinkedName);
            const FileShare all = FileShare.ReadWrite | FileShare.Delete;
            return use switch
            {
                Use.CreateNew => File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                // The writer lock: nobody else may write it, and its holder deletes it while it is still open.
                Use.Exclusive => File.OpenHandle(
                    path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete),
                Use.Append => File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read),
                _ => File.OpenHandle(path, FileMode.Open, FileAccess.Read, all),
            };
        }

        internal override bool IsLink(string name) => JsonColdStoreFileSystem.IsReparsePoint(PathOf(name));

        internal override bool Exists(string name) => JsonColdStoreFileSystem.PathExists(PathOf(name));

        internal override bool Rename(string name, Folder target, string targetName, bool overwrite)
        {
            var from = PathOf(name);
            if (JsonColdStoreFileSystem.DirectoryExists(from))
                Directory.Move(from, target.PathOf(targetName));
            else
                File.Move(from, target.PathOf(targetName), overwrite);

            return true;
        }

        internal override bool Delete(string name, bool isFolder)
        {
            var path = PathOf(name);
            if (!JsonColdStoreFileSystem.PathExists(path))
                return false;

            if (isFolder)
                Directory.Delete(path, recursive: false);
            else
                File.Delete(path);

            return true;
        }

        public override void Dispose()
        {
        }
    }
}
