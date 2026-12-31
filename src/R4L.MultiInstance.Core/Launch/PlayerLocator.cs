using System.Runtime.InteropServices;

namespace R4L.MultiInstance.Core.Launch;

/// <summary>A Roblox client executable to start. LeadingArguments are a protocol handler's own arguments (bootstrappers).</summary>
public sealed record RobloxInstall(string ExecutablePath, IReadOnlyList<string> LeadingArguments, string? Version)
{
    public bool IsBootstrapper => !PlayerLocator.IsPlayer(ExecutablePath);
}

/// <summary>A parsed roblox-player protocol handler command line, e.g. "C:\...\RobloxPlayerBeta.exe" %1.</summary>
public sealed record HandlerCommand(string ExecutablePath, string Arguments);

/// <summary>
/// Finds the Roblox client to start, following the same order as RoALT: a third-party protocol handler
/// (Bloxstrap, Fishstrap, ...), then Roblox's own registered client, then the newest player in a Versions
/// folder. Microsoft Store builds live under WindowsApps and are skipped because they can't be started
/// with a launch URI.
/// </summary>
public static class PlayerLocator
{
    public const string PlayerExeName = "RobloxPlayerBeta.exe";

    private const uint RrfRtRegSz = 0x00000002;

    private static readonly IntPtr Hkcr = new(unchecked((int)0x80000000));
    private static readonly IntPtr Hkcu = new(unchecked((int)0x80000001));
    private static readonly IntPtr Hklm = new(unchecked((int)0x80000002));

    private static readonly (IntPtr Root, string Key)[] EnvironmentKeys =
    {
        (Hkcu, @"Software\ROBLOX Corporation\Environments\roblox-player"),
        (Hklm, @"SOFTWARE\ROBLOX Corporation\Environments\roblox-player"),
        (Hklm, @"SOFTWARE\WOW6432Node\ROBLOX Corporation\Environments\roblox-player"),
    };

    private static readonly (IntPtr Root, string Key)[] HandlerKeys =
    {
        (Hkcu, @"Software\Classes\roblox-player\shell\open\command"),
        (Hkcr, @"roblox-player\shell\open\command"),
    };

    private static readonly string[] BootstrapperFolders = { "Bloxstrap", "Fishstrap", "Froststrap", "Voidstrap" };
    private static readonly string[] RobloxLaunchers = { "RobloxPlayerLauncher.exe", "RobloxPlayerInstaller.exe" };

    public static RobloxInstall? Locate()
    {
        try
        {
            return LocateCore();
        }
        catch
        {
            // A malformed registry value or an unreadable folder just means this search found nothing.
            return null;
        }
    }

    private static RobloxInstall? LocateCore()
    {
        List<HandlerCommand> commands = ReadHandlerCommands();
        var handlers = new List<(string Resolved, HandlerCommand Command)>();
        foreach (HandlerCommand command in commands)
        {
            string resolved = ResolveHandler(command);
            if (!IsRoalt(resolved))
            {
                handlers.Add((resolved, command));
            }
        }

        var clientExeValues = new List<string>();
        var versionValues = new List<string>();
        foreach ((IntPtr root, string key) in EnvironmentKeys)
        {
            string? clientExe = Unquote(ReadRegistryString(root, key, "clientExe"));
            if (clientExe is not null)
            {
                clientExeValues.Add(clientExe);
            }

            string? version = ReadRegistryString(root, key, "version")?.Trim();
            if (!string.IsNullOrWhiteSpace(version))
            {
                versionValues.Add(version);
            }
        }

        // 1. A third-party handler such as Bloxstrap: start it the way Windows would, with its own arguments.
        foreach ((string resolved, _) in handlers)
        {
            if (!IsRoblox(resolved) && IsUsableFile(resolved))
            {
                return CreateInstall(resolved, commands);
            }
        }

        // 2. Roblox's registered client, but only a real player outside a bootstrapper folder.
        foreach (string value in clientExeValues)
        {
            if (IsPlayer(value) && !IsExcludedPath(value) && !IsBootstrapperFolder(value) && !IsRoalt(value) && IsUsableFile(value))
            {
                return CreateInstall(value, commands);
            }
        }

        // 3. Newest player Roblox installed itself.
        string? newestOfficial = PickNewest(PlayersIn(VersionDirs(includeBootstrappers: false)), excludeBootstrapperFolders: true);
        if (newestOfficial is not null)
        {
            return CreateInstall(newestOfficial, commands);
        }

        // 4. Any registered clientExe, including a bootstrapper's own copy.
        foreach (string value in clientExeValues)
        {
            if (IsUsableFile(value) && !IsExcludedPath(value) && !IsRoalt(value))
            {
                return CreateInstall(value, commands);
            }
        }

        // 5. The roblox-player handler itself (Roblox's own RobloxPlayerBeta.exe).
        foreach ((string resolved, _) in handlers)
        {
            if (IsRoblox(resolved) && IsUsableFile(resolved) && !IsExcludedPath(resolved))
            {
                return CreateInstall(resolved, commands);
            }
        }

        // 6. The registered version name inside any Versions folder.
        List<string> allVersionDirs = VersionDirs(includeBootstrappers: true);
        foreach (string version in versionValues)
        {
            foreach (string dir in allVersionDirs)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(dir, version, PlayerExeName);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (IsUsableFile(candidate) && !IsExcludedPath(candidate))
                {
                    return new RobloxInstall(candidate, Array.Empty<string>(), VersionFromPath(candidate) ?? version);
                }
            }
        }

        // 7. Newest player in any Versions folder, bootstrappers included.
        string? newest = PickNewest(PlayersIn(allVersionDirs), excludeBootstrapperFolders: false);
        return newest is null ? null : CreateInstall(newest, commands);
    }

    private static RobloxInstall CreateInstall(string executablePath, IReadOnlyList<HandlerCommand> commands)
    {
        IReadOnlyList<string> leading = Array.Empty<string>();
        if (!IsPlayer(executablePath))
        {
            foreach (HandlerCommand command in commands)
            {
                if (string.Equals(command.ExecutablePath.Trim(), executablePath.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    leading = LeadingArgumentsBeforeLink(command.Arguments);
                    break;
                }
            }
        }

        return new RobloxInstall(executablePath, leading, VersionFromPath(executablePath));
    }

    private static List<HandlerCommand> ReadHandlerCommands()
    {
        var commands = new List<HandlerCommand>();
        foreach ((IntPtr root, string key) in HandlerKeys)
        {
            HandlerCommand? command = ParseHandlerCommand(ReadRegistryString(root, key, null));
            if (command is not null)
            {
                commands.Add(command);
            }
        }

        return commands;
    }

    private static List<string> VersionDirs(bool includeBootstrappers)
    {
        var dirs = new List<string>();
        foreach (string variable in new[] { "LOCALAPPDATA", "ProgramFiles(x86)", "ProgramFiles" })
        {
            string? value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                dirs.Add(Path.Combine(value, "Roblox", "Versions"));
            }
        }

        if (includeBootstrappers)
        {
            string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                foreach (string folder in BootstrapperFolders)
                {
                    dirs.Add(Path.Combine(localAppData, folder, "Versions"));
                }
            }
        }

        return dirs;
    }

    private static IEnumerable<(string Path, DateTime LastWriteUtc)> PlayersIn(IEnumerable<string> versionDirs)
    {
        var players = new List<(string Path, DateTime LastWriteUtc)>();
        foreach (string versionDir in versionDirs)
        {
            try
            {
                if (!Directory.Exists(versionDir))
                {
                    continue;
                }

                foreach (string subDirectory in Directory.EnumerateDirectories(versionDir))
                {
                    string exe = Path.Combine(subDirectory, PlayerExeName);
                    try
                    {
                        if (File.Exists(exe))
                        {
                            players.Add((exe, File.GetLastWriteTimeUtc(exe)));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return players;
    }

    /// <summary>Returns the path of the newest candidate by last-write time, or null when none is usable.</summary>
    public static string? PickNewest(IEnumerable<(string Path, DateTime LastWriteUtc)> candidates, bool excludeBootstrapperFolders = false)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        string? best = null;
        DateTime bestTime = DateTime.MinValue;
        foreach ((string path, DateTime lastWriteUtc) in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || IsExcludedPath(path))
            {
                continue;
            }

            if (excludeBootstrapperFolders && IsBootstrapperFolder(path))
            {
                continue;
            }

            if (best is null || lastWriteUtc > bestTime)
            {
                best = path;
                bestTime = lastWriteUtc;
            }
        }

        return best;
    }

    /// <summary>Parses a handler command line into the executable and its trailing arguments.</summary>
    public static HandlerCommand? ParseHandlerCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        string text = command.Trim();
        string exe;
        string rest;

        if (text[0] == '"')
        {
            int closing = text.IndexOf('"', 1);
            if (closing < 0)
            {
                return null;
            }

            exe = text.Substring(1, closing - 1);
            rest = text.Substring(closing + 1).Trim();
        }
        else
        {
            int exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex >= 0)
            {
                exe = text.Substring(0, exeIndex + 4);
                rest = text.Substring(exeIndex + 4).Trim();
            }
            else
            {
                int space = IndexOfWhitespace(text);
                if (space < 0)
                {
                    exe = text;
                    rest = "";
                }
                else
                {
                    exe = text.Substring(0, space);
                    rest = text.Substring(space + 1).Trim();
                }
            }
        }

        exe = exe.Trim();
        return exe.Length == 0 ? null : new HandlerCommand(exe, rest);
    }

    /// <summary>The handler's own arguments that come before the "%1" placeholder.</summary>
    public static IReadOnlyList<string> LeadingArgumentsBeforeLink(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return Array.Empty<string>();
        }

        string[] words = arguments.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        int link = Array.FindIndex(words, word => word.Contains("%1", StringComparison.Ordinal));
        if (link <= 0)
        {
            return Array.Empty<string>();
        }

        var leading = new string[link];
        Array.Copy(words, leading, link);
        return leading;
    }

    /// <summary>
    /// Roblox's own handler can point at RobloxPlayerLauncher.exe next to the real player; prefer the player.
    /// Third-party handlers are returned unchanged.
    /// </summary>
    public static string ResolveHandler(HandlerCommand handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        string exe = handler.ExecutablePath;
        if (IsRobloxLauncher(exe))
        {
            string? directory = null;
            try
            {
                directory = Path.GetDirectoryName(exe);
            }
            catch (ArgumentException)
            {
            }

            if (!string.IsNullOrEmpty(directory))
            {
                string player = Path.Combine(directory, PlayerExeName);
                if (IsUsableFile(player))
                {
                    return player;
                }
            }
        }

        return exe == null ? "" : exe.Trim();
    }

    /// <summary>Trims whitespace and surrounding quotes from a registry path. Returns null when empty.</summary>
    public static string? Unquote(string? value)
    {
        if (value is null)
        {
            return null;
        }

        string trimmed = value.Trim().Trim('"').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>Extracts "version-..." from a path like ...\Versions\version-abc\RobloxPlayerBeta.exe.</summary>
    public static string? VersionFromPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        string[] parts = executablePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 2 < parts.Length; i++)
        {
            if (parts[i].Equals("Versions", StringComparison.OrdinalIgnoreCase))
            {
                string version = parts[i + 1];
                if (version.Length > 0 && !version.Equals("Versions", StringComparison.OrdinalIgnoreCase))
                {
                    return version;
                }
            }
        }

        return null;
    }

    /// <summary>True for Microsoft Store installs, which can't be started with a roblox-player launch URI.</summary>
    public static bool IsExcludedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (string part in path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsBootstrapperFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (string part in path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string folder in BootstrapperFolders)
            {
                if (part.Equals(folder, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsPlayer(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && FileNameOf(path).Equals(PlayerExeName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRobloxLauncher(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string name = FileNameOf(path);
        foreach (string launcher in RobloxLaunchers)
        {
            if (name.Equals(launcher, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsRoblox(string? path) => IsPlayer(path) || IsRobloxLauncher(path);

    public static bool IsRoalt(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && FileNameOf(path).Equals("roalt.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static string FileNameOf(string path)
    {
        int index = path.LastIndexOfAny(new[] { '\\', '/' });
        return index >= 0 ? path.Substring(index + 1) : path;
    }

    private static int IndexOfWhitespace(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsUsableFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? ReadRegistryString(IntPtr root, string subKey, string? valueName)
    {
        try
        {
            uint size = 0;
            int status = RegGetValueW(root, subKey, valueName, RrfRtRegSz, out _, IntPtr.Zero, ref size);
            if (status != 0 || size == 0 || size > 64 * 1024)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size + 2);
            try
            {
                uint capacity = size;
                status = RegGetValueW(root, subKey, valueName, RrfRtRegSz, out _, buffer, ref capacity);
                if (status != 0)
                {
                    return null;
                }

                int chars = (int)Math.Min(capacity, size) / 2;
                string text = Marshal.PtrToStringUni(buffer, chars).TrimEnd('\0');
                return text.Length == 0 ? null : text;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValueW(
        IntPtr hkey,
        string lpSubKey,
        string? lpValue,
        uint dwFlags,
        out uint pdwType,
        IntPtr pvData,
        ref uint pcbData);
}
