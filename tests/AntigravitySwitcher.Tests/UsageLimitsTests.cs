using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class UsageLimitsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "AgLimitsTests_" + Guid.NewGuid().ToString("N"));

    public UsageLimitsTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
    }

    [Theory]
    [InlineData("PRO", 120, 1920)]
    [InlineData("ULTRA", 350, 5600)]
    [InlineData("ultra", 350, 5600)]
    [InlineData("", 120, 1920)]
    [InlineData(null, 120, 1920)]
    public void Defaults_FollowTheTier_AndWeekIsAFixedMultipleOfTheWindow(string? tier, int five, int seven)
    {
        Assert.Equal(five, UsageLimits.DefaultSteps5h(tier));
        Assert.Equal(seven, UsageLimits.DefaultSteps7d(tier));
        Assert.Equal((five, seven), UsageLimits.Resolve(tier, null, null));
    }

    [Fact]
    public void CustomLimits_WinOverDefaults_EachOnItsOwn()
    {
        Assert.Equal((200, 1920), UsageLimits.Resolve("PRO", 200, null));
        Assert.Equal((350, 1500), UsageLimits.Resolve("ULTRA", null, 1500));
        Assert.Equal((90, 400), UsageLimits.Resolve("PRO", 90, 400));
        // nonsense stored values fall back instead of dividing by zero
        Assert.Equal((120, 1920), UsageLimits.Resolve("PRO", 0, -5));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("abc", null)]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("12.5", null)]
    [InlineData(" 200 ", 200)]
    [InlineData("999999", 100000)]
    public void ParseCustom_AcceptsPositiveWholeNumbers_ElseMeansDefault(string? text, int? expected)
    {
        Assert.Equal(expected, UsageLimits.ParseCustom(text));
    }

    [Theory]
    [InlineData(0, 120, 0)]
    [InlineData(1, 120, 1)]      // 0.83 -> 1
    [InlineData(95, 120, 79)]    // 79.17 -> 79
    [InlineData(95, 119, 80)]    // 79.83 -> 80: rounded once, then the level is read from the rounded value
    [InlineData(119, 120, 99)]   // 99.17 -> 99
    [InlineData(120, 120, 100)]
    [InlineData(300, 120, 250)]  // not capped here; the page clamps the bar width
    [InlineData(5, 0, 0)]        // no limit -> no percentage
    public void Percent_IsRoundedOnce(int steps, int limit, int expected)
    {
        Assert.Equal(expected, UsageLimits.Percent(steps, limit));
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(79, "ok")]
    [InlineData(80, "warn")]
    [InlineData(99, "warn")]
    [InlineData(100, "crit")]
    [InlineData(250, "crit")]
    public void Level_Thresholds(int pct, string level)
    {
        Assert.Equal(level, UsageLimits.Level(pct));
    }

    [Theory]
    [InlineData(false, 0, 0, "idle")]
    [InlineData(true, 10, 30, "running")]
    [InlineData(true, 80, 10, "near")]
    [InlineData(false, 10, 85, "near")]     // the week alone can be close
    [InlineData(false, 100, 10, "limit")]
    [InlineData(true, 40, 120, "limit")]   // at the estimate beats running
    public void Status_TakesTheTighterWindow(bool running, int p5, int p7, string expected)
    {
        Assert.Equal(expected, UsageLimits.Status(running, p5, p7));
    }

    [Fact]
    public void OldConfigWithoutLimitFields_LoadsAsDefaults_AndCustomValuesRoundTrip()
    {
        var profilesDir = Path.Combine(_tempRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "Acc2"));
        var configPath = Path.Combine(_tempRoot, "switcher-config.json");
        var root = Path.Combine(profilesDir, "Acc2").Replace("\\", "\\\\");
        File.WriteAllText(configPath, $$"""
        {
          "ProfilesRootDir": "",
          "AntigravityExePath": "C:\\Legacy\\Antigravity.exe",
          "IgnoredProfilePaths": [],
          "Profiles": [
            { "Id": "acc2", "DisplayName": "Acc2", "Subtitle": "", "AccentHex": "#38BDF8", "IsDefaultProfile": false, "RootPath": "{{root}}" }
          ]
        }
        """);

        var svc = new ProfileDiscoveryService();
        var config = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe");
        var acc2 = config.Profiles.Single(p => p.Id == "acc2");
        Assert.Null(acc2.Steps5hLimit);
        Assert.Null(acc2.Steps7dLimit);
        Assert.Equal((120, 1920), UsageLimits.Resolve("PRO", acc2.Steps5hLimit, acc2.Steps7dLimit));

        acc2.Steps5hLimit = 150;
        svc.Save(configPath, config);
        var again = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe").Profiles.Single(p => p.Id == "acc2");
        Assert.Equal(150, again.Steps5hLimit);
        Assert.Null(again.Steps7dLimit);
    }
}
