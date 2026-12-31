namespace R4L.MultiInstance.Core.Roblox;

public interface IRobloxApi
{
    Task<RobloxUser> GetAuthenticatedUserAsync(string cookie, CancellationToken cancellationToken = default);

    /// <summary>Returns PNG bytes for the user's headshot, or null when the thumbnail cannot be fetched.</summary>
    Task<byte[]?> TryGetAvatarAsync(long userId, CancellationToken cancellationToken = default);
}
