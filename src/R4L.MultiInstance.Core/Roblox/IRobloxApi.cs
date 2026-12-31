namespace R4L.MultiInstance.Core.Roblox;

public interface IRobloxApi
{
    Task<RobloxUser> GetAuthenticatedUserAsync(string cookie, CancellationToken cancellationToken = default);

    /// <summary>
    /// Exchanges the cookie for a one-time authentication ticket used in a launch URI.
    /// The returned value is a secret: never log or persist it.
    /// </summary>
    Task<string> GetAuthenticationTicketAsync(string cookie, CancellationToken cancellationToken = default);

    /// <summary>Returns PNG bytes for the user's headshot, or null when the thumbnail cannot be fetched.</summary>
    Task<byte[]?> TryGetAvatarAsync(long userId, CancellationToken cancellationToken = default);
}
