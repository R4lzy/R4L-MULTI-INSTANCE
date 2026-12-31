namespace R4L.MultiInstance.Core.Launch;

/// <summary>
/// Opt-in helper that holds Roblox's shared login files (RobloxCookies.dat and appStorage.json)
/// open read-only with no sharing while instances launched by this app are starting or alive. That
/// stops Roblox's error 773 when several clients try to save the same cookie file at once.
/// Locks are released as soon as the last launched client exits so a normal Roblox launch works
/// again. Not used by default: holding the files open with FileShare.None makes the Roblox client
/// fail to load its auth token, so each client signs in via its own launch ticket instead.
/// </summary>
public sealed class RobloxSharedFileLock : IDisposable
{
    private readonly List<FileStream> _locks;
    private readonly List<string> _paths;

    private RobloxSharedFileLock(List<FileStream> locks, List<string> paths)
    {
        _locks = locks;
        _paths = paths;
    }

    public IReadOnlyList<string> LockedPaths => _paths;

    public static IReadOnlyList<string> DefaultPaths()
    {
        string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return DefaultPaths(localAppData);
    }

    public static IReadOnlyList<string> DefaultPaths(string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return Array.Empty<string>();
        }

        string directory = Path.Combine(localAppData, "Roblox", "LocalStorage");
        return new[]
        {
            Path.Combine(directory, "RobloxCookies.dat"),
            Path.Combine(directory, "appStorage.json"),
        };
    }

    public static RobloxSharedFileLock Acquire(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var locks = new List<FileStream>();
        var lockedPaths = new List<string>();
        try
        {
            foreach (string rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                string path = Path.GetFullPath(rawPath);
                if (lockedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // OpenOrCreate + read-only maps to OPEN_ALWAYS + GENERIC_READ: creates a missing file and
                // never truncates an existing one. Share mode None is what blocks other opens.
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
                locks.Add(stream);
                lockedPaths.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            foreach (FileStream stream in locks)
            {
                stream.Dispose();
            }

            throw new RobloxLaunchException(
                RobloxLaunchErrorKind.LockUnavailable,
                "Couldn't lock Roblox's shared login data. Close Roblox (including its tray icon), then click Launch again.",
                ex);
        }

        return new RobloxSharedFileLock(locks, lockedPaths);
    }

    public void Dispose()
    {
        foreach (FileStream stream in _locks)
        {
            stream.Dispose();
        }

        _locks.Clear();
        _paths.Clear();
    }
}
