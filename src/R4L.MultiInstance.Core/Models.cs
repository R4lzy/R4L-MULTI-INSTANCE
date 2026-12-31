namespace R4L.MultiInstance.Core;

public sealed record RobloxUser(long Id, string Username, string DisplayName);

/// <summary>
/// Account metadata persisted in accounts.json. The cookie is stored only as a DPAPI-protected blob.
/// </summary>
public sealed class StoredAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public long UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Note { get; set; } = "";
    public string ProtectedCookie { get; set; } = "";
    public string? AvatarFile { get; set; }
    public DateTimeOffset AddedAtUtc { get; set; }
    public DateTimeOffset LastVerifiedAtUtc { get; set; }
    public DateTimeOffset? LastUsedAtUtc { get; set; }
}

public sealed class AccountFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<StoredAccount> Accounts { get; set; } = new();
}
