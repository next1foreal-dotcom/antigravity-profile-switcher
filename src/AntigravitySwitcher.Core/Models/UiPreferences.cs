namespace AntigravitySwitcher.Core.Models;

/// <summary>Allowed values for the persisted UI language / theme preferences.</summary>
public static class UiPreferenceValues
{
    public const string System = "system";
    public const string Chinese = "zh";
    public const string English = "en";
    public const string Light = "light";
    public const string Dark = "dark";

    public static string NormalizeLanguage(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is Chinese or English ? v : System;
    }

    public static string NormalizeTheme(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is Light or Dark ? v : System;
    }
}

/// <summary>Preferences as sent to the page: stored choices plus the language the host resolved.</summary>
public sealed record UiPreferencesState(string Language, string Theme, string ResolvedLanguage, bool PrivacyMode = false);
