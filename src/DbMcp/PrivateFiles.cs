using System.Runtime.Versioning;

namespace DbMcp;

// Files and directories only the current user can open. On Linux and macOS the configuration directory is
// created with mode 0700 and its files with 0600. On Windows the defaults apply: the user profile, where the
// configuration lives, is already private to its user.
internal static class PrivateFiles
{
    private const UnixFileMode UserReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UserReadWrite | UnixFileMode.UserExecute);
    }

    // Options for a file this process creates (or opens, with OpenOrCreate) and nobody else may open meanwhile.
    public static FileStreamOptions Create(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UserReadWrite;
        return options;
    }

    // True when no one but the owner can read, write or run the file.
    [UnsupportedOSPlatform("windows")]
    public static bool IsPrivate(string path) =>
        (File.GetUnixFileMode(path) & ~(UserReadWrite | UnixFileMode.UserExecute)) == 0;

    // Another process holds the file: ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION on Windows; elsewhere
    // .NET locks with flock, which fails with EWOULDBLOCK (11 on Linux, 35 on macOS), reported as the HResult.
    public static bool IsLockedByAnotherProcess(IOException exception) => OperatingSystem.IsWindows()
        ? (exception.HResult & 0xFFFF) is 32 or 33
        : exception.HResult is 11 or 35;
}
