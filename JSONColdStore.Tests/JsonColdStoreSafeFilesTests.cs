using System.Diagnostics;
using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

// Files and folders in the store are opened without following links, also when one is put in the way after the
// folder was opened.
public sealed class JsonColdStoreSafeFilesTests
{
    public enum Part
    {
        File,
        Folder,
        FolderAbove,
    }

    public enum Step
    {
        Read,
        CreateNew,
        Append,
        OpenExclusive,
        SetTime,
        MoveFrom,
        MoveTo,
        DeleteFile,
        DeleteFolder,
        CreateFolder,
    }

    public static TheoryData<Step, Part> EveryStepAndPart()
    {
        var data = new TheoryData<Step, Part>();
        foreach (var step in Enum.GetValues<Step>())
        {
            foreach (var part in Enum.GetValues<Part>())
                data.Add(step, part);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryStepAndPart))]
    public void ALinkPutInTheWayBeforehandIsRefused(Step step, Part part)
    {
        // These steps don't name the file.
        if (part == Part.File && step is (Step.DeleteFolder or Step.CreateFolder))
            return;

        var place = new Place();
        place.Exchange(part);

        var refused = Record.Exception(() => Do(step, part, place));

        // A new file is never made under a name that is taken, whatever has it.
        if (step == Step.CreateNew && part == Part.File)
            Assert.IsAssignableFrom<IOException>(refused);
        else
            Assert.IsType<JsonColdStoreUnsafePathException>(refused);
        place.AssertOutsideIsUntouched();
    }

    [Theory]
    [MemberData(nameof(EveryStepAndPart))]
    public void ALinkPutInTheWayAfterTheFolderWasOpenedLeadsNowhere(Step step, Part part)
    {
        var place = new Place();
        var exchanged = false;
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = _ =>
        {
            if (exchanged)
                return;

            exchanged = true;
            place.Exchange(part);
        };
        try
        {
            Do(step, part, place);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = null;
        }

        Assert.True(exchanged);
        place.AssertOutsideIsUntouched();
    }

    [Fact]
    public void AFileExchangedForALinkIsNotRead()
    {
        var place = new Place();
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = _ => place.Exchange(Part.File);
        try
        {
            Assert.Throws<JsonColdStoreUnsafePathException>(
                () => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
        }
        finally
        {
            JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = null;
        }
    }

    [Theory]
    [InlineData(Part.Folder)]
    [InlineData(Part.FolderAbove)]
    public void AFolderExchangedForALinkStaysTheOpenedOne(Part part)
    {
        // Windows doesn't rename a folder in which something is open.
        if (OperatingSystem.IsWindows())
            return;

        var place = new Place();
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = _ => place.Exchange(part);
        try
        {
            Assert.Equal("inside"u8.ToArray(), JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
        }
        finally
        {
            JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = null;
        }
    }

    [Fact]
    public void AStoreFolderThatIsALinkIsRefused()
    {
        var place = new Place();
        var link = Path.Combine(place.Parent, "link");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(link, place.Outside, "a linked store folder");

        foreach (var root in new[] { link, link + Path.DirectorySeparatorChar })
        {
            var refused = Assert.Throws<JsonColdStoreUnsafePathException>(
                () => JsonColdStoreSafeFiles.ReadAllBytes(root, Path.Combine(link, "file.txt")));
            Assert.Contains("database directory cannot be a reparse point", refused.Message, StringComparison.Ordinal);
        }

        place.AssertOutsideIsUntouched();
    }

    [Fact]
    public void AFolderWithAllItHoldsIsDeletedAndWhatItsLinksLeadToStays()
    {
        var place = new Place();
        var top = Path.Combine(place.Root, "top");
        JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
            Path.Combine(top, "inner", "linked"), place.Outside, "a link in a deleted folder");
        Directory.CreateDirectory(Path.Combine(top, "empty"));
        File.WriteAllText(Path.Combine(top, "inner", ".hidden"), "x");

        JsonColdStoreSafeFiles.DeleteFolder(place.Root, top, recursive: true);

        Assert.False(Directory.Exists(top));
        place.AssertOutsideIsUntouched();
    }

    [Fact]
    public void AFolderInsideADeletedOneExchangedForALinkIsNotEmptiedOutside()
    {
        var place = new Place();
        var inner = Path.GetDirectoryName(place.File)!;
        var exchanged = false;
        JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = path =>
        {
            if (exchanged || path != inner)
                return;

            exchanged = true;
            place.Exchange(Part.Folder);
        };
        try
        {
            JsonColdStoreSafeFiles.DeleteFolder(place.Root, Path.Combine(place.Root, "top"), recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            JsonColdStoreSafeFiles.BetweenFolderAndFileForTests.Value = null;
        }

        Assert.True(exchanged);
        place.AssertOutsideIsUntouched();
    }

    [Fact]
    public void TheStoreFolderItselfIsDeletedOnlyWhenEmptyOrRecursively()
    {
        var place = new Place();

        Assert.ThrowsAny<IOException>(() => JsonColdStoreSafeFiles.DeleteFolder(place.Root, place.Root, recursive: false));
        Assert.True(File.Exists(place.File));

        JsonColdStoreSafeFiles.DeleteFolder(place.Root, place.Root, recursive: true);
        Assert.False(Directory.Exists(place.Root));

        Directory.CreateDirectory(place.Root);
        JsonColdStoreSafeFiles.DeleteFolder(place.Root, place.Root, recursive: false);
        Assert.False(Directory.Exists(place.Root));
    }

    [Fact]
    public async Task ANamedPipeDoesNotBlock()
    {
        if (OperatingSystem.IsWindows())
            return;

        var place = new Place();
        var pipe = Path.Combine(place.Root, "pipe");
        using (var process = Process.Start("mkfifo", [pipe]))
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var read = Task.Run(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, pipe));
        await Assert.ThrowsAsync<JsonColdStoreUnsafePathException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        var append = Task.Run(() => JsonColdStoreSafeFiles.OpenOrCreate(place.Root, pipe, exclusive: false).Dispose());
        var refused = await Record.ExceptionAsync(() => append.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(refused is IOException or UnauthorizedAccessException, refused?.ToString() ?? "nothing was thrown");
        Assert.True(JsonColdStoreSafeFiles.DeleteFile(place.Root, pipe));
    }

    [Fact]
    public void WhatIsMissingGivesTheSameExceptionsAsAPath()
    {
        var place = new Place();
        var noFile = Path.Combine(place.Root, "top", "none.txt");
        var noFolder = Path.Combine(place.Root, "none", "file.txt");
        var throughAFile = Path.Combine(place.File, "file.txt");
        var top = Path.Combine(place.Root, "top");

        Assert.Throws<FileNotFoundException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, noFile));
        Assert.Throws<DirectoryNotFoundException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, noFolder));
        Assert.Throws<DirectoryNotFoundException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, throughAFile));
        Assert.Throws<UnauthorizedAccessException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, top));
        Assert.Throws<DirectoryNotFoundException>(
            () => JsonColdStoreSafeFiles.ReadAllBytes(noFolder, Path.Combine(noFolder, "file.txt")));
        Assert.Throws<DirectoryNotFoundException>(() => JsonColdStoreSafeFiles.CreateNew(place.Root, noFolder));
        Assert.Throws<FileNotFoundException>(
            () => JsonColdStoreSafeFiles.Move(place.Root, noFile, noFile + "2", overwrite: true));
        Assert.Throws<DirectoryNotFoundException>(
            () => JsonColdStoreSafeFiles.Move(place.Root, place.File, noFolder, overwrite: true));
        Assert.Throws<DirectoryNotFoundException>(
            () => JsonColdStoreSafeFiles.DeleteFolder(place.Root, Path.Combine(place.Root, "none"), recursive: true));
        Assert.False(JsonColdStoreSafeFiles.DeleteFile(place.Root, noFile));
        Assert.False(JsonColdStoreSafeFiles.DeleteFile(place.Root, noFolder));
        Assert.Throws<UnauthorizedAccessException>(() => JsonColdStoreSafeFiles.DeleteFile(place.Root, top));
        Assert.Equal(File.GetLastWriteTimeUtc(noFile), JsonColdStoreSafeFiles.GetLastWriteTimeUtc(place.Root, noFile));
        Assert.Equal(File.GetLastWriteTimeUtc(noFolder), JsonColdStoreSafeFiles.GetLastWriteTimeUtc(place.Root, noFolder));
        Assert.ThrowsAny<IOException>(
            () => JsonColdStoreSafeFiles.CreateNew(place.Root, Path.Combine(place.Root, new string('n', 300))));
    }

    [Fact]
    public void WithoutPermissionTheExceptionIsUnauthorizedAccess()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var place = new Place();
        var folder = Path.GetDirectoryName(place.File)!;
        File.SetUnixFileMode(place.File, UnixFileMode.None);
        var file = Assert.Throws<UnauthorizedAccessException>(
            () => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
        Assert.IsNotType<JsonColdStoreUnsafePathException>(file);

        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
            Assert.Throws<UnauthorizedAccessException>(() => JsonColdStoreSafeFiles.CreateNew(place.Root, place.File + "2"));
            Assert.Throws<UnauthorizedAccessException>(() => JsonColdStoreSafeFiles.DeleteFile(place.Root, place.File));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void NewFilesAndFoldersGetTheUsualPermissions()
    {
        var place = new Place();
        var made = Path.Combine(place.Root, "a", "b");
        JsonColdStoreSafeFiles.CreateFolder(place.Root, made);
        JsonColdStoreSafeFiles.CreateFolder(place.Root, made);
        JsonColdStoreSafeFiles.CreateNew(place.Root, Path.Combine(made, "new")).Dispose();
        JsonColdStoreSafeFiles.OpenOrCreate(place.Root, Path.Combine(made, "log"), exclusive: false).Dispose();
        JsonColdStoreSafeFiles.OpenOrCreate(place.Root, Path.Combine(made, "lock"), exclusive: true).Dispose();
        Assert.True(File.Exists(Path.Combine(made, "new")));
        if (OperatingSystem.IsWindows())
            return;

        var usual = Path.Combine(place.Root, "usual");
        Directory.CreateDirectory(usual);
        File.WriteAllText(Path.Combine(usual, "file"), "");

        Assert.Equal(File.GetUnixFileMode(usual), File.GetUnixFileMode(made));
        Assert.Equal(File.GetUnixFileMode(usual), File.GetUnixFileMode(Path.GetDirectoryName(made)!));
        foreach (var name in new[] { "new", "log", "lock" })
            Assert.Equal(File.GetUnixFileMode(Path.Combine(usual, "file")), File.GetUnixFileMode(Path.Combine(made, name)));
    }

    [Fact]
    public void AnExclusiveFileExcludesAStreamOfDotNetAndTheOtherWayRound()
    {
        var place = new Place();
        using (JsonColdStoreSafeFiles.OpenOrCreate(place.Root, place.File, exclusive: true))
        {
            Assert.ThrowsAny<IOException>(() => OpenByPath(place.File));
            Assert.ThrowsAny<IOException>(
                () => JsonColdStoreSafeFiles.OpenOrCreate(place.Root, place.File, exclusive: true));
        }

        using (OpenByPath(place.File))
        {
            Assert.ThrowsAny<IOException>(
                () => JsonColdStoreSafeFiles.OpenOrCreate(place.Root, place.File, exclusive: true));
            Assert.ThrowsAny<IOException>(() => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
        }

        JsonColdStoreSafeFiles.OpenOrCreate(place.Root, place.File, exclusive: true).Dispose();

        static FileStream OpenByPath(string path) =>
            new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void AFileIsReplacedAndDeletedWhileItIsRead()
    {
        var place = new Place();
        var other = Path.Combine(place.Root, "other.txt");
        File.WriteAllText(other, "new");
        using var reading = JsonColdStoreSafeFiles.OpenRead(place.Root, place.File);

        JsonColdStoreSafeFiles.Move(place.Root, other, place.File, overwrite: true);
        Assert.Equal("new"u8.ToArray(), JsonColdStoreSafeFiles.ReadAllBytes(place.Root, place.File));
        Assert.True(JsonColdStoreSafeFiles.DeleteFile(place.Root, place.File));

        using var text = new StreamReader(reading);
        Assert.Equal("inside", text.ReadToEnd());
    }

    [Fact]
    public async Task WritingAppendingMovingAndTimes()
    {
        var place = new Place();
        var file = Path.Combine(place.Root, "new.txt");
        await using (var stream = JsonColdStoreSafeFiles.CreateNew(place.Root, file))
        {
            await stream.WriteAsync("one"u8.ToArray());
            stream.Flush(flushToDisk: true);
        }

        Assert.ThrowsAny<IOException>(() => JsonColdStoreSafeFiles.CreateNew(place.Root, file));
        for (var i = 0; i < 2; i++)
        {
            await using var stream = JsonColdStoreSafeFiles.OpenOrCreate(place.Root, file, exclusive: false);
            await stream.WriteAsync("+"u8.ToArray());
        }

        Assert.Equal("one++"u8.ToArray(), await JsonColdStoreSafeFiles.ReadAllBytesAsync(place.Root, file));

        var time = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        JsonColdStoreSafeFiles.SetLastWriteTimeUtc(place.Root, file, time);
        Assert.Equal(time, JsonColdStoreSafeFiles.GetLastWriteTimeUtc(place.Root, file));
        Assert.Equal(time, File.GetLastWriteTimeUtc(file));

        Assert.ThrowsAny<IOException>(() => JsonColdStoreSafeFiles.Move(place.Root, file, place.File, overwrite: false));
        Assert.Equal("inside", File.ReadAllText(place.File));
        JsonColdStoreSafeFiles.Move(place.Root, file, place.File, overwrite: true);
        Assert.Equal("one++", File.ReadAllText(place.File));
        Assert.False(File.Exists(file));

        var inner = Path.GetDirectoryName(place.File)!;
        JsonColdStoreSafeFiles.Move(place.Root, inner, Path.Combine(place.Root, "moved"), overwrite: false);
        Assert.False(Directory.Exists(inner));
        Assert.True(File.Exists(Path.Combine(place.Root, "moved", "file.txt")));
    }

    [Fact]
    public void AFileMovesToAnotherFileSystemMountedElsewhere()
    {
        // A store's folder with another file system mounted in it can't be made here; the common folder of two is one.
        const string memory = "/dev/shm";
        if (!OperatingSystem.IsLinux() || !Directory.Exists(memory))
            return;

        var place = new Place();
        var kept = Path.Combine(memory, "jsoncoldstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var time = File.GetLastWriteTimeUtc(place.File);
            JsonColdStoreSafeFiles.Move("/", place.File, kept, overwrite: false);

            Assert.Equal("inside", File.ReadAllText(kept));
            Assert.Equal(time, File.GetLastWriteTimeUtc(kept));
            Assert.False(File.Exists(place.File));
        }
        finally
        {
            File.Delete(kept);
        }
    }

    [Fact]
    public void APathOutsideTheStoreFolderIsRefused()
    {
        var place = new Place();

        Assert.Throws<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreSafeFiles.ReadAllBytes(place.Root, Path.Combine(place.Outside, "file.txt")));
        Assert.Throws<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreSafeFiles.DeleteFile(place.Root, Path.Combine(place.Root, "..", "outside", "file.txt")));
        Assert.Throws<JsonColdStoreUnsafePathException>(
            () => JsonColdStoreSafeFiles.DeleteFolder(place.Root, place.Root + "2", recursive: true));
        place.AssertOutsideIsUntouched();
    }

    private static void Do(Step step, Part part, Place place)
    {
        var root = place.Root;
        var file = place.File;
        switch (step)
        {
            case Step.Read:
                Assert.Equal("inside"u8.ToArray(), JsonColdStoreSafeFiles.ReadAllBytes(root, file));
                break;
            case Step.CreateNew:
                using (var stream = JsonColdStoreSafeFiles.CreateNew(root, part == Part.File ? file : file + ".new"))
                    stream.Write("changed"u8);
                break;
            case Step.Append:
                using (var stream = JsonColdStoreSafeFiles.OpenOrCreate(root, file, exclusive: false))
                    stream.Write("changed"u8);
                break;
            case Step.OpenExclusive:
                using (var stream = JsonColdStoreSafeFiles.OpenOrCreate(root, file, exclusive: true))
                    stream.SetLength(0);
                break;
            case Step.SetTime:
                JsonColdStoreSafeFiles.SetLastWriteTimeUtc(root, file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                break;
            case Step.MoveFrom:
                JsonColdStoreSafeFiles.Move(root, file, Path.Combine(root, "taken.txt"), overwrite: true);
                break;
            case Step.MoveTo:
                var made = Path.Combine(root, "made.txt");
                File.WriteAllText(made, "changed");
                JsonColdStoreSafeFiles.Move(root, made, file, overwrite: true);
                break;
            case Step.DeleteFile:
                JsonColdStoreSafeFiles.DeleteFile(root, file);
                break;
            case Step.DeleteFolder:
                JsonColdStoreSafeFiles.DeleteFolder(root, Path.GetDirectoryName(file)!, recursive: true);
                break;
            case Step.CreateFolder:
                JsonColdStoreSafeFiles.CreateFolder(root, Path.Combine(Path.GetDirectoryName(file)!, "made"));
                break;
        }
    }

    /// <summary>A store's folder with top/inner/file.txt in it, and beside it a folder that nothing may touch.</summary>
    private sealed class Place
    {
        private readonly string[] _outside;

        internal Place()
        {
            Parent = Path.Combine(Path.GetTempPath(), "jsoncoldstore-safe-files-tests", Guid.NewGuid().ToString("N"));
            Root = Path.Combine(Parent, "store");
            Outside = Path.Combine(Parent, "outside");
            File = Path.Combine(Root, "top", "inner", "file.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, "inside");

            // The same names as in the store, wherever a link into it is put.
            Directory.CreateDirectory(Path.Combine(Outside, "inner"));
            System.IO.File.WriteAllText(Path.Combine(Outside, "file.txt"), "outside");
            System.IO.File.WriteAllText(Path.Combine(Outside, "inner", "file.txt"), "outside");
            _outside = Look();
        }

        internal string Parent { get; }

        internal string Root { get; }

        internal string Outside { get; }

        internal string File { get; }

        /// <summary>Moves a part of the file's path away and puts a link to the outside under its name.</summary>
        internal void Exchange(Part part)
        {
            var inner = Path.GetDirectoryName(File)!;
            var top = Path.GetDirectoryName(inner)!;
            var away = Path.Combine(Root, "away");
            switch (part)
            {
                case Part.File:
                    System.IO.File.Move(File, away);
                    JsonColdStoreReparsePointTestHelper.CreateRequiredFileLink(
                        File, Path.Combine(Outside, "file.txt"), "a file exchanged for a link");
                    break;
                case Part.Folder:
                    Directory.Move(inner, away);
                    JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                        inner, Outside, "a folder exchanged for a link");
                    break;
                default:
                    Directory.Move(top, away);
                    JsonColdStoreReparsePointTestHelper.CreateRequiredDirectoryLink(
                        top, Outside, "a folder above exchanged for a link");
                    break;
            }
        }

        internal void AssertOutsideIsUntouched() => Assert.Equal(_outside, Look());

        // Names, contents and times of all that is outside.
        private string[] Look() =>
        [
            .. Directory.EnumerateFileSystemEntries(Outside, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .Select(path => path + "|" + (Directory.Exists(path)
                    ? "folder"
                    : System.IO.File.ReadAllText(path) + "|" + System.IO.File.GetLastWriteTimeUtc(path).Ticks)),
        ];
    }
}
