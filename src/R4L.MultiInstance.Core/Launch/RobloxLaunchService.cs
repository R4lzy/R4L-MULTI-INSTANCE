using R4L.MultiInstance.Core.Roblox;
using R4L.MultiInstance.Core.Services;

namespace R4L.MultiInstance.Core.Launch;

public sealed class RobloxLaunchOptions
{
    /// <summary>Name of the kernel object that keeps Roblox's single-instance event from being created.</summary>
    public string SingletonName { get; init; } = RobloxSingletonLock.DefaultName;

    /// <summary>Optional Roblox login files held open while our instances start or run. Empty by default so the Roblox client can open and update its own login files; the client signs in via each launch's ticket.</summary>
    public IReadOnlyList<string> SharedFilePaths { get; init; } = Array.Empty<string>();

    public Func<RobloxInstall?> FindInstall { get; init; } = static () => PlayerLocator.Locate();

    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
}

public sealed record RobloxLaunchResult(
    StoredAccount Account,
    int ProcessId,
    string ExecutablePath,
    string? Version,
    DateTimeOffset StartedAtUtc);

public sealed record RunningRobloxInstance(
    string AccountId,
    string Username,
    int ProcessId,
    string ExecutablePath,
    string? Version,
    DateTimeOffset StartedAtUtc);

public sealed class RobloxInstanceExitedEventArgs : EventArgs
{
    public RobloxInstanceExitedEventArgs(string accountId, string username, int processId)
    {
        AccountId = accountId;
        Username = username;
        ProcessId = processId;
    }

    public string AccountId { get; }
    public string Username { get; }
    public int ProcessId { get; }
}

/// <summary>
/// Launches Roblox as a saved account. Holds the single-instance bypass for the lifetime of the
/// service, fetches a one-time login ticket, and starts the player directly with a roblox-player:
/// URI. The URI and ticket are secrets and are never logged or persisted.
/// Roblox's own login files are left alone by default so each client can load and update its
/// login state; a client signs in as the account bound to its launch ticket.
/// </summary>
public sealed class RobloxLaunchService : IDisposable
{
    private readonly AccountService _accounts;
    private readonly IRobloxApi _api;
    private readonly RobloxLaunchOptions _options;
    private readonly IRobloxProcessStarter _starter;
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, TrackedInstance> _byAccount = new(StringComparer.Ordinal);

    private string? _inFlightAccountId;
    private RobloxSingletonLock? _singleton;
    private RobloxSharedFileLock? _fileLock;
    private bool _disposed;

    public RobloxLaunchService(
        AccountService accounts,
        IRobloxApi api,
        RobloxLaunchOptions? options = null,
        IRobloxProcessStarter? starter = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _options = options ?? new RobloxLaunchOptions();
        _starter = starter ?? new RobloxProcessStarter();
    }

    public static RobloxLaunchService CreateDefault(AccountService accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        return new RobloxLaunchService(accounts, new RobloxApiClient(), new RobloxLaunchOptions(), new RobloxProcessStarter());
    }

    /// <summary>Raised on a background thread after a Roblox process started by this service exits.</summary>
    public event EventHandler<RobloxInstanceExitedEventArgs>? InstanceExited;

    public IReadOnlyList<RunningRobloxInstance> RunningInstances
    {
        get
        {
            lock (_stateGate)
            {
                return _byAccount.Values.Select(tracked => tracked.Instance).OrderBy(instance => instance.StartedAtUtc).ToList();
            }
        }
    }

    public bool IsRunning(string accountId)
    {
        lock (_stateGate)
        {
            return _byAccount.ContainsKey(accountId);
        }
    }

    public bool TryGetRunning(string accountId, out RunningRobloxInstance? instance)
    {
        lock (_stateGate)
        {
            if (_byAccount.TryGetValue(accountId, out TrackedInstance? tracked))
            {
                instance = tracked.Instance;
                return true;
            }
        }

        instance = null;
        return false;
    }

    public async Task<RobloxLaunchResult> LaunchAsync(string accountId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("An account is required.", nameof(accountId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await _launchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureNotDisposed();

            RobloxInstall? install = _options.FindInstall();
            if (install is null || string.IsNullOrWhiteSpace(install.ExecutablePath))
            {
                throw new RobloxLaunchException(
                    RobloxLaunchErrorKind.PlayerNotInstalled,
                    "Roblox isn't installed. Install it from roblox.com, then try again. (The Microsoft Store version can't be used: install the one from roblox.com.)");
            }

            StoredAccount account = _accounts.GetAccount(accountId);

            lock (_stateGate)
            {
                ThrowIfDisposedLocked();
                if (_byAccount.TryGetValue(accountId, out TrackedInstance? existing))
                {
                    throw AccountAlreadyRunning(existing.Instance.Username);
                }

                if (_inFlightAccountId is not null)
                {
                    throw AccountAlreadyRunning(account.Username);
                }

                _inFlightAccountId = accountId;
            }

            try
            {
                EnsureLocks();

                string cookie = _accounts.GetCookie(accountId);
                string ticket;
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token))
                {
                    ticket = await _api.GetAuthenticationTicketAsync(cookie, linked.Token).ConfigureAwait(false);
                }

                DateTimeOffset now = _options.UtcNow();
                string launchUri = LaunchUriBuilder.BuildHomeUri(ticket, now.ToUnixTimeMilliseconds(), LaunchUriBuilder.NewBrowserTrackerId());

                TrackedInstance tracked;
                lock (_stateGate)
                {
                    ThrowIfDisposedLocked();
                    cancellationToken.ThrowIfCancellationRequested();

                    IRobloxProcess process = _starter.Start(install, launchUri);
                    var instance = new RunningRobloxInstance(account.Id, account.Username, process.Id, install.ExecutablePath, install.Version, now);
                    tracked = new TrackedInstance(instance, process);
                    _byAccount.Add(account.Id, tracked);
                }

                _ = Task.Run(() => MonitorExitAsync(tracked));

                StoredAccount resultAccount = Copy(account);
                try
                {
                    DateTimeOffset usedAt = _accounts.MarkUsed(accountId);
                    resultAccount.LastUsedAtUtc = usedAt;
                }
                catch (Exception ex) when (ex is AccountStoreException or AccountServiceException)
                {
                    // Roblox is already starting; a failed "last used" write shouldn't fail the launch.
                }

                return new RobloxLaunchResult(resultAccount, tracked.Instance.ProcessId, install.ExecutablePath, install.Version, now);
            }
            finally
            {
                ClearInFlight(accountId);
            }
        }
        finally
        {
            _launchGate.Release();
        }
    }

    private void EnsureLocks()
    {
        lock (_stateGate)
        {
            ThrowIfDisposedLocked();

            // Roblox's single-instance check runs when the client starts; the bypass stays for the app's lifetime.
            _singleton ??= RobloxSingletonLock.Acquire(_options.SingletonName);

            // Shared login files are held only while a launch is in flight or one of our clients is alive.
            _fileLock ??= RobloxSharedFileLock.Acquire(_options.SharedFilePaths);
        }
    }

    private void ClearInFlight(string accountId)
    {
        RobloxSharedFileLock? release = null;
        lock (_stateGate)
        {
            if (string.Equals(_inFlightAccountId, accountId, StringComparison.Ordinal))
            {
                _inFlightAccountId = null;
            }

            if (_byAccount.Count == 0 && _inFlightAccountId is null)
            {
                release = _fileLock;
                _fileLock = null;
            }
        }

        release?.Dispose();
    }

    private async Task MonitorExitAsync(TrackedInstance tracked)
    {
        bool canceled = false;
        try
        {
            await tracked.Process.WaitForExitAsync(_lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception)
        {
            // An unreadable process is treated as exited so the row doesn't stay stuck on Running.
        }

        if (canceled)
        {
            // The service is being disposed; it clears state and releases locks itself.
            return;
        }

        bool removed = false;
        RobloxSharedFileLock? release = null;
        lock (_stateGate)
        {
            if (_byAccount.TryGetValue(tracked.Instance.AccountId, out TrackedInstance? current) && ReferenceEquals(current, tracked))
            {
                _byAccount.Remove(tracked.Instance.AccountId);
                removed = true;
            }

            if (_byAccount.Count == 0 && _inFlightAccountId is null)
            {
                release = _fileLock;
                _fileLock = null;
            }
        }

        release?.Dispose();
        tracked.Process.Dispose();

        if (removed)
        {
            try
            {
                InstanceExited?.Invoke(this, new RobloxInstanceExitedEventArgs(
                    tracked.Instance.AccountId,
                    tracked.Instance.Username,
                    tracked.Instance.ProcessId));
            }
            catch
            {
                // A subscriber's failure must not break tracking of the other instances.
            }
        }
    }

    public void Dispose()
    {
        RobloxSingletonLock? singleton;
        RobloxSharedFileLock? fileLock;
        List<TrackedInstance> tracked;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            tracked = _byAccount.Values.ToList();
            _byAccount.Clear();
            fileLock = _fileLock;
            _fileLock = null;
            singleton = _singleton;
            _singleton = null;
        }

        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Closing the app leaves running Roblox clients alone; only our handles and locks go away.
        foreach (TrackedInstance instance in tracked)
        {
            try
            {
                instance.Process.Dispose();
            }
            catch
            {
            }
        }

        fileLock?.Dispose();
        singleton?.Dispose();
    }

    private void EnsureNotDisposed()
    {
        lock (_stateGate)
        {
            ThrowIfDisposedLocked();
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RobloxLaunchService));
        }
    }

    private static RobloxLaunchException AccountAlreadyRunning(string username)
    {
        return new RobloxLaunchException(
            RobloxLaunchErrorKind.AccountAlreadyRunning,
            $"@{username} is already running. Close that Roblox window first, then launch it again.");
    }

    private static StoredAccount Copy(StoredAccount account)
    {
        return new StoredAccount
        {
            Id = account.Id,
            UserId = account.UserId,
            Username = account.Username,
            DisplayName = account.DisplayName,
            Note = account.Note,
            ProtectedCookie = account.ProtectedCookie,
            AvatarFile = account.AvatarFile,
            AddedAtUtc = account.AddedAtUtc,
            LastVerifiedAtUtc = account.LastVerifiedAtUtc,
            LastUsedAtUtc = account.LastUsedAtUtc,
        };
    }

    private sealed record TrackedInstance(RunningRobloxInstance Instance, IRobloxProcess Process);
}
