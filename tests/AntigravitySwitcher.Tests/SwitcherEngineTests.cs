using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class SwitcherEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public SwitcherEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgEngineTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class FakeProcessController : IProcessController
    {
        public List<RunningInstanceInfo> Running { get; } = new();
        public List<int> ClosedPids { get; } = new();
        public List<string> LaunchedProfileIds { get; } = new();
        public List<int> FocusedPids { get; } = new();

        public IReadOnlyList<RunningInstanceInfo> GetRunningMainInstances() => Running.ToList();

        public Task CloseInstanceAsync(int rootProcessId, CancellationToken ct = default)
        {
            ClosedPids.Add(rootProcessId);
            Running.RemoveAll(r => r.ProcessId == rootProcessId);
            return Task.CompletedTask;
        }

        public void LaunchProfile(AccountProfile profile, string antigravityExePath)
        {
            LaunchedProfileIds.Add(profile.Id);
            var cmd = profile.IsDefaultProfile
                ? $"\"{antigravityExePath}\""
                : $"\"{antigravityExePath}\" --user-data-dir=\"{profile.UserDataDir}\"";
            Running.Add(new RunningInstanceInfo(1000 + LaunchedProfileIds.Count, profile.UserDataDir, cmd));
        }

        public bool FocusInstance(int rootProcessId)
        {
            FocusedPids.Add(rootProcessId);
            return true;
        }
    }

    [Fact]
    public async Task SwitchToProfileAsync_ClosesRunningDefaultAndLaunchesChosenAccount()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Acc2"));
        var configPath = Path.Combine(_tempRoot, "config.json");

        var fakeProc = new FakeProcessController();
        fakeProc.Running.Add(new RunningInstanceInfo(1640, null, "\"C:\\Fake\\Antigravity.exe\" "));

        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", fakeProc);
        var acc2 = engine.Config.Profiles.First(p => p.DisplayName == "Acc2");

        await engine.SwitchToProfileAsync(acc2.Id);

        Assert.Contains(1640, fakeProc.ClosedPids);
        Assert.Single(fakeProc.LaunchedProfileIds);
        Assert.Equal(acc2.Id, fakeProc.LaunchedProfileIds[0]);

        // Switching back by explicit id closes Acc2 and relaunches Default.
        var acc2Pid = fakeProc.Running.Single().ProcessId;
        await engine.SwitchToProfileAsync("default");
        Assert.Contains(acc2Pid, fakeProc.ClosedPids);
        Assert.Equal(2, fakeProc.LaunchedProfileIds.Count);
        Assert.Equal("default", fakeProc.LaunchedProfileIds[1]);
    }

    [Fact]
    public async Task SwitchToProfileAsync_LeavesOnlyTargetRunning_WhenSeveralInstancesAreOpen()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Acc2"));
        Directory.CreateDirectory(Path.Combine(profilesDir, "Acc3"));
        var configPath = Path.Combine(_tempRoot, "config.json");

        var fakeProc = new FakeProcessController();
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", fakeProc);
        var acc2 = engine.Config.Profiles.First(p => p.DisplayName == "Acc2");
        var acc3 = engine.Config.Profiles.First(p => p.DisplayName == "Acc3");

        fakeProc.Running.Add(new RunningInstanceInfo(1640, null, "\"C:\\Fake\\Antigravity.exe\" "));
        fakeProc.Running.Add(new RunningInstanceInfo(2001, acc2.UserDataDir, $"\"C:\\Fake\\Antigravity.exe\" --user-data-dir=\"{acc2.UserDataDir}\""));
        fakeProc.Running.Add(new RunningInstanceInfo(3001, acc3.UserDataDir, $"\"C:\\Fake\\Antigravity.exe\" --user-data-dir=\"{acc3.UserDataDir}\""));

        await engine.SwitchToProfileAsync(acc2.Id);

        var survivor = Assert.Single(fakeProc.Running);
        Assert.Equal(2001, survivor.ProcessId);
        Assert.Contains(1640, fakeProc.ClosedPids);
        Assert.Contains(3001, fakeProc.ClosedPids);
        Assert.Contains(2001, fakeProc.FocusedPids);
        Assert.Empty(fakeProc.LaunchedProfileIds);
    }

    [Fact]
    public async Task ResetAndLaunchSignInAsync_ClosesOtherInstancesSoOnlyTheSignInWindowRuns()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Acc2"));
        var configPath = Path.Combine(_tempRoot, "config.json");

        var fakeProc = new FakeProcessController();
        fakeProc.Running.Add(new RunningInstanceInfo(1640, null, "\"C:\\Fake\\Antigravity.exe\" "));

        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", fakeProc);
        var acc2 = engine.Config.Profiles.First(p => p.DisplayName == "Acc2");

        await engine.ResetAndLaunchSignInAsync(acc2.Id);

        Assert.Contains(1640, fakeProc.ClosedPids);
        Assert.Equal(new[] { acc2.Id }, fakeProc.LaunchedProfileIds);
        var survivor = Assert.Single(fakeProc.Running);
        Assert.Contains(acc2.UserDataDir, survivor.CommandLine);
    }

    [Fact]
    public void BuildLaunchSpec_GeneratesIsolatedEnvAndUserDataDirForCustomProfile()
    {
        var acc2 = AccountProfile.CreateIsolated("acc2", "Acc2", "Work", "#38BDF8", @"C:\AntigravityProfiles\Acc2");
        var spec = LaunchSpecBuilder.Build(acc2, @"C:\App\Antigravity.exe");

        Assert.Equal(@"C:\App\Antigravity.exe", spec.ExePath);
        Assert.Equal("--user-data-dir=\"C:\\AntigravityProfiles\\Acc2\\UserData\"", spec.Arguments);
        Assert.Equal("127.0.0.1 1234 127.0.0.1 22", spec.EnvironmentOverrides["SSH_CONNECTION"]);
        Assert.Equal(@"C:\AntigravityProfiles\Acc2", spec.EnvironmentOverrides["USERPROFILE"]);
        Assert.Equal(@"C:\AntigravityProfiles\Acc2\AppData\Roaming", spec.EnvironmentOverrides["APPDATA"]);
        Assert.Equal(@"C:\AntigravityProfiles\Acc2\AppData\Local", spec.EnvironmentOverrides["LOCALAPPDATA"]);
        Assert.Equal(4, spec.DirectoriesToEnsure.Count);
    }

    [Fact]
    public void BuildLaunchSpec_NeverOpensRemoteDebuggingPort()
    {
        var defaultSpec = LaunchSpecBuilder.Build(AccountProfile.CreateDefault(), @"C:\App\Antigravity.exe");
        var isolatedSpec = LaunchSpecBuilder.Build(
            AccountProfile.CreateIsolated("acc2", "Acc2", "Work", "#38BDF8", @"C:\AntigravityProfiles\Acc2"),
            @"C:\App\Antigravity.exe");

        Assert.Equal(string.Empty, defaultSpec.Arguments);
        Assert.DoesNotContain("remote-debugging", isolatedSpec.Arguments);
    }

    [Fact]
    public void LegacyCallLimits_StayInTheConfig_WhenTheAccountIsEdited_AndOtherSettingsAreSaved()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Slot"));
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        var slot = engine.Config.Profiles.First(p => p.DisplayName == "Slot");
        // values a user typed before AGS-6 (model calls); AGS-6 ignores them but must not delete them
        slot.Steps5hLimit = 200;
        slot.Steps7dLimit = 900;
        Assert.True(engine.SetPrivacyMode(true));

        // what the host's edit branch now does: name/note/accent and tier only
        engine.UpdateProfile(slot.Id, "Slot renamed", "note", slot.AccentHex);
        engine.UsageTracker.SetTierOverride(slot.Id, "PRO");
        Assert.True(engine.SetReadQuotaWithAgy(false));
        Assert.False(engine.SetReadQuotaWithAgy(false));
        Assert.True(engine.ApplyQuotaCalibration(new[] { new CalibrationSample("PRO|gemini|weekly", 60_000_000) }));

        var reloaded = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController()).Config;
        var again = reloaded.Profiles.First(p => p.Id == slot.Id);
        Assert.Equal(200, again.Steps5hLimit);
        Assert.Equal(900, again.Steps7dLimit);
        Assert.Equal("Slot renamed", again.DisplayName);
        Assert.False(reloaded.ReadQuotaWithAgy);
        Assert.Equal(60_000_000, reloaded.QuotaCalibration["PRO|gemini|weekly"]);

        // the stored call limits have no effect on the quota limits
        Assert.Equal(UsageLimits.ProClaudeGpt5hSeed, UsageLimits.ResolveLimit("PRO", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, reloaded.QuotaCalibration));
    }

    [Fact]
    public void ApplyQuotaCalibration_FoldsSamplesIntoTheMovingAverage_AndIgnoresBadOnes()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(profilesDir);
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());

        Assert.False(engine.ApplyQuotaCalibration(Array.Empty<CalibrationSample>()));
        Assert.False(engine.ApplyQuotaCalibration(null));
        engine.ApplyQuotaCalibration(new[] { new CalibrationSample("PRO|claude-gpt|weekly", 2_000_000) });
        engine.ApplyQuotaCalibration(new[]
        {
            new CalibrationSample("PRO|claude-gpt|weekly", 3_000_000),
            new CalibrationSample("PRO|claude-gpt|5h", double.NaN),
            new CalibrationSample("PRO|gemini|5h", -1),
        });

        var cal = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController()).Config.QuotaCalibration;
        Assert.Equal(2_300_000, cal["PRO|claude-gpt|weekly"]);   // 2.0M + 0.3 x (3.0M - 2.0M)
        Assert.False(cal.ContainsKey("PRO|claude-gpt|5h"));
        Assert.False(cal.ContainsKey("PRO|gemini|5h"));
    }

    [Fact]
    public void ApplyQuotaCalibration_SavesOnceAfterTheLoop_AndNotAtAllWhenNothingChanged()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(profilesDir);
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        Assert.True(engine.ApplyQuotaCalibration(new[]
        {
            new CalibrationSample("PRO|claude-gpt|weekly", 2_000_000),
            new CalibrationSample("PRO|gemini|weekly", 58_000_000),
        }));

        // the same limits again: the moving average does not move, so nothing is written
        File.WriteAllText(configPath, "sentinel: not rewritten");
        Assert.False(engine.ApplyQuotaCalibration(new[]
        {
            new CalibrationSample("PRO|claude-gpt|weekly", 2_000_000),
            new CalibrationSample("PRO|gemini|weekly", 58_000_000),
        }));
        Assert.Equal("sentinel: not rewritten", File.ReadAllText(configPath));

        // one changed value among unchanged ones: written (once), and the file is a whole config again
        Assert.True(engine.ApplyQuotaCalibration(new[]
        {
            new CalibrationSample("PRO|claude-gpt|weekly", 2_000_000),
            new CalibrationSample("PRO|gemini|weekly", 68_000_000),
        }));
        var cal = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController()).Config.QuotaCalibration;
        Assert.Equal(61_000_000, cal["PRO|gemini|weekly"]);      // 58M + 0.3 x 10M
        Assert.Equal(2_000_000, cal["PRO|claude-gpt|weekly"]);
    }

    [Fact]
    public void RemoveProfile_WithoutDiskDelete_StaysHiddenAcrossReload()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        var accDir = Path.Combine(profilesDir, "IdleSlot");
        Directory.CreateDirectory(accDir);
        var configPath = Path.Combine(_tempRoot, "config.json");

        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        Assert.Contains(engine.Config.Profiles, p => p.DisplayName == "IdleSlot");

        var slot = engine.Config.Profiles.First(p => p.DisplayName == "IdleSlot");
        engine.RemoveProfile(slot.Id, deleteDiskDirectory: false);
        Assert.DoesNotContain(engine.Config.Profiles, p => p.Id == slot.Id);
        Assert.True(Directory.Exists(accDir));

        engine.ReloadProfilesFromDisk();
        Assert.DoesNotContain(engine.Config.Profiles, p => p.DisplayName == "IdleSlot");
    }

    [Fact]
    public void RemoveProfile_DefaultProfile_HidesAndCanBeRestored()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(profilesDir);
        var configPath = Path.Combine(_tempRoot, "config.json");

        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        Assert.Contains(engine.Config.Profiles, p => p.IsDefaultProfile);

        engine.RemoveProfile("default", deleteDiskDirectory: true);
        Assert.True(engine.Config.HideDefaultProfile);
        Assert.DoesNotContain(engine.Config.Profiles, p => p.IsDefaultProfile);

        engine.ReloadProfilesFromDisk();
        Assert.DoesNotContain(engine.Config.Profiles, p => p.IsDefaultProfile);

        engine.RestoreDefaultProfile();
        Assert.False(engine.Config.HideDefaultProfile);
        Assert.Contains(engine.Config.Profiles, p => p.IsDefaultProfile);
    }

    [Fact]
    public void RemoveProfile_WithReadOnlyFiles_DeletesFolderCleanly()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        var accDir = Path.Combine(profilesDir, "LockedSlot");
        var subDir = Path.Combine(accDir, "Desktop");
        Directory.CreateDirectory(subDir);
        var roFile = Path.Combine(subDir, "desktop.ini");
        File.WriteAllText(roFile, "test");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        File.SetAttributes(subDir, FileAttributes.ReadOnly | FileAttributes.Directory);

        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        var slot = engine.Config.Profiles.First(p => p.DisplayName == "LockedSlot");

        engine.RemoveProfile(slot.Id, deleteDiskDirectory: true);

        Assert.False(Directory.Exists(accDir));
        Assert.DoesNotContain(engine.Config.Profiles, p => p.Id == slot.Id);
    }
}
