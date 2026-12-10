namespace AntigravitySwitcher.Core.Models;

public sealed record RunningInstanceInfo(
    int ProcessId,
    string? UserDataDir,
    string CommandLine);

public sealed record ProfileLaunchSpec(
    string ExePath,
    string Arguments,
    IReadOnlyDictionary<string, string> EnvironmentOverrides,
    IReadOnlyList<string> DirectoriesToEnsure,
    bool ClearSshConnection);

public sealed class SwitcherConfig
{
    public string ProfilesRootDir { get; set; } = string.Empty;
    public string AntigravityExePath { get; set; } = string.Empty;
    public string? LastActiveProfileId { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = false;
    public bool HideDefaultProfile { get; set; } = false;
    public List<string> IgnoredProfilePaths { get; set; } = new();

    /// <summary>UI language preference: "system" (follow Windows UI language), "zh" or "en".</summary>
    public string Language { get; set; } = UiPreferenceValues.System;

    /// <summary>UI theme preference: "system" (follow Windows app theme), "light" or "dark".</summary>
    public string Theme { get; set; } = UiPreferenceValues.System;

    /// <summary>Privacy mode: account names, e-mails and notes are masked everywhere the app shows them.</summary>
    public bool PrivacyMode { get; set; } = false;

    /// <summary>"Read quota with official agy": when off, no agy process is ever started.</summary>
    public bool ReadQuotaWithAgy { get; set; } = true;

    /// <summary>
    /// Calibrated quota limits in cost units, keyed "TIER|group|window" (see QuotaCalibration.Key): an exponential
    /// moving average of the limits measured from official readings. Missing keys use the seeds in UsageLimits.
    /// </summary>
    public Dictionary<string, double> QuotaCalibration { get; set; } = new(StringComparer.Ordinal);
    public List<AccountProfile> Profiles { get; set; } = new();
}
