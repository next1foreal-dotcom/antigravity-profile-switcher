using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public static class LaunchSpecBuilder
{
    public const string MockSshConnection = "127.0.0.1 1234 127.0.0.1 22";

    public static ProfileLaunchSpec Build(AccountProfile profile, string antigravityExePath, bool enableRemoteDebugging = false)
    {
        var debugFlag = enableRemoteDebugging ? "--remote-debugging-port=0" : string.Empty;

        if (profile.IsDefaultProfile)
        {
            return new ProfileLaunchSpec(
                ExePath: antigravityExePath,
                Arguments: debugFlag,
                EnvironmentOverrides: new Dictionary<string, string>(),
                DirectoriesToEnsure: Array.Empty<string>(),
                ClearSshConnection: true);
        }

        var root = CommandLineParser.NormalizePath(profile.RootPath);
        var roaming = Path.Combine(root, "AppData", "Roaming");
        var local = Path.Combine(root, "AppData", "Local");
        var userData = Path.Combine(root, "UserData");

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SSH_CONNECTION"] = MockSshConnection,
            ["USERPROFILE"] = root,
            ["APPDATA"] = roaming,
            ["LOCALAPPDATA"] = local,
        };

        var args = enableRemoteDebugging
            ? $"--user-data-dir=\"{userData}\" --remote-debugging-port=0"
            : $"--user-data-dir=\"{userData}\"";

        var dirs = new[] { root, roaming, local, userData };
        return new ProfileLaunchSpec(
            ExePath: antigravityExePath,
            Arguments: args,
            EnvironmentOverrides: env,
            DirectoriesToEnsure: dirs,
            ClearSshConnection: false);
    }
}

public interface IProcessController
{
    IReadOnlyList<RunningInstanceInfo> GetRunningMainInstances();
    Task CloseInstanceAsync(int rootProcessId, CancellationToken ct = default);
    Task CloseOrphanSidecarsForProfileAsync(AccountProfile profile, CancellationToken ct = default) => Task.CompletedTask;
    void LaunchProfile(AccountProfile profile, string antigravityExePath);
    void LaunchProfile(AccountProfile profile, string antigravityExePath, string? skinWatcherExePath)
        => LaunchProfile(profile, antigravityExePath);
    bool FocusInstance(int rootProcessId);
}
