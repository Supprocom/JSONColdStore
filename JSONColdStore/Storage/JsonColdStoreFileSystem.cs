namespace JSONColdStore.Storage;

/// <summary>
/// Looking at a path. <see cref="File.Exists(string)"/> and <see cref="Directory.Exists(string)"/> answer "no" when the
/// path can't be looked at (no permission, disk error), and a link check that answers "link" on any error skips what it
/// can't see. Both turn "I can't look" into "it isn't there" or "skip it", and a write after that loses data.
/// Here "not found" is the only way to get false; every other failure is an <see cref="IOException"/> that names the path
/// and the reason. Each call is one <see cref="File.GetAttributes(string)"/>, the same single look as File.Exists.
/// </summary>
internal static class JsonColdStoreFileSystem
{
    /// <summary>Whether a file is there. A folder of that name is not a file.</summary>
    internal static bool FileExists(string path)
    {
        var attributes = TryGetAttributes(path);
        return attributes is not null && (attributes.Value & FileAttributes.Directory) == 0;
    }

    /// <summary>Whether a folder is there. A file of that name is not a folder.</summary>
    internal static bool DirectoryExists(string path)
    {
        var attributes = TryGetAttributes(path);
        return attributes is not null && (attributes.Value & FileAttributes.Directory) != 0;
    }

    /// <summary>Whether a file or folder is there.</summary>
    internal static bool PathExists(string path) => TryGetAttributes(path) is not null;

    /// <summary>Whether the path is a link. A path that isn't there is no link; one that can't be looked at is an error.</summary>
    internal static bool IsReparsePoint(string path)
    {
        var attributes = TryGetAttributes(path);
        return attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>
    /// The old answer, for the places that only report what they could not see (diagnostics) or clean up:
    /// any error counts as "link, skip it".
    /// </summary>
    internal static bool IsReparsePointOrUnreadable(string path)
    {
        try
        {
            return IsReparsePoint(path);
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether the error says that no file can have the name: too long, which Windows reports for one of its parts as an
    /// invalid name (ERROR_INVALID_NAME).
    /// </summary>
    internal static bool NoFileCanHaveTheName(IOException exception) =>
        exception is PathTooLongException || exception.HResult == unchecked((int)0x8007007B);

    /// <summary>The attributes, or null when the path isn't there. Any other failure is an <see cref="IOException"/> naming the path.</summary>
    internal static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is PathTooLongException or ArgumentException or NotSupportedException)
        {
            // What File.Exists answers false for: a name that is too long or has characters a path can't have is not there.
            return null;
        }
        catch (IOException exception) when (NoFileCanHaveTheName(exception))
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"JSONColdStore cannot look at '{path}': {exception.Message}", exception);
        }
    }
}
