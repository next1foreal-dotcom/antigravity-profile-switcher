using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProfileDiscoveryTests : IDisposable
{
    private readonly string _tempRoot;

    public ProfileDiscoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgSwitcherTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LoadOrInitialize_DiscoversExistingProfileFoldersAndCreatesDefault()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        var acc2Dir = Path.Combine(profilesDir, "Acc2");
        Directory.CreateDirectory(Path.Combine(acc2Dir, ".gemini"));
        File.WriteAllText(Path.Combine(acc2Dir, ".gemini", "jetski-standalone-oauth-token"), "marker");

        var configPath = Path.Combine(_tempRoot, "switcher-config.json");
        var svc = new ProfileDiscoveryService();

        var config = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe");

        Assert.Equal(2, config.Profiles.Count);
        Assert.True(config.Profiles[0].IsDefaultProfile);
        Assert.Equal("default", config.Profiles[0].Id);

        var acc2 = config.Profiles[1];
        Assert.False(acc2.IsDefaultProfile);
        Assert.Equal("Acc2", acc2.DisplayName);
        Assert.Equal(acc2Dir, acc2.RootPath);
        Assert.True(svc.IsProfileAuthenticated(acc2));

        // Default profile uses OS Credential Manager + .gemini/antigravity/installation_id
        var fakeDefaultHome = Path.Combine(_tempRoot, "FakeDefaultUser");
        Directory.CreateDirectory(Path.Combine(fakeDefaultHome, ".gemini", "antigravity"));
        File.WriteAllText(Path.Combine(fakeDefaultHome, ".gemini", "antigravity", "installation_id"), "id-123");
        Assert.True(svc.IsProfileAuthenticated(config.Profiles[0], fakeDefaultHome));
    }

    [Fact]
    public void LegacyConfigWithSkinFields_LoadsAndKeepsSettings()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(profilesDir);
        var configPath = Path.Combine(_tempRoot, "switcher-config.json");

        // Config written by older builds, which persisted skin settings.
        File.WriteAllText(configPath, """
        {
          "ProfilesRootDir": "",
          "AntigravityExePath": "C:\\Legacy\\Antigravity.exe",
          "LastActiveProfileId": "default",
          "MinimizeToTrayOnClose": true,
          "HideDefaultProfile": true,
          "EnableSkin": false,
          "SkinWatcherPath": "C:\\Legacy\\agy-claude-style-watcher.exe",
          "IgnoredProfilePaths": [],
          "Profiles": []
        }
        """);

        var svc = new ProfileDiscoveryService();
        var config = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe");

        // Settings next to the obsolete fields must survive the load.
        Assert.Equal(@"C:\Legacy\Antigravity.exe", config.AntigravityExePath);
        Assert.True(config.MinimizeToTrayOnClose);
        Assert.True(config.HideDefaultProfile);
        Assert.DoesNotContain(config.Profiles, p => p.IsDefaultProfile);

        // Re-saving drops the obsolete fields instead of carrying them forward.
        svc.Save(configPath, config);
        var rewritten = File.ReadAllText(configPath);
        Assert.DoesNotContain("EnableSkin", rewritten);
        Assert.DoesNotContain("SkinWatcherPath", rewritten);
        Assert.Contains("HideDefaultProfile", rewritten);
    }
}
