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
    public void SetUsageLimits_PersistsCustomEstimates_AndNullClearsThem()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Slot"));
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController());
        var slot = engine.Config.Profiles.First(p => p.DisplayName == "Slot");

        engine.SetUsageLimits(slot.Id, 200, 900);
        var reloaded = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController())
            .Config.Profiles.First(p => p.Id == slot.Id);
        Assert.Equal(200, reloaded.Steps5hLimit);
        Assert.Equal(900, reloaded.Steps7dLimit);

        engine.SetUsageLimits(slot.Id, null, 0);
        var cleared = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new FakeProcessController())
            .Config.Profiles.First(p => p.Id == slot.Id);
        Assert.Null(cleared.Steps5hLimit);
        Assert.Null(cleared.Steps7dLimit);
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
