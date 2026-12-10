using System.Globalization;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class UiPreferencesTests : IDisposable
{
    private readonly string _tempRoot;

    public UiPreferencesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgPrefsTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void LegacyConfigWithoutPreferenceFields_DefaultsToSystem()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        // Shape written by builds before AGS-2: no Language / Theme properties.
        File.WriteAllText(configPath, """
        {
          "ProfilesRootDir": "",
          "AntigravityExePath": "C:\\Fake\\Antigravity.exe",
          "HideDefaultProfile": false,
          "IgnoredProfilePaths": [],
          "Profiles": []
        }
        """);

        var config = new ProfileDiscoveryService().LoadOrInitialize(
            configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe");

        Assert.Equal("system", config.Language);
        Assert.Equal("system", config.Theme);
    }

    [Fact]
    public void LegacyConfigWithoutPrivacyField_DefaultsToPrivacyOff()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        File.WriteAllText(configPath, """{ "Language": "zh", "Theme": "dark", "Profiles": [] }""");

        var config = new ProfileDiscoveryService().LoadOrInitialize(
            configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe");

        Assert.False(config.PrivacyMode);
    }

    [Fact]
    public void SetPrivacyMode_PersistsAcrossRestart_AndDoesNotRewriteWhenUnchanged()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        SwitcherEngine NewEngine() => new(configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe", new NoopProcessController());
        var engine = NewEngine();

        Assert.True(engine.SetPrivacyMode(true));
        var stamp = File.GetLastWriteTimeUtc(configPath);
        File.SetLastWriteTimeUtc(configPath, stamp.AddMinutes(-5));
        Assert.False(engine.SetPrivacyMode(true));
        Assert.Equal(stamp.AddMinutes(-5), File.GetLastWriteTimeUtc(configPath));

        Assert.True(NewEngine().Config.PrivacyMode);
        Assert.True(NewEngine().SetPrivacyMode(false));
        Assert.False(NewEngine().Config.PrivacyMode);
    }

    [Fact]
    public void NullOrUnknownStoredPreferences_AreNormalizedToSystem()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        File.WriteAllText(configPath, """{ "Language": null, "Theme": "sepia", "Profiles": [] }""");

        var config = new ProfileDiscoveryService().LoadOrInitialize(
            configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe");

        Assert.Equal("system", config.Language);
        Assert.Equal("system", config.Theme);
    }

    [Fact]
    public void SetUiPreferences_PersistsAcrossEngineRestart()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        var engine = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new NoopProcessController());

        engine.SetUiPreferences("zh", "dark");

        var reloaded = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new NoopProcessController());
        Assert.Equal("zh", reloaded.Config.Language);
        Assert.Equal("dark", reloaded.Config.Theme);

        reloaded.SetUiPreferences("EN", "Light");
        var third = new SwitcherEngine(configPath, profilesDir, @"C:\Fake\Antigravity.exe", new NoopProcessController());
        Assert.Equal("en", third.Config.Language);
        Assert.Equal("light", third.Config.Theme);
    }

    [Fact]
    public void SetUiPreferences_DoesNotRewriteConfig_WhenNothingChanged()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe", new NoopProcessController());
        engine.SetUiPreferences("system", "system");
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(configPath, stamp);

        // A Windows light/dark flip while Theme = "system" re-sends the same stored values.
        engine.SetUiPreferences("system", "system");
        engine.SetUiPreferences("SYSTEM", null);

        Assert.Equal(stamp, File.GetLastWriteTimeUtc(configPath));

        // A real change still persists.
        engine.SetUiPreferences("zh", "system");
        Assert.NotEqual(stamp, File.GetLastWriteTimeUtc(configPath));
        Assert.Equal("zh", new SwitcherEngine(configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe", new NoopProcessController()).Config.Language);
    }

    [Theory]
    // The page's matchMedia result is the source of truth once it has reported one,
    // even when the registry value read at startup is stale.
    [InlineData("light", "system", false, false)]
    [InlineData("dark", "system", true, true)]
    // Before the page reports (first paint), fall back to the stored choice, then to Windows.
    [InlineData(null, "dark", true, true)]
    [InlineData(null, "light", false, false)]
    [InlineData(null, "system", true, false)]
    [InlineData(null, "system", false, true)]
    [InlineData("bogus", "system", false, true)]
    public void HostTheme_FollowsThePageReport_ElseStoredChoice_ElseWindows(string? page, string stored, bool windowsLight, bool expectedDark)
    {
        Assert.Equal(expectedDark, UiLocalization.ResolveHostDark(page, stored, windowsLight));
    }

    [Fact]
    public void SetUiPreferences_RejectsUnknownValues()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        var engine = new SwitcherEngine(configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe", new NoopProcessController());

        engine.SetUiPreferences("fr", "neon");

        Assert.Equal("system", engine.Config.Language);
        Assert.Equal("system", engine.Config.Theme);
    }

    [Theory]
    [InlineData("system", "zh-CN", "zh")]
    [InlineData("system", "zh-TW", "zh")]
    [InlineData("system", "zh-Hans", "zh")]
    [InlineData("system", "en-US", "en")]
    [InlineData("system", "ja-JP", "en")]
    [InlineData("en", "zh-CN", "en")]
    [InlineData("zh", "en-US", "zh")]
    [InlineData(null, "zh-CN", "zh")]
    public void ResolveLanguage_FollowsSystemUnlessUserChose(string? pref, string culture, string expected)
    {
        Assert.Equal(expected, UiLocalization.ResolveLanguage(pref, new CultureInfo(culture)));
    }

    [Fact]
    public void HostStrings_FollowSelectedLanguage()
    {
        var zh = HostStrings.For("zh");
        var en = HostStrings.For("en");

        Assert.Equal("打开切换器", zh.TrayOpenDashboard);
        Assert.Equal("退出切换器", zh.TrayExit);
        Assert.Equal("Open Switcher", en.TrayOpenDashboard);
        Assert.Equal("Exit Switcher", en.TrayExit);
        Assert.Contains("运行中", zh.TrayRunningSuffix);
        Assert.Contains("Running", en.TrayRunningSuffix);

        // Every visible host string differs between the two languages (no untranslated leftovers).
        Assert.NotEqual(zh.TrayTooltip, en.TrayTooltip);
        Assert.NotEqual(zh.TrayBalloonText, en.TrayBalloonText);
        Assert.NotEqual(zh.WindowTitle, en.WindowTitle);
        Assert.NotEqual(zh.ErrorDialogTitle, en.ErrorDialogTitle);

        // Unknown codes fall back to English.
        Assert.Equal(en, HostStrings.For("fr"));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(-5.0, 0)]
    [InlineData(0.2, 1)]
    [InlineData(41.9, 41)]
    [InlineData(134.5, 134)]
    public void ResetMinutes_IsWholeMinutesWithFloorOfOne(double? minutes, int expected)
    {
        TimeSpan? span = minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : null;
        Assert.Equal(expected, UiLocalization.ToResetMinutes(span));
    }

    private sealed class NoopProcessController : IProcessController
    {
        public IReadOnlyList<RunningInstanceInfo> GetRunningMainInstances() => Array.Empty<RunningInstanceInfo>();
        public Task CloseInstanceAsync(int rootProcessId, CancellationToken ct = default) => Task.CompletedTask;
        public void LaunchProfile(AccountProfile profile, string antigravityExePath) { }
        public bool FocusInstance(int rootProcessId) => true;
    }
}
