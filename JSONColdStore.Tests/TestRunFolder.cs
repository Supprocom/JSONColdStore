using System.Runtime.CompilerServices;

namespace JSONColdStore.Tests;

// One temporary folder for the whole test run: Path.GetTempPath and CreateTempSubdirectory land in it, also in
// processes the tests start, and it is deleted when the run ends. Tests don't have to delete their own folders.
internal static class TestRunFolder
{
    [ModuleInitializer]
    internal static void Create()
    {
        // A short name: paths on Windows are limited.
        var folder = Path.Combine(Path.GetTempPath(), "jsoncoldstore-run-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        foreach (var variable in OperatingSystem.IsWindows() ? new[] { "TMP", "TEMP" } : ["TMPDIR"])
            Environment.SetEnvironmentVariable(variable, folder);

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(folder);
    }

    private static void Delete(string folder)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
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
