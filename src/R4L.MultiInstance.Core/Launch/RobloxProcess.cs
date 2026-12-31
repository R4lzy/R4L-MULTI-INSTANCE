using System.ComponentModel;
using System.Diagnostics;

namespace R4L.MultiInstance.Core.Launch;

/// <summary>A started Roblox process. Exists so launch tests can run without a real Roblox client.</summary>
public interface IRobloxProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
}

public interface IRobloxProcessStarter
{
    IRobloxProcess Start(RobloxInstall install, string launchUri);
}

/// <summary>
/// Starts the Roblox executable directly with the launch URI as its argument (no shell, no protocol
/// handler). Bootstrapper handlers get their own arguments before the URI, like a browser would.
/// </summary>
public sealed class RobloxProcessStarter : IRobloxProcessStarter
{
    public IRobloxProcess Start(RobloxInstall install, string launchUri)
    {
        ArgumentNullException.ThrowIfNull(install);
        if (string.IsNullOrWhiteSpace(launchUri))
        {
            throw new ArgumentException("A launch URI is required.", nameof(launchUri));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = install.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(install.ExecutablePath) ?? "",
            UseShellExecute = false,
            CreateNoWindow = false,
        };

        foreach (string argument in install.LeadingArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(launchUri);

        try
        {
            Process? process = Process.Start(startInfo);
            if (process is null)
            {
                throw new RobloxLaunchException(
                    RobloxLaunchErrorKind.PlayerStartFailed,
                    "Roblox didn't start. Try again, or reinstall Roblox from roblox.com.");
            }

            return new RobloxProcess(process);
        }
        catch (RobloxLaunchException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new RobloxLaunchException(
                RobloxLaunchErrorKind.PlayerStartFailed,
                "Couldn't start Roblox: " + ex.Message,
                ex);
        }
    }

    private sealed class RobloxProcess : IRobloxProcess
    {
        private readonly Process _process;
        private readonly int _id;

        public RobloxProcess(Process process)
        {
            _process = process;
            _id = process.Id;
        }

        public int Id => _id;

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default)
            => _process.WaitForExitAsync(cancellationToken);

        public void Dispose()
        {
            try
            {
                _process.Dispose();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
