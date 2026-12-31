using System.Globalization;
using System.Windows.Media;
using R4L.MultiInstance.Core;

namespace R4L.MultiInstance.ViewModels;

public sealed class AccountRow
{
    private static readonly Brush InitialBrush = CreateFrozenBrush(0x9D, 0xB4, 0xFF);
    private static readonly Brush FallbackBrush = CreateFrozenBrush(0x14, 0x18, 0x26);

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
        MetaLine = string.IsNullOrWhiteSpace(Note) ? $"ID {UserId}" : $"ID {UserId}  ·  {Note}";
        Tooltip = $"Added {account.AddedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  ·  Last verified {account.LastVerifiedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
    }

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
    public string Tooltip { get; }

    public bool Matches(string query)
    {
        return Username.Contains(query, StringComparison.OrdinalIgnoreCase)
               || DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || Note.Contains(query, StringComparison.OrdinalIgnoreCase)
               || UserId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal);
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
