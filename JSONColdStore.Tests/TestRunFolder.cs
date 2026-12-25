using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace JSONColdStore.Tests;

// One temporary folder for the whole test run: Path.GetTempPath and CreateTempSubdirectory land in it, also in
// processes the tests start, and it is deleted when the run ends. Tests don't have to delete their own folders.
// On Linux it is in memory when there is room: the stores of the tests are small, and a busy disk makes them wait.
internal static class TestRunFolder
{
    private const string Prefix = "jsoncoldstore-run-";
    private const string InMemory = "/dev/shm";
    private const long RoomInMemory = 2L * 1024 * 1024 * 1024;

    private static Lazy<string> _onDisk = null!;

    [ModuleInitializer]
    internal static void Create()
    {
        var temporary = Path.GetTempPath();
        var folder = (OperatingSystem.IsLinux() ? CreateInMemory() : null) ?? CreateIn(temporary);
        _onDisk = new(() => folder.StartsWith(InMemory, StringComparison.Ordinal) ? CreateIn(temporary) : folder);
        foreach (var variable in OperatingSystem.IsWindows() ? new[] { "TMP", "TEMP" } : ["TMPDIR"])
            Environment.SetEnvironmentVariable(variable, folder);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Delete(folder);
            if (_onDisk.IsValueCreated)
                Delete(_onDisk.Value);
        };
    }

    // The folder of the run in the system's own temporary folder, for a test that is about a real disk.
    internal static string OnDisk => _onDisk.Value;

    private static string? CreateInMemory()
    {
        try
        {
            return Directory.Exists(InMemory) && new DriveInfo(InMemory).AvailableFreeSpace >= RoomInMemory
                ? CreateIn(InMemory)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string CreateIn(string parent)
    {
        DeleteLeftovers(parent);

        // The id of the process tells a later run whether this one still lives. A short name: paths on Windows are limited.
        var folder = Path.Combine(parent, $"{Prefix}{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..4]}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    // The folders of runs that were killed.
    private static void DeleteLeftovers(string parent)
    {
        foreach (var folder in Directory.GetDirectories(parent, Prefix + "*-*"))
        {
            var id = Path.GetFileName(folder)[Prefix.Length..].Split('-')[0];
            if (int.TryParse(id, out var process) && !Lives(process))
                Delete(folder);
        }
    }

    private static bool Lives(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Delete(string folder)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                // Another run that starts now can have deleted the leftovers already.
                if (!Directory.Exists(folder))
                    return;

                if (!OperatingSystem.IsWindows())
                    AllowOwner(new DirectoryInfo(folder));

                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                    Console.Error.WriteLine($"The test run folder '{folder}' is left behind: {exception.Message}");
                else
                    Thread.Sleep(200);
            }
        }
    }

    // A test that was stopped before it gave a mode back must not keep the folder. Links are not followed.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void AllowOwner(DirectoryInfo directory)
    {
        if (directory.LinkTarget is not null)
            return;

        directory.UnixFileMode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        foreach (var inner in directory.EnumerateDirectories())
            AllowOwner(inner);
    }
}
