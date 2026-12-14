using System.Runtime.InteropServices;

// The server runs as whichever user and group the container is started with (Compose: PUID and PGID).
// It writes only to the data directory and reads the media root.
static class Permissions
{
    [DllImport("libc", EntryPoint = "getuid")] static extern uint GetUid();
    [DllImport("libc", EntryPoint = "getgid")] static extern uint GetGid();
    public static uint? Uid => OperatingSystem.IsWindows() ? null : GetUid();
    public static uint? Gid => OperatingSystem.IsWindows() ? null : GetGid();
    static string Account => Uid is { } uid ? $"UID {uid}, GID {Gid}" : Environment.UserName;

    public static bool Writable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, Guid.NewGuid() + ".check");
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool Readable(string directory)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Why the server cannot start with this data directory, or null.
    public static string? DataProblem(string directory) => Writable(directory) ? null :
        $"Cannot write to {directory}. The server runs as {Account}. Set PUID and PGID to the owner of the data folder, " +
        "or make the folder writable for this user. Docker creates a missing host folder as root: create it before the first start.";

    public static string? MediaProblem(string directory) => Readable(directory) ? null :
        $"Cannot read the media folder {directory}. The server runs as {Account}. Set PUID and PGID to a user and group that can read your videos.";
}
