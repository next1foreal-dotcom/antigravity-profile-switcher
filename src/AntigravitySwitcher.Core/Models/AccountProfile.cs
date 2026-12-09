using System.Text.Json.Serialization;

namespace AntigravitySwitcher.Core.Models;

public sealed class AccountProfile
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string AccentHex { get; set; } = "#6366F1";
    public bool IsDefaultProfile { get; set; }
    public string RootPath { get; set; } = string.Empty;

    /// <summary>User-set estimate of this account's 5-hour model-call allowance; null = tier default (see UsageLimits).</summary>
    public int? Steps5hLimit { get; set; }

    /// <summary>User-set estimate of this account's 7-day model-call allowance; null = tier default (see UsageLimits).</summary>
    public int? Steps7dLimit { get; set; }

    [JsonIgnore]
    public string UserDataDir => IsDefaultProfile || string.IsNullOrWhiteSpace(RootPath)
        ? string.Empty
        : Path.Combine(RootPath, "UserData");

    [JsonIgnore]
    public string AppDataRoamingDir => IsDefaultProfile || string.IsNullOrWhiteSpace(RootPath)
        ? string.Empty
        : Path.Combine(RootPath, "AppData", "Roaming");

    [JsonIgnore]
    public string AppDataLocalDir => IsDefaultProfile || string.IsNullOrWhiteSpace(RootPath)
        ? string.Empty
        : Path.Combine(RootPath, "AppData", "Local");

    [JsonIgnore]
    public string Initials
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DisplayName))
                return "AG";

            var parts = DisplayName.Trim().Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";

            var word = parts[0];
            if (word.Length == 1)
                return word.ToUpperInvariant();

            // If ends with a digit (e.g. "Acc2" -> "A2"), show first letter + last digit
            if (char.IsDigit(word[^1]))
                return $"{char.ToUpperInvariant(word[0])}{word[^1]}";

            return word[..2].ToUpperInvariant();
        }
    }

    public string GetOAuthMarkerPath(string? defaultUserHomeOverride = null)
    {
        var baseDir = IsDefaultProfile
            ? (defaultUserHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : RootPath;
        return Path.Combine(baseDir, ".gemini", "jetski-standalone-oauth-token");
    }

    public static AccountProfile CreateDefault() => new()
    {
        Id = "default",
        DisplayName = "Primary Account",
        Subtitle = "Default Windows Profile",
        AccentHex = "#6366F1",
        IsDefaultProfile = true,
        RootPath = string.Empty,
    };

    public static AccountProfile CreateIsolated(
        string id,
        string displayName,
        string subtitle,
        string accentHex,
        string rootPath) => new()
    {
        Id = id,
        DisplayName = displayName,
        Subtitle = subtitle,
        AccentHex = accentHex,
        IsDefaultProfile = false,
        RootPath = rootPath,
    };
}
