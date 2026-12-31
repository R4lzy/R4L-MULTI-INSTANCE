using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using R4L.MultiInstance.Core;
using R4L.MultiInstance.Core.Launch;
using R4L.MultiInstance.Core.Roblox;
using R4L.MultiInstance.Core.Services;
using R4L.MultiInstance.ViewModels;

namespace R4L.MultiInstance;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    private readonly AccountService _service;
    private readonly RobloxLaunchService _launcher;
    private readonly List<AccountRow> _allRows = new();
    private readonly HashSet<string> _launchingIds = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };

    private AccountStoreException? _loadException;
    private OverlayMode _overlayMode = OverlayMode.None;
    private AccountRow? _updateTarget;
    private AccountRow? _pendingRemove;
    private bool _dialogBusy;
    private bool _cookieRevealed;
    private CancellationTokenSource? _dialogCts;
    private IInputElement? _returnFocus;
    private string _primaryIdleLabel = "Verify and add";

    private enum OverlayMode
    {
        None,
        Add,
        UpdateCookie,
        Remove,
    }

    public MainWindow()
    {
        InitializeComponent();

        _service = AccountService.CreateDefault();
        _launcher = RobloxLaunchService.CreateDefault(_service);
        _launcher.InstanceExited += Launcher_InstanceExited;
        _toastTimer.Tick += ToastTimer_Tick;

        string defaultDataDirectory = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "R4L Multi Instance"));
        bool isDefaultDirectory = string.Equals(_service.DataDirectory, defaultDataDirectory, StringComparison.OrdinalIgnoreCase);
        string shownDirectory = isDefaultDirectory ? @"%APPDATA%\R4L Multi Instance" : _service.DataDirectory;
        FooterInfoText.Text = $"Local only. Cookies are encrypted with Windows DPAPI.  Data: {shownDirectory}";
        FooterInfoText.ToolTip = _service.DataDirectory;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr handle = new WindowInteropHelper(this).Handle;
        int enabled = 1;
        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // ----- Loading and list state -----

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadAccountsAsync();
        SearchBox.Focus();
    }

    private async Task LoadAccountsAsync()
    {
        _loadException = null;
        HeaderAddButton.IsEnabled = false;
        CountText.Text = "";
        ShowOnlyPanel(LoadingPanel);

        try
        {
            await Task.Run(() => _service.Load());
            RebuildRows();
        }
        catch (AccountStoreException ex)
        {
            _loadException = ex;
            _allRows.Clear();
        }
        catch (Exception ex)
        {
            _loadException = new AccountStoreException("Couldn't load accounts: " + ex.Message, ex);
            _allRows.Clear();
        }

        UpdateView();
    }

    private void RebuildRows()
    {
        _allRows.Clear();
        foreach (StoredAccount account in _service.Accounts.OrderByDescending(a => a.AddedAtUtc))
        {
            ImageSource? avatar = null;
            string? avatarPath = _service.ResolveAvatarPath(account);
            if (avatarPath is not null)
            {
                avatar = TryLoadAvatar(avatarPath);
            }

            var row = new AccountRow(account, avatar);
            if (_launcher.TryGetRunning(account.Id, out RunningRobloxInstance? running) && running is not null)
            {
                row.SetRunning(running.ProcessId);
            }
            else if (_launchingIds.Contains(account.Id))
            {
                row.SetLaunching();
            }

            _allRows.Add(row);
        }
    }

    private static ImageSource? TryLoadAvatar(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateView()
    {
        if (_loadException is not null)
        {
            ErrorMessageText.Text = _loadException.Message;
            CountText.Text = "";
            HeaderAddButton.IsEnabled = false;
            ShowOnlyPanel(ErrorPanel);
            return;
        }

        HeaderAddButton.IsEnabled = true;

        if (_allRows.Count == 0)
        {
            CountText.Text = "";
            ShowOnlyPanel(EmptyPanel);
            return;
        }

        string query = SearchBox.Text.Trim();
        List<AccountRow> filtered = query.Length == 0
            ? _allRows.ToList()
            : _allRows.Where(row => row.Matches(query)).ToList();

        if (filtered.Count == 0)
        {
            NoResultsText.Text = $"No saved account matches \"{query}\".";
            CountText.Text = $"0 of {_allRows.Count} accounts";
            ShowOnlyPanel(NoResultsPanel);
            return;
        }

        AccountsItems.ItemsSource = filtered;
        CountText.Text = query.Length == 0
            ? FormatAccountCount(_allRows.Count)
            : $"{filtered.Count} of {_allRows.Count} accounts";
        ShowOnlyPanel(AccountsScroll);
    }

    private void ShowOnlyPanel(UIElement panel)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        NoResultsPanel.Visibility = Visibility.Collapsed;
        AccountsScroll.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
    }

    private static string FormatAccountCount(int count)
    {
        return count == 1 ? "1 account" : $"{count} accounts";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_loadException is null && _allRows.Count >= 0 && IsLoaded)
        {
            UpdateView();
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private async void RetryLoad_Click(object sender, RoutedEventArgs e)
    {
        await LoadAccountsAsync();
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_service.DataDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _service.DataDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ShowToast("Couldn't open the data folder: " + ex.Message);
        }
    }

    // ----- Toast -----

    private void ShowToast(string message, bool longDuration = false)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(longDuration ? 9 : 6);
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        ToastBorder.Visibility = Visibility.Collapsed;
    }

    private void ToastClose_Click(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        ToastBorder.Visibility = Visibility.Collapsed;
    }

    // ----- Overlay plumbing -----

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        ShowAccountDialog(isUpdate: false, target: null);
    }

    private void UpdateCookie_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AccountRow row)
        {
            ShowAccountDialog(isUpdate: true, row);
        }
    }

    private void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AccountRow row)
        {
            ShowConfirmRemove(row);
        }
    }

    private void ShowAccountDialog(bool isUpdate, AccountRow? target)
    {
        if (isUpdate && target is null)
        {
            return;
        }

        _overlayMode = isUpdate ? OverlayMode.UpdateCookie : OverlayMode.Add;
        _updateTarget = target;
        _returnFocus = Keyboard.FocusedElement;

        HideDialogError();

        _cookieRevealed = false;
        CookiePasswordBox.Password = "";
        CookiePlainTextBox.Text = "";
        NoteTextBox.Text = target?.Note ?? "";
        CookiePasswordBox.Visibility = Visibility.Visible;
        CookiePlainTextBox.Visibility = Visibility.Collapsed;
        RevealToggleButton.Content = "Show";

        if (isUpdate && target is not null)
        {
            DialogTitle.Text = "Update cookie";
            DialogSubtitle.Text = $"Verify a fresh cookie for {target.DisplayName} (@{target.Username}). The saved cookie is replaced only if the new one logs in as the same Roblox account.";
            _primaryIdleLabel = "Verify and update";
        }
        else
        {
            DialogTitle.Text = "Add account";
            DialogSubtitle.Text = "Paste a Roblox account cookie. The app verifies it with Roblox, pulls the profile and avatar, then saves it encrypted on this PC.";
            _primaryIdleLabel = "Verify and add";
        }

        SetDialogBusy(false, null);
        UpdateCookiePlaceholder();
        UpdateNotePlaceholder();

        ConfirmCard.Visibility = Visibility.Collapsed;
        DialogCard.Visibility = Visibility.Visible;
        MainRoot.IsEnabled = false;
        OverlayRoot.Visibility = Visibility.Visible;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            CookiePasswordBox.Focus();
            Keyboard.Focus(CookiePasswordBox);
        }));
    }

    private void ShowConfirmRemove(AccountRow row)
    {
        _overlayMode = OverlayMode.Remove;
        _pendingRemove = row;
        _returnFocus = Keyboard.FocusedElement;

        ConfirmTitle.Text = $"Remove @{row.Username}?";
        ConfirmErrorBox.Visibility = Visibility.Collapsed;
        ConfirmErrorText.Text = "";

        DialogCard.Visibility = Visibility.Collapsed;
        ConfirmCard.Visibility = Visibility.Visible;
        MainRoot.IsEnabled = false;
        OverlayRoot.Visibility = Visibility.Visible;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            ConfirmCancelButton.Focus();
            Keyboard.Focus(ConfirmCancelButton);
        }));
    }

    private void CloseDialog_Click(object sender, RoutedEventArgs e)
    {
        if (!_dialogBusy)
        {
            CloseOverlay();
        }
    }

    private void OverlayScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_dialogBusy)
        {
            CloseOverlay();
        }
    }

    private void CloseOverlay()
    {
        CancellationTokenSource? cts = _dialogCts;
        _dialogCts = null;
        cts?.Cancel();

        _dialogBusy = false;
        _overlayMode = OverlayMode.None;
        _updateTarget = null;
        _pendingRemove = null;

        OverlayRoot.Visibility = Visibility.Collapsed;
        DialogCard.Visibility = Visibility.Collapsed;
        ConfirmCard.Visibility = Visibility.Collapsed;
        MainRoot.IsEnabled = true;

        HideDialogError();
        ConfirmErrorBox.Visibility = Visibility.Collapsed;
        ConfirmErrorText.Text = "";
        CookiePasswordBox.Password = "";
        CookiePlainTextBox.Text = "";
        NoteTextBox.Text = "";

        IInputElement? returnFocus = _returnFocus;
        _returnFocus = null;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (returnFocus is UIElement element && element.IsVisible && element.Focus())
            {
                return;
            }

            SearchBox.Focus();
        }));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (OverlayRoot.Visibility != Visibility.Visible)
        {
            if (e.Key == Key.Escape && ToastBorder.Visibility == Visibility.Visible)
            {
                _toastTimer.Stop();
                ToastBorder.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.Escape)
        {
            if (!_dialogBusy)
            {
                CloseOverlay();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter &&
            (_overlayMode is OverlayMode.Add or OverlayMode.UpdateCookie) &&
            !_dialogBusy &&
            Keyboard.FocusedElement is TextBox or PasswordBox)
        {
            e.Handled = true;
            _ = SubmitDialogAsync();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _toastTimer.Stop();
        _dialogCts?.Cancel();
        _launcher.InstanceExited -= Launcher_InstanceExited;
        _launcher.Dispose();
    }

    // ----- Launching -----

    private async void LaunchAccount_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row)
        {
            return;
        }

        if (row.LaunchState != AccountLaunchState.Idle)
        {
            return;
        }

        string accountId = row.Id;
        _launchingIds.Add(accountId);
        row.SetLaunching();

        try
        {
            RobloxLaunchResult result = await _launcher.LaunchAsync(accountId);
            AccountRow? current = FindRow(accountId);
            if (current is not null)
            {
                if (result.Account.LastUsedAtUtc is DateTimeOffset usedAt)
                {
                    current.SetLastUsed(usedAt);
                }

                // If the client exited while this continuation was queued, don't show Running.
                if (_launcher.TryGetRunning(accountId, out RunningRobloxInstance? running) && running?.ProcessId == result.ProcessId)
                {
                    current.SetRunning(result.ProcessId);
                }
                else
                {
                    current.SetIdle();
                }
            }

            ShowToast($"Launched @{result.Account.Username}.");
        }
        catch (RobloxLaunchException ex)
        {
            SetRowIdle(accountId);
            ShowToast(ex.Message, longDuration: true);
        }
        catch (RobloxApiException ex)
        {
            SetRowIdle(accountId);
            ShowToast(DescribeLaunchApiError(ex), longDuration: true);
        }
        catch (AccountServiceException ex)
        {
            SetRowIdle(accountId);
            ShowToast(ex.Message, longDuration: true);
        }
        catch (CookieProtectionException ex)
        {
            SetRowIdle(accountId);
            ShowToast(ex.Message + " Update the cookie for this account, then try again.", longDuration: true);
        }
        catch (OperationCanceledException)
        {
            SetRowIdle(accountId);
        }
        catch (ObjectDisposedException)
        {
            // The window is closing.
        }
        catch (Exception ex)
        {
            SetRowIdle(accountId);
            ShowToast("Couldn't launch Roblox: " + ex.Message, longDuration: true);
        }
        finally
        {
            _launchingIds.Remove(accountId);
        }
    }

    private AccountRow? FindRow(string accountId)
    {
        return _allRows.FirstOrDefault(row => string.Equals(row.Id, accountId, StringComparison.Ordinal));
    }

    private void SetRowIdle(string accountId)
    {
        AccountRow? current = FindRow(accountId);
        if (current is not null && current.LaunchState == AccountLaunchState.Launching)
        {
            current.SetIdle();
        }
    }

    private void Launcher_InstanceExited(object? sender, RobloxInstanceExitedEventArgs e)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            _ = Dispatcher.BeginInvoke(new Action(() => HandleInstanceExited(e)));
        }
        catch (InvalidOperationException)
        {
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void HandleInstanceExited(RobloxInstanceExitedEventArgs e)
    {
        AccountRow? row = FindRow(e.AccountId);
        if (row is not null && row.RunningProcessId == e.ProcessId)
        {
            row.SetIdle();
        }
    }

    private static string DescribeLaunchApiError(RobloxApiException ex)
    {
        return ex.Kind switch
        {
            RobloxApiErrorKind.InvalidCookie =>
                "Roblox rejected this account's saved cookie. Update the cookie for this account, then try again.",
            RobloxApiErrorKind.RateLimited =>
                "Roblox is rate limiting requests right now. Wait a minute, then try again.",
            RobloxApiErrorKind.Network =>
                "Couldn't reach Roblox to get a login ticket. Check your internet connection, then try again.",
            RobloxApiErrorKind.HttpError =>
                $"Roblox couldn't issue a login ticket (HTTP {ex.StatusCode}). Try again in a moment.",
            _ =>
                "Roblox sent an unexpected response while getting a login ticket. Try again in a moment.",
        };
    }

    // ----- Cookie dialog -----

    private void CookiePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        UpdateCookiePlaceholder();
    }

    private void CookiePlainTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateCookiePlaceholder();
    }

    private void NoteTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateNotePlaceholder();
    }

    private void UpdateCookiePlaceholder()
    {
        bool hasText = _cookieRevealed ? CookiePlainTextBox.Text.Length > 0 : CookiePasswordBox.Password.Length > 0;
        CookiePlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateNotePlaceholder()
    {
        NotePlaceholder.Visibility = NoteTextBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RevealToggle_Click(object sender, RoutedEventArgs e)
    {
        _cookieRevealed = !_cookieRevealed;
        if (_cookieRevealed)
        {
            CookiePlainTextBox.Text = CookiePasswordBox.Password;
            CookiePasswordBox.Visibility = Visibility.Collapsed;
            CookiePlainTextBox.Visibility = Visibility.Visible;
            RevealToggleButton.Content = "Hide";
            CookiePlainTextBox.CaretIndex = CookiePlainTextBox.Text.Length;
            CookiePlainTextBox.Focus();
        }
        else
        {
            CookiePasswordBox.Password = CookiePlainTextBox.Text;
            CookiePlainTextBox.Visibility = Visibility.Collapsed;
            CookiePasswordBox.Visibility = Visibility.Visible;
            RevealToggleButton.Content = "Show";
            CookiePasswordBox.Focus();
        }

        UpdateCookiePlaceholder();
    }

    private void FocusCookieInput()
    {
        if (_cookieRevealed)
        {
            CookiePlainTextBox.Focus();
        }
        else
        {
            CookiePasswordBox.Focus();
        }
    }

    private void ShowDialogError(string message)
    {
        DialogErrorText.Text = message;
        DialogErrorBox.Visibility = Visibility.Visible;
    }

    private void HideDialogError()
    {
        DialogErrorBox.Visibility = Visibility.Collapsed;
        DialogErrorText.Text = "";
    }

    private void SetDialogBusy(bool busy, string? busyLabel)
    {
        _dialogBusy = busy;
        CookiePasswordBox.IsEnabled = !busy;
        CookiePlainTextBox.IsEnabled = !busy;
        NoteTextBox.IsEnabled = !busy;
        RevealToggleButton.IsEnabled = !busy;
        DialogCancelButton.IsEnabled = !busy;
        DialogCloseButton.IsEnabled = !busy;
        DialogPrimaryButton.IsEnabled = !busy;
        DialogPrimaryButton.Content = busy ? busyLabel ?? _primaryIdleLabel : _primaryIdleLabel;
    }

    private async void DialogPrimary_Click(object sender, RoutedEventArgs e)
    {
        await SubmitDialogAsync();
    }

    private async Task SubmitDialogAsync()
    {
        if (_dialogBusy)
        {
            return;
        }

        if (_overlayMode is not (OverlayMode.Add or OverlayMode.UpdateCookie))
        {
            return;
        }

        string rawCookie = _cookieRevealed ? CookiePlainTextBox.Text : CookiePasswordBox.Password;
        string note = NoteTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(rawCookie))
        {
            ShowDialogError("Paste your .ROBLOSECURITY cookie first.");
            FocusCookieInput();
            return;
        }

        HideDialogError();
        OverlayMode mode = _overlayMode;
        AccountRow? target = _updateTarget;
        var cts = new CancellationTokenSource();
        _dialogCts = cts;
        SetDialogBusy(true, "Checking with Roblox...");

        try
        {
            if (mode == OverlayMode.Add)
            {
                AddAccountResult result = await _service.AddAccountAsync(rawCookie, note, cts.Token);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                CloseOverlay();
                SearchBox.Text = "";
                RebuildRows();
                UpdateView();
                ShowToast(result.UpdatedExisting
                    ? $"That account was already saved. Cookie refreshed for @{result.Account.Username}."
                    : $"Added @{result.Account.Username}.");
            }
            else
            {
                if (target is null)
                {
                    return;
                }

                StoredAccount account = await _service.UpdateCookieAsync(target.Id, rawCookie, note, cts.Token);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                CloseOverlay();
                SearchBox.Text = "";
                RebuildRows();
                UpdateView();
                ShowToast($"Cookie updated for @{account.Username}.");
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog was closed while the request was in flight.
        }
        catch (ArgumentException ex)
        {
            ShowDialogError(ex.Message);
            FocusCookieInput();
        }
        catch (RobloxApiException ex)
        {
            ShowDialogError(DescribeApiError(ex));
            FocusCookieInput();
        }
        catch (AccountServiceException ex)
        {
            ShowDialogError(ex.Message);
            FocusCookieInput();
        }
        catch (CookieProtectionException ex)
        {
            ShowDialogError("Windows could not encrypt the cookie for this account. " + ex.Message);
        }
        catch (AccountStoreException ex)
        {
            ShowDialogError("Couldn't save accounts: " + ex.Message);
        }
        catch (Exception ex)
        {
            ShowDialogError("Something went wrong: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_dialogCts, cts))
            {
                _dialogCts = null;
            }

            cts.Dispose();

            if (OverlayRoot.Visibility == Visibility.Visible && _overlayMode == mode)
            {
                SetDialogBusy(false, null);
            }
        }
    }

    private static string DescribeApiError(RobloxApiException ex)
    {
        return ex.Kind switch
        {
            RobloxApiErrorKind.InvalidCookie =>
                "Roblox rejected that cookie. It may be expired or copied wrong. Log in at roblox.com again and copy a fresh .ROBLOSECURITY value.",
            RobloxApiErrorKind.RateLimited =>
                "Roblox is rate limiting requests right now. Wait a minute, then try again.",
            RobloxApiErrorKind.Network =>
                "Couldn't reach Roblox. Check your internet connection, then try again.",
            RobloxApiErrorKind.HttpError =>
                $"Roblox returned an error (HTTP {ex.StatusCode}). Try again in a moment.",
            _ =>
                "Roblox sent an unexpected response. Try again in a moment.",
        };
    }

    // ----- Remove confirmation -----

    private void ConfirmRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingRemove is null)
        {
            return;
        }

        AccountRow target = _pendingRemove;
        try
        {
            _service.Remove(target.Id);
        }
        catch (Exception ex)
        {
            ConfirmErrorText.Text = "Couldn't remove the account: " + ex.Message;
            ConfirmErrorBox.Visibility = Visibility.Visible;
            return;
        }

        CloseOverlay();
        RebuildRows();
        UpdateView();
        ShowToast($"Removed @{target.Username}.");
    }
}
