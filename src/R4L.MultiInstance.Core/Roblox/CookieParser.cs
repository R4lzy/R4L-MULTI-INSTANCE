namespace R4L.MultiInstance.Core.Roblox;

/// <summary>
/// Accepts the raw value of a .ROBLOSECURITY cookie, or a full Cookie header it was copied from,
/// and returns just the cookie value.
/// </summary>
public static class CookieParser
{
    private const string CookieName = ".ROBLOSECURITY=";
    private const int MinimumLength = 20;

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Paste your .ROBLOSECURITY cookie first.");
        }

        string value = raw.Trim();

        int nameIndex = value.IndexOf(CookieName, StringComparison.OrdinalIgnoreCase);
        if (nameIndex >= 0)
        {
            value = value[(nameIndex + CookieName.Length)..];
        }

        int end = value.IndexOfAny([';', '\r', '\n']);
        if (end >= 0)
        {
            value = value[..end];
        }

        value = value.Trim().Trim('"', '\'').Trim();

        if (value.Length == 0)
        {
            throw new ArgumentException("Paste your .ROBLOSECURITY cookie first.");
        }

        if (value.Length < MinimumLength || value.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("That doesn't look like a .ROBLOSECURITY cookie. Copy the whole value from the browser's cookie list.");
        }

        return value;
    }
}
