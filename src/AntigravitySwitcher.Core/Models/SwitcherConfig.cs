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
    public bool? EnableSkin { get; set; }
    public string SkinWatcherPath { get; set; } = string.Empty;
    public List<string> IgnoredProfilePaths { get; set; } = new();
    public List<AccountProfile> Profiles { get; set; } = new();
}
