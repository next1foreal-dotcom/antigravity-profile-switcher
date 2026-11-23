using System.Windows;
using System.Windows.Media;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.App.ViewModels;

public sealed class ProfileCardViewModel
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string RawSubtitle { get; init; } = string.Empty;
    public string SubtitleLine { get; init; } = string.Empty;
    public string Initials { get; init; } = "AG";
    public string AccentHex { get; init; } = "#38BDF8";
    public bool IsDefaultProfile { get; init; }
    public bool IsRunning { get; init; }
    public bool IsSoleActive { get; init; }
    public bool IsAuthenticated { get; init; }
    public bool IsSharedChats { get; init; }

    public Brush AccentForegroundBrush { get; init; } = Brushes.DeepSkyBlue;
    public Brush AvatarBackgroundBrush { get; init; } = Brushes.Transparent;
    public Brush AvatarBorderBrush { get; init; } = Brushes.Transparent;
    public Brush CardBackgroundBrush { get; init; } = Brushes.Transparent;
    public Brush CardBorderBrush { get; init; } = Brushes.Transparent;
    public Brush StatusDotBrush { get; init; } = Brushes.Gray;
    public Brush SwitchBtnBackground { get; init; } = Brushes.Transparent;
    public Brush SwitchBtnBorder { get; init; } = Brushes.Transparent;
    public Brush SwitchBtnForeground { get; init; } = Brushes.White;

    public Visibility RunningVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AuthBadgeVisibility => IsAuthenticated ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NewBadgeVisibility => !IsAuthenticated ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SharedBadgeVisibility => !IsDefaultProfile && IsSharedChats ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PrimarySourceBadgeVisibility => IsDefaultProfile ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => IsDefaultProfile ? Visibility.Collapsed : Visibility.Visible;

    public string SwitchButtonText => !IsAuthenticated
        ? "🔑 Sign In"
        : (IsSoleActive ? "Active ✓" : "Switch");

    public string SwitchTooltip => !IsAuthenticated
        ? "Switch to this slot and sign in with your Google account in browser"
        : "Close other accounts & switch to this account";

    public string AlongsideButtonText => IsRunning
        ? "Focus"
        : (!IsAuthenticated ? "Sign In +" : "Open +");

    public string AlongsideTooltip => IsRunning
        ? "Bring this running Antigravity window to front"
        : (!IsAuthenticated
            ? "Open alongside current window so you can sign in to Google right now"
            : "Open side-by-side without closing other windows");

    public static ProfileCardViewModel FromModel(
        AccountProfile model,
        IReadOnlyList<int>? pids,
        int totalRunningProfilesCount,
        bool isAuthenticated,
        bool isSharedChats)
    {
        bool isRunning = pids != null && pids.Count > 0;
        bool isSoleActive = isRunning && totalRunningProfilesCount == 1;

        var baseColor = ParseHexColor(model.AccentHex, Color.FromRgb(56, 189, 248));
        var accentFg = Freeze(new SolidColorBrush(baseColor));
        var avatarBg = Freeze(new SolidColorBrush(Color.FromArgb(44, baseColor.R, baseColor.G, baseColor.B)));
        var avatarBorder = Freeze(new SolidColorBrush(Color.FromArgb(135, baseColor.R, baseColor.G, baseColor.B)));

        var cardBg = isRunning
            ? Freeze(new SolidColorBrush(Color.FromRgb(21, 32, 54)))
            : Freeze(new SolidColorBrush(Color.FromRgb(17, 24, 39)));

        var cardBorder = isRunning
            ? Freeze(new SolidColorBrush(Color.FromArgb(145, 56, 189, 248)))
            : Freeze(new SolidColorBrush(Color.FromRgb(31, 43, 66)));

        var dotBrush = isRunning
            ? Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)))
            : Freeze(new SolidColorBrush(Color.FromRgb(71, 85, 105)));

        Brush switchBg, switchBorder, switchFg;
        if (!isAuthenticated)
        {
            switchBg = Freeze(new SolidColorBrush(Color.FromRgb(217, 119, 6)));
            switchBorder = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));
            switchFg = Brushes.White;
        }
        else if (isSoleActive)
        {
            switchBg = Freeze(new SolidColorBrush(Color.FromArgb(38, 16, 185, 129)));
            switchBorder = Freeze(new SolidColorBrush(Color.FromArgb(110, 16, 185, 129)));
            switchFg = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
        }
        else
        {
            switchBg = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
            switchBorder = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
            switchFg = Brushes.White;
        }

        var baseSub = string.IsNullOrWhiteSpace(model.Subtitle)
            ? (model.IsDefaultProfile ? "Default Windows Profile" : $"Isolated Login • {model.DisplayName}")
            : model.Subtitle;

        var subtitleLine = isRunning
            ? $"{baseSub}  •  PID {string.Join(", ", pids!)}"
            : baseSub;

        return new ProfileCardViewModel
        {
            Id = model.Id,
            DisplayName = model.DisplayName,
            RawSubtitle = model.Subtitle,
            SubtitleLine = subtitleLine,
            Initials = model.Initials,
            AccentHex = model.AccentHex,
            IsDefaultProfile = model.IsDefaultProfile,
            IsRunning = isRunning,
            IsSoleActive = isSoleActive,
            IsAuthenticated = isAuthenticated,
            IsSharedChats = isSharedChats,
            AccentForegroundBrush = accentFg,
            AvatarBackgroundBrush = avatarBg,
            AvatarBorderBrush = avatarBorder,
            CardBackgroundBrush = cardBg,
            CardBorderBrush = cardBorder,
            StatusDotBrush = dotBrush,
            SwitchBtnBackground = switchBg,
            SwitchBtnBorder = switchBorder,
            SwitchBtnForeground = switchFg,
        };
    }

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;
        try
        {
            var obj = ColorConverter.ConvertFromString(hex.Trim());
            if (obj is Color c)
                return c;
        }
        catch
        {
        }
        return fallback;
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
