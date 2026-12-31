namespace R4L.MultiInstance.Core;

public sealed class AccountStoreException : Exception
{
    public AccountStoreException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class CookieProtectionException : Exception
{
    public CookieProtectionException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class AccountServiceException : Exception
{
    public AccountServiceException(string message) : base(message) { }
}

public enum RobloxApiErrorKind
{
    InvalidCookie,
    RateLimited,
    Network,
    HttpError,
    BadResponse,
}

public sealed class RobloxApiException : Exception
{
    public RobloxApiErrorKind Kind { get; }
    public int? StatusCode { get; }

    public RobloxApiException(RobloxApiErrorKind kind, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
    }
}

public enum RobloxLaunchErrorKind
{
    PlayerNotInstalled,
    RobloxAlreadyRunning,
    LockElevated,
    LockUnavailable,
    AccountAlreadyRunning,
    PlayerStartFailed,
}

public sealed class RobloxLaunchException : Exception
{
    public RobloxLaunchErrorKind Kind { get; }

    public RobloxLaunchException(RobloxLaunchErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}
