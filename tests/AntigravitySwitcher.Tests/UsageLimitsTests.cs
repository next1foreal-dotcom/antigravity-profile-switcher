using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>AGS-6: group classification, cost formula, limits, percent/level/status.</summary>
public class UsageLimitsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "AgLimitsTests_" + Guid.NewGuid().ToString("N"));

    public UsageLimitsTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
    }

    [Theory]
    [InlineData("claude-opus-5-5-medium", QuotaGroup.ClaudeGpt)]
    [InlineData("claude-sonnet-5-5-low", QuotaGroup.ClaudeGpt)]
    [InlineData("Claude-Something", QuotaGroup.ClaudeGpt)]
    [InlineData("  gpt-6.1-sol ", QuotaGroup.ClaudeGpt)]
    [InlineData("GPT-oss", QuotaGroup.ClaudeGpt)]
    [InlineData("gemini-4-neon-high", QuotaGroup.Gemini)]
    [InlineData("gemini-4-hydrogen-tiered-high", QuotaGroup.Gemini)]
    [InlineData("orchestrator-v2", QuotaGroup.Gemini)]
    [InlineData("MODEL_PLACEHOLDER_M535", QuotaGroup.Gemini)]
    [InlineData("my-claude-fork", QuotaGroup.Gemini)]      // only a prefix counts
    [InlineData("", QuotaGroup.Gemini)]
    [InlineData(null, QuotaGroup.Gemini)]
    public void Classify_ClaudeAndGptPrefixes_AreTheThirdPartyGroup_EverythingElseIsGemini(string? model, QuotaGroup expected)
    {
        Assert.Equal(expected, QuotaGroups.Classify(model));
    }

    [Fact]
    public void Cost_IsInputPlusATenthOfCacheReadsPlusFiveTimesOutput()
    {
        Assert.Equal(1.0, UsageLimits.InputTokenWeight);
        Assert.Equal(0.1, UsageLimits.CacheReadTokenWeight);
        Assert.Equal(5.0, UsageLimits.OutputTokenWeight);
        Assert.Equal(20_000 + 500 + 4_000, UsageLimits.Cost(20_000, 5_000, 800), 6);
        Assert.Equal(0, UsageLimits.Cost(0, 0, 0));
        Assert.Equal(1_000, UsageLimits.Cost(0, 10_000, 0), 6);
        Assert.Equal(5, UsageLimits.Cost(-10, -10, 1), 6);           // a negative count from a broken line adds nothing
    }

    [Theory]
    [InlineData("PRO", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, 1_030_000)]
    [InlineData("PRO", QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 2_050_000)]
    [InlineData("PRO", QuotaGroup.Gemini, QuotaWindow.FiveHour, 29_300_000)]
    [InlineData("PRO", QuotaGroup.Gemini, QuotaWindow.Weekly, 58_500_000)]
    [InlineData(null, QuotaGroup.Gemini, QuotaWindow.Weekly, 58_500_000)]
    [InlineData("ultra", QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 5_979_167)]   // 2.05M x 350/120, rounded
    public void Seeds_FollowTierGroupAndWindow(string? tier, QuotaGroup g, QuotaWindow w, double expected)
    {
        Assert.Equal(expected, UsageLimits.SeedLimit(tier, g, w));
        Assert.Equal(expected, UsageLimits.ResolveLimit(tier, g, w, null));
    }

    [Fact]
    public void Seeds_KeepWeeklyAtTwiceTheFiveHourWindow()
    {
        // weekly ~= 2 x 5h (seed derivation), within the 3-significant-figure rounding of the seeds
        Assert.InRange(UsageLimits.ProClaudeGpt5hSeed / UsageLimits.ProClaudeGptWeeklySeed, 0.495, 0.505);
        Assert.InRange(UsageLimits.ProGemini5hSeed / UsageLimits.ProGeminiWeeklySeed, 0.495, 0.505);
    }

    [Fact]
    public void ResolveLimit_UsesTheCalibrationForThatTierGroupAndWindowOnly()
    {
        var cal = new Dictionary<string, double>
        {
            ["PRO|gemini|weekly"] = 61_000_000,
            ["ULTRA|claude-gpt|5h"] = 0,           // unusable values fall back to the seed
            ["PRO|claude-gpt|5h"] = double.NaN,
        };
        Assert.Equal(61_000_000, UsageLimits.ResolveLimit("PRO", QuotaGroup.Gemini, QuotaWindow.Weekly, cal));
        Assert.Equal(UsageLimits.ProGemini5hSeed, UsageLimits.ResolveLimit("PRO", QuotaGroup.Gemini, QuotaWindow.FiveHour, cal));
        Assert.Equal(UsageLimits.ProClaudeGpt5hSeed, UsageLimits.ResolveLimit("PRO", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, cal));
        Assert.Equal(UsageLimits.SeedLimit("ULTRA", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour),
            UsageLimits.ResolveLimit("ULTRA", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, cal));
    }

    [Theory]
    [InlineData(0, 100, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(79.5, 100, 80)]
    [InlineData(79.4, 100, 79)]
    [InlineData(150, 100, 150)]
    public void Percent_IsRoundedOnce(double used, double limit, int expected)
    {
        Assert.Equal(expected, UsageLimits.Percent(used, limit));
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(79, "ok")]
    [InlineData(80, "warn")]
    [InlineData(99, "warn")]
    [InlineData(100, "crit")]
    public void Level_Thresholds(int pct, string level)
    {
        Assert.Equal(level, UsageLimits.Level(pct));
    }

    [Theory]
    [InlineData(false, new[] { 10, 20, 30, 40 }, "idle")]
    [InlineData(true, new[] { 10, 20, 30, 40 }, "running")]
    [InlineData(true, new[] { 10, 20, 30, 85 }, "near")]
    [InlineData(false, new[] { 100, 0, 0, 0 }, "limit")]
    [InlineData(false, new int[0], "idle")]
    public void Status_TakesTheWorstBar(bool running, int[] percents, string expected)
    {
        Assert.Equal(expected, UsageLimits.Status(running, percents));
    }

    [Fact]
    public void OldConfigWithoutQuotaFields_LoadsWithAgyOnAndNoCalibration_AndLegacyLimitsRoundTrip()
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
            { "Id": "acc2", "DisplayName": "Acc2", "Subtitle": "", "AccentHex": "#38BDF8", "IsDefaultProfile": false, "RootPath": "{{root}}", "Steps5hLimit": 150 }
          ]
        }
        """);

        var svc = new ProfileDiscoveryService();
        var config = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe");
        Assert.True(config.ReadQuotaWithAgy);
        Assert.Empty(config.QuotaCalibration);
        var acc2 = config.Profiles.Single(p => p.Id == "acc2");
        Assert.Equal(150, acc2.Steps5hLimit);          // kept as written, though ignored
        Assert.Null(acc2.Steps7dLimit);

        config.QuotaCalibration["PRO|gemini|weekly"] = 60_000_000;
        svc.Save(configPath, config);
        var again = svc.LoadOrInitialize(configPath, profilesDir, @"C:\Fake\Antigravity.exe");
        Assert.Equal(150, again.Profiles.Single(p => p.Id == "acc2").Steps5hLimit);
        Assert.Equal(60_000_000, again.QuotaCalibration["PRO|gemini|weekly"]);
    }
}
