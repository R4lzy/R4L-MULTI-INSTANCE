using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using R4L.MultiInstance.Core;

namespace R4L.MultiInstance.ViewModels;

public enum AccountLaunchState
{
    Idle,
    Launching,
    Running,
}

public sealed class AccountRow : INotifyPropertyChanged
{
    private static readonly Brush InitialBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);
    private static readonly Brush FallbackBrush = CreateFrozenBrush(0x27, 0x27, 0x2A);

    private readonly DateTimeOffset _addedAtUtc;
    private readonly DateTimeOffset _lastVerifiedAtUtc;
    private DateTimeOffset? _lastUsedAtUtc;
    private AccountLaunchState _launchState = AccountLaunchState.Idle;
    private int? _runningProcessId;

    public AccountRow(StoredAccount account, ImageSource? avatar)
    {
        Id = account.Id;
        UserId = account.UserId;
        Username = account.Username;
        DisplayName = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Username : account.DisplayName;
        Note = account.Note ?? "";
        Handle = "@" + account.Username;
        InitialBrushValue = InitialBrush;
        HasAvatar = avatar is not null;
        AvatarBrush = avatar is not null ? CreateAvatarBrush(avatar) : FallbackBrush;
        Initial = BuildInitial(DisplayName);
        MetaLine = string.IsNullOrWhiteSpace(Note) ? $"ID {UserId}" : $"ID {UserId}  •  {Note}";
        _addedAtUtc = account.AddedAtUtc;
        _lastVerifiedAtUtc = account.LastVerifiedAtUtc;
        _lastUsedAtUtc = account.LastUsedAtUtc;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }
    public long UserId { get; }
    public string Username { get; }
    public string DisplayName { get; }
    public string Note { get; }
    public string Handle { get; }
    public string Initial { get; }
    public Brush InitialBrushValue { get; }
    public bool HasAvatar { get; }
    public Brush AvatarBrush { get; }
    public string MetaLine { get; }

    public AccountLaunchState LaunchState => _launchState;
    public int? RunningProcessId => _runningProcessId;
    public bool LaunchEnabled => _launchState == AccountLaunchState.Idle;
    public bool ShowLaunchIcon => _launchState == AccountLaunchState.Idle;

    public string LaunchLabel => _launchState switch
    {
        AccountLaunchState.Launching => "Launching...",
        AccountLaunchState.Running => "Running",
        _ => "Launch",
    };

    public string Tooltip
    {
        get
        {
            string text = $"Added {_addedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  Last verified {_lastVerifiedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            if (_lastUsedAtUtc is DateTimeOffset lastUsed)
            {
                text += $"  ·  Last used {lastUsed.ToLocalTime():yyyy-MM-dd HH:mm}";
            }

            return text;
        }
    }

    public void SetLaunching() => SetLaunchState(AccountLaunchState.Launching, null);

    public void SetRunning(int processId) => SetLaunchState(AccountLaunchState.Running, processId);

    public void SetIdle() => SetLaunchState(AccountLaunchState.Idle, null);

    public void SetLastUsed(DateTimeOffset? lastUsedAtUtc)
    {
        if (_lastUsedAtUtc == lastUsedAtUtc)
        {
            return;
        }

        _lastUsedAtUtc = lastUsedAtUtc;
        OnPropertyChanged(nameof(Tooltip));
    }

    public bool Matches(string query)
    {
        return Username.Contains(query, StringComparison.OrdinalIgnoreCase)
               || DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || Note.Contains(query, StringComparison.OrdinalIgnoreCase)
               || UserId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal);
    }

    private void SetLaunchState(AccountLaunchState state, int? processId)
    {
        if (_launchState == state && _runningProcessId == processId)
        {
            return;
        }

        _launchState = state;
        _runningProcessId = processId;
        OnPropertyChanged(nameof(LaunchState));
        OnPropertyChanged(nameof(LaunchLabel));
        OnPropertyChanged(nameof(LaunchEnabled));
        OnPropertyChanged(nameof(ShowLaunchIcon));
        OnPropertyChanged(nameof(RunningProcessId));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static string BuildInitial(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "?";
        }

        string first = new StringInfo(displayName).SubstringByTextElements(0, 1);
        return first.ToUpperInvariant();
    }

    private static Brush CreateAvatarBrush(ImageSource image)
    {
        var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
