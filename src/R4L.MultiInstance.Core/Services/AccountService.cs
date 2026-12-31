using R4L.MultiInstance.Core.Roblox;
using R4L.MultiInstance.Core.Security;
using R4L.MultiInstance.Core.Storage;

namespace R4L.MultiInstance.Core.Services;

public sealed record AddAccountResult(StoredAccount Account, bool UpdatedExisting, bool AvatarUpdated);

/// <summary>
/// The account vault: verifies cookies against Roblox, encrypts them with DPAPI,
/// caches avatars, and persists everything under the local data directory.
/// </summary>
public sealed class AccountService
{
    private const int MaxNoteLength = 80;

    private readonly AccountStore _store;
    private readonly IRobloxApi _api;
    private readonly object _gate = new();
    private AccountFile _file = new();
    private bool _loaded;

    public AccountService(AccountStore store, IRobloxApi api)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public string DataDirectory => _store.DataDirectory;
    public string DataFilePath => _store.FilePath;
    public string AvatarsDirectory => Path.Combine(_store.DataDirectory, "avatars");

    public static AccountService CreateDefault()
    {
        string? overrideDirectory = Environment.GetEnvironmentVariable("R4L_MI_DATA_DIR");
        string dataDirectory = !string.IsNullOrWhiteSpace(overrideDirectory)
            ? overrideDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "R4L Multi Instance");

        return new AccountService(new AccountStore(dataDirectory), new RobloxApiClient());
    }

    public IReadOnlyList<StoredAccount> Accounts
    {
        get
        {
            lock (_gate)
            {
                return _file.Accounts.Select(Clone).ToList();
            }
        }
    }

    public void Load()
    {
        lock (_gate)
        {
            _file = _store.Load();
            _loaded = true;
        }
    }

    /// <summary>Returns a copy of one saved account, or throws when it is no longer in the vault.</summary>
    public StoredAccount GetAccount(string accountId)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return Clone(Find(accountId));
        }
    }

    /// <summary>Decrypts the saved cookie for an account. Used when launching Roblox.</summary>
    public string GetCookie(string accountId)
    {
        StoredAccount account;
        lock (_gate)
        {
            EnsureLoaded();
            account = Find(accountId);
        }

        return CookieProtector.Unprotect(account.ProtectedCookie);
    }

    /// <summary>Records that an account was just launched and persists it. Returns the timestamp.</summary>
    public DateTimeOffset MarkUsed(string accountId)
    {
        lock (_gate)
        {
            EnsureLoaded();
            AccountFile snapshot = CloneFile(_file);
            StoredAccount account = Find(accountId);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            account.LastUsedAtUtc = now;

            try
            {
                _store.Save(_file);
            }
            catch
            {
                _file = snapshot;
                throw;
            }

            return now;
        }
    }

    public string? ResolveAvatarPath(StoredAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.AvatarFile))
        {
            return null;
        }

        string fullPath = Path.GetFullPath(Path.Combine(_store.DataDirectory, account.AvatarFile));
        string root = _store.DataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath) ? fullPath : null;
    }

    /// <summary>
    /// Verifies a pasted cookie with Roblox and saves it. If an account with the same Roblox user ID
    /// is already saved, its cookie and profile info are refreshed instead of creating a duplicate.
    /// </summary>
    public async Task<AddAccountResult> AddAccountAsync(string rawCookie, string? note, CancellationToken cancellationToken = default)
    {
        string cookie = CookieParser.Normalize(rawCookie);

        // Network calls happen outside the lock so the UI stays responsive.
        RobloxUser user = await _api.GetAuthenticatedUserAsync(cookie, cancellationToken).ConfigureAwait(false);
        byte[]? avatar = await _api.TryGetAvatarAsync(user.Id, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string? avatarFile = TrySaveAvatar(user.Id, avatar);
        string cleanNote = CleanNote(note);
        string protectedCookie = CookieProtector.Protect(cookie);

        lock (_gate)
        {
            EnsureLoaded();
            AccountFile snapshot = CloneFile(_file);
            StoredAccount? existing = _file.Accounts.FirstOrDefault(a => a.UserId == user.Id);
            bool updatedExisting = existing is not null;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            StoredAccount account;

            if (existing is not null)
            {
                account = existing;
                account.Username = user.Username;
                account.DisplayName = user.DisplayName;
                if (cleanNote.Length > 0)
                {
                    account.Note = cleanNote;
                }
            }
            else
            {
                account = new StoredAccount
                {
                    UserId = user.Id,
                    Username = user.Username,
                    DisplayName = user.DisplayName,
                    Note = cleanNote,
                    AddedAtUtc = now,
                };
                _file.Accounts.Add(account);
            }

            account.ProtectedCookie = protectedCookie;
            if (avatarFile is not null)
            {
                account.AvatarFile = avatarFile;
            }

            account.LastVerifiedAtUtc = now;

            try
            {
                _store.Save(_file);
            }
            catch
            {
                _file = snapshot;
                throw;
            }

            return new AddAccountResult(Clone(account), updatedExisting, avatarFile is not null);
        }
    }

    /// <summary>
    /// Replaces the cookie for an existing account after checking that the new cookie
    /// authenticates the same Roblox user.
    /// </summary>
    public async Task<StoredAccount> UpdateCookieAsync(string accountId, string rawCookie, string? note, CancellationToken cancellationToken = default)
    {
        string cookie = CookieParser.Normalize(rawCookie);

        StoredAccount target;
        lock (_gate)
        {
            EnsureLoaded();
            target = Clone(Find(accountId));
        }

        RobloxUser user = await _api.GetAuthenticatedUserAsync(cookie, cancellationToken).ConfigureAwait(false);
        if (user.Id != target.UserId)
        {
            throw new AccountServiceException(
                $"That cookie belongs to @{user.Username} (ID {user.Id}), not @{target.Username}. Close this and use Add account to save @{user.Username} instead.");
        }

        byte[]? avatar = await _api.TryGetAvatarAsync(user.Id, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string? avatarFile = TrySaveAvatar(user.Id, avatar);
        string cleanNote = CleanNote(note);
        string protectedCookie = CookieProtector.Protect(cookie);

        lock (_gate)
        {
            EnsureLoaded();
            AccountFile snapshot = CloneFile(_file);
            StoredAccount account = Find(accountId);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            account.Username = user.Username;
            account.DisplayName = user.DisplayName;
            account.Note = cleanNote;
            account.ProtectedCookie = protectedCookie;
            if (avatarFile is not null)
            {
                account.AvatarFile = avatarFile;
            }

            account.LastVerifiedAtUtc = now;

            try
            {
                _store.Save(_file);
            }
            catch
            {
                _file = snapshot;
                throw;
            }

            return Clone(account);
        }
    }

    public void Remove(string accountId)
    {
        string? avatarFile;
        lock (_gate)
        {
            EnsureLoaded();
            AccountFile snapshot = CloneFile(_file);
            StoredAccount existing = Find(accountId);
            avatarFile = existing.AvatarFile;
            _file.Accounts.Remove(existing);

            try
            {
                _store.Save(_file);
            }
            catch
            {
                _file = snapshot;
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(avatarFile))
        {
            TryDeleteAvatar(avatarFile);
        }
    }

    private StoredAccount Find(string accountId)
    {
        return _file.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
               ?? throw new AccountServiceException("That account is no longer saved.");
    }

    private void EnsureLoaded()
    {
        if (!_loaded)
        {
            throw new InvalidOperationException("Accounts have not been loaded yet.");
        }
    }

    private string? TrySaveAvatar(long userId, byte[]? avatarBytes)
    {
        if (avatarBytes is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(AvatarsDirectory);
            string fileName = $"{userId}.png";
            File.WriteAllBytes(Path.Combine(AvatarsDirectory, fileName), avatarBytes);
            return $"avatars/{fileName}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void TryDeleteAvatar(string relativeAvatarFile)
    {
        try
        {
            string fullPath = Path.GetFullPath(Path.Combine(_store.DataDirectory, relativeAvatarFile));
            string root = _store.DataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover avatar file is harmless.
        }
    }

    private static string CleanNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return "";
        }

        string cleaned = note.Trim();
        return cleaned.Length <= MaxNoteLength ? cleaned : cleaned[..MaxNoteLength];
    }

    private static StoredAccount Clone(StoredAccount account)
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

    private static AccountFile CloneFile(AccountFile file)
    {
        return new AccountFile
        {
            Version = file.Version,
            Accounts = file.Accounts.Select(Clone).ToList(),
        };
    }
}
