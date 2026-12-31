using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace R4L.MultiInstance.Core.Launch;

/// <summary>
/// Builds roblox-player: launch URIs the way Roblox's own web launcher does. A URI carries the
/// one-time authentication ticket, so treat it as a secret and never log it.
/// </summary>
public static class LaunchUriBuilder
{
    public const string SchemePrefix = "roblox-player:";
    private const long BrowserTrackerIdLow = 1_000_000_000_000_000L;
    private const long BrowserTrackerIdSpan = 8_000_000_000_000_000L;

    /// <summary>Opens the Roblox Home screen signed in as the ticket's account (no game join).</summary>
    public static string BuildHomeUri(string ticket, long launchTimeMs, long browserTrackerId)
    {
        if (string.IsNullOrWhiteSpace(ticket))
        {
            throw new ArgumentException("A login ticket is required.", nameof(ticket));
        }

        if (browserTrackerId < BrowserTrackerIdLow || browserTrackerId >= BrowserTrackerIdLow + BrowserTrackerIdSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(browserTrackerId), "Browser tracker id must be a 16-digit number.");
        }

        if (launchTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(launchTimeMs));
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{SchemePrefix}1+launchmode:play+gameinfo:{EncodeUriComponent(ticket)}+launchtime:{launchTimeMs}+browsertrackerid:{browserTrackerId}+robloxLocale:en_us+gameLocale:en_us");
    }

    public static long NewBrowserTrackerId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        ulong value = BitConverter.ToUInt64(bytes);
        return BrowserTrackerIdLow + (long)(value % (ulong)BrowserTrackerIdSpan);
    }

    /// <summary>Encodes a value like JavaScript's encodeURIComponent (UTF-8, uppercase hex).</summary>
    public static string EncodeUriComponent(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            bool unreserved = (b >= 'A' && b <= 'Z')
                              || (b >= 'a' && b <= 'z')
                              || (b >= '0' && b <= '9')
                              || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'!' or (byte)'~' or (byte)'*' or (byte)'\'' or (byte)'(' or (byte)')';
            if (unreserved)
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}
