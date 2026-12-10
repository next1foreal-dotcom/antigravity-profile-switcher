using System.Globalization;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public static class UiLocalization
{
    /// <summary>
    /// Resolves the effective UI language: an explicit "zh"/"en" choice wins; otherwise
    /// zh-* Windows UI cultures map to Chinese and everything else to English.
    /// </summary>
    public static string ResolveLanguage(string? preference, CultureInfo uiCulture)
    {
        var pref = UiPreferenceValues.NormalizeLanguage(preference);
        if (pref != UiPreferenceValues.System)
            return pref;

        return uiCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? UiPreferenceValues.Chinese
            : UiPreferenceValues.English;
    }

    /// <summary>
    /// Whether the host chrome (WPF background, DWM frame) should use the dark look. The page's
    /// resolved theme (its matchMedia result) is the single source of truth once reported, so a
    /// Windows light/dark flip while Theme = "system" re-themes host and page together. Before the
    /// page reports (first paint) the stored explicit choice wins, then the Windows apps setting.
    /// </summary>
    public static bool ResolveHostDark(string? pageResolvedTheme, string? storedTheme, bool windowsAppsLight)
    {
        if (pageResolvedTheme == UiPreferenceValues.Dark) return true;
        if (pageResolvedTheme == UiPreferenceValues.Light) return false;
        return UiPreferenceValues.NormalizeTheme(storedTheme) switch
        {
            UiPreferenceValues.Dark => true,
            UiPreferenceValues.Light => false,
            _ => !windowsAppsLight,
        };
    }

    /// <summary>Whole minutes until the 5h window resets; 0 means "no reset pending".</summary>
    public static int ToResetMinutes(TimeSpan? span)
    {
        if (!span.HasValue || span.Value <= TimeSpan.Zero)
            return 0;
        return Math.Max(1, (int)Math.Floor(span.Value.TotalMinutes));
    }
}

/// <summary>Strings the WPF / WinForms host shows itself (tray menu, balloon, window title, error dialog).</summary>
public sealed record HostStrings(
    string WindowTitle,
    string ErrorDialogTitle,
    string TrayTooltip,
    string TrayRunningSuffix,
    string TrayOpenDashboard,
    string TrayExit,
    string TrayBalloonTitle,
    string TrayBalloonText,
    string ErrorDialogLead,
    string ErrorDialogLogHint)
{
    public static readonly HostStrings English = new(
        WindowTitle: "Antigravity Accounts",
        ErrorDialogTitle: "Antigravity Switcher error",
        TrayTooltip: "Antigravity account switcher",
        TrayRunningSuffix: "  (Running)",
        TrayOpenDashboard: "Open Switcher",
        TrayExit: "Exit Switcher",
        TrayBalloonTitle: "Antigravity Switcher",
        TrayBalloonText: "Still running in the system tray. Right-click the icon to switch accounts.",
        ErrorDialogLead: "Something went wrong. The technical detail below is from Windows/.NET and is not translated:",
        ErrorDialogLogHint: "The full report was saved to error.log in %LOCALAPPDATA%\\AntigravitySwitcher.");

    public static readonly HostStrings Chinese = new(
        WindowTitle: "Antigravity 账号",
        ErrorDialogTitle: "Antigravity 切换器出错",
        TrayTooltip: "Antigravity 账号切换器",
        TrayRunningSuffix: "  （运行中）",
        TrayOpenDashboard: "打开切换器",
        TrayExit: "退出切换器",
        TrayBalloonTitle: "Antigravity 切换器",
        TrayBalloonText: "仍在系统托盘运行。右键托盘图标即可切换账号。",
        ErrorDialogLead: "操作出错。以下技术信息来自 Windows/.NET，未翻译：",
        ErrorDialogLogHint: "完整报告已保存到 %LOCALAPPDATA%\\AntigravitySwitcher 下的 error.log。");

    /// <summary>
    /// Error dialog text: a sentence in the UI language around the exception detail (already masked in privacy
    /// mode), so a zh user is not handed a bare English .NET message.
    /// </summary>
    public string ErrorDialogBody(string detail) => ErrorDialogLead + "\n\n" + detail + "\n\n" + ErrorDialogLogHint;

    public static HostStrings For(string? resolvedLanguage) =>
        string.Equals(resolvedLanguage, UiPreferenceValues.Chinese, StringComparison.OrdinalIgnoreCase) ? Chinese : English;
}
