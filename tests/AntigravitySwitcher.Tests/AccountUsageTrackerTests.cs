using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class AccountUsageTrackerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeHome;
    private readonly string _ledgerPath;

    public AccountUsageTrackerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgUsageTests_" + Guid.NewGuid().ToString("N"));
        _fakeHome = Path.Combine(_tempRoot, "UserHome");
        _ledgerPath = Path.Combine(_tempRoot, "usage-ledger.json");
        Directory.CreateDirectory(_fakeHome);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void ComputeUsage_AttributesTranscriptStepsToActiveAccountIntervals_AndTracksContext()
    {
        var profiles = new List<AccountProfile>
        {
            new() { Id = "default", DisplayName = "GMN ultra", IsDefaultProfile = true },
            AccountProfile.CreateIsolated("acc2", "roya green ultra", "", "#38BDF8", Path.Combine(_tempRoot, "Acc2")),
            AccountProfile.CreateIsolated("acc3", "tisha pro", "", "#10B981", Path.Combine(_tempRoot, "Acc3")),
        };

        var now = new DateTime(2026, 11, 17, 21, 0, 0, DateTimeKind.Utc);
        var tracker = new AccountUsageTracker(_ledgerPath, _fakeHome);

        // Record that default was active 20:00..20:30, and acc2 was active 20:31..21:00
        tracker.RecordActiveHeartbeat(new[] { "default" }, now.AddMinutes(-55));
        tracker.RecordActiveHeartbeat(new[] { "default" }, now.AddMinutes(-31));
        tracker.RecordActiveHeartbeat(new[] { "acc2" }, now.AddMinutes(-28));
        tracker.RecordActiveHeartbeat(new[] { "acc2" }, now.AddMinutes(-2));

        // Write a realistic transcript.jsonl in shared brain folder
        var logDir = Path.Combine(_fakeHome, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        var transcriptFile = Path.Combine(logDir, "transcript.jsonl");
        File.WriteAllLines(transcriptFile, new[]
        {
            "{\"step_index\":0,\"type\":\"USER_INPUT\",\"created_at\":\"2026-11-17T20:10:00Z\"}",
            "{\"step_index\":1,\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-11-17T20:10:05Z\",\"input_tokens\":20000,\"cache_read_tokens\":5000,\"output_tokens\":800}",
            "{\"step_index\":2,\"type\":\"USER_INPUT\",\"created_at\":\"2026-11-17T20:40:00Z\"}",
            "{\"step_index\":3,\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-11-17T20:40:10Z\",\"input_tokens\":10000,\"cache_read_tokens\":80000,\"output_tokens\":1200}",
        });

        var snapshot = tracker.ComputeSnapshot(profiles, now);

        var defStats = snapshot.ByProfileId["default"];
        var acc2Stats = snapshot.ByProfileId["acc2"];
        var acc3Stats = snapshot.ByProfileId["acc3"];

        Assert.Equal("ULTRA", defStats.TierBadge);
        Assert.Equal("PRO", acc3Stats.TierBadge);

        Assert.Equal(1, defStats.Turns5h);
        Assert.Equal(1, defStats.Steps5h);
        Assert.Equal(25800, defStats.Tokens5h);

        Assert.Equal(1, acc2Stats.Turns5h);
        Assert.Equal(1, acc2Stats.Steps5h);
        Assert.Equal(91200, acc2Stats.Tokens5h);

        // Latest context size = 10000 + 80000 + 1200 = 91200
        Assert.Equal(91200, snapshot.ActiveContextTokens);
        Assert.True(snapshot.ActiveContextBudgetPercent > 30.0);
    }

    [Fact]
    public void LegacyLedgerWithCooldownField_LoadsAndKeepsIntervalsAndTierOverrides()
    {
        // Ledger written by older builds, which persisted a per-account cooldown map.
        File.WriteAllText(_ledgerPath, """
        {
          "Intervals": [
            {
              "ProfileId": "acc2",
              "StartUtc": "2026-11-17T20:30:00Z",
              "EndUtc": "2026-11-17T20:58:00Z"
            }
          ],
          "CooldownUntilUtc": {
            "acc2": "2026-11-18T02:00:00Z"
          },
          "TierOverrides": {
            "acc2": "ULTRA"
          }
        }
        """);

        var logDir = Path.Combine(_fakeHome, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), new[]
        {
            "{\"step_index\":0,\"type\":\"USER_INPUT\",\"created_at\":\"2026-11-17T20:40:00Z\"}",
            "{\"step_index\":1,\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"2026-11-17T20:40:10Z\",\"input_tokens\":1000,\"cache_read_tokens\":0,\"output_tokens\":200}",
        });

        var profiles = new List<AccountProfile>
        {
            new() { Id = "default", DisplayName = "Main", IsDefaultProfile = true },
            AccountProfile.CreateIsolated("acc2", "Acc2", "", "#38BDF8", Path.Combine(_tempRoot, "Acc2")),
        };
        var now = new DateTime(2026, 11, 17, 21, 0, 0, DateTimeKind.Utc);

        var tracker = new AccountUsageTracker(_ledgerPath, _fakeHome);

        // Data that sits next to the obsolete field must survive the load.
        Assert.Equal("ULTRA", tracker.GetTierOverride("acc2"));
        var snapshot = tracker.ComputeSnapshot(profiles, now);
        Assert.Equal("ULTRA", snapshot.ByProfileId["acc2"].TierBadge);
        Assert.Equal(1, snapshot.ByProfileId["acc2"].Steps5h);
        Assert.Equal(0, snapshot.ByProfileId["default"].Steps5h);

        // Re-saving drops the obsolete field instead of carrying it forward.
        tracker.SaveLedger(now);
        var rewritten = File.ReadAllText(_ledgerPath);
        Assert.DoesNotContain("CooldownUntilUtc", rewritten);
        Assert.Contains("TierOverrides", rewritten);
    }

    [Fact]
    public void ComputeUsage_CountsTheLastSevenDays_AndIgnoresLegacyCallLimits()
    {
        var now = new DateTime(2026, 11, 17, 21, 0, 0, DateTimeKind.Utc);
        var profiles = new List<AccountProfile>
        {
            new() { Id = "default", DisplayName = "Main ultra", IsDefaultProfile = true },
            new() { Id = "custom", DisplayName = "Custom pro", IsDefaultProfile = false, RootPath = Path.Combine(_tempRoot, "Custom"), Steps5hLimit = 1, Steps7dLimit = 1 },
        };
        var tracker = new AccountUsageTracker(_ledgerPath, _fakeHome);
        // custom was active 3 days ago; default owns everything else
        tracker.RecordActiveHeartbeat(new[] { "custom" }, now.AddDays(-3).AddMinutes(-20));
        tracker.RecordActiveHeartbeat(new[] { "custom" }, now.AddDays(-3).AddMinutes(10));

        string Step(DateTime t, int inTok) =>
            $"{{\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"{t:yyyy-MM-ddTHH:mm:ssZ}\",\"input_tokens\":{inTok},\"cache_read_tokens\":0,\"output_tokens\":0}}";
        var logDir = Path.Combine(_fakeHome, ".gemini", "antigravity", "brain", "conv-7", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), new[]
        {
            Step(now.AddDays(-8), 1),            // outside 7d
            Step(now.AddDays(-6), 10),           // default, 7d only
            Step(now.AddDays(-3), 100),          // custom, 7d only
            Step(now.AddDays(-3).AddMinutes(5), 100),
            Step(now.AddHours(-30), 1000),       // default, 7d only (older than 24h)
            Step(now.AddHours(-2), 10000),       // default, 5h + 24h + 7d
        });

        var snap = tracker.ComputeSnapshot(profiles, now);
        var def = snap.ByProfileId["default"];
        var cus = snap.ByProfileId["custom"];

        Assert.Equal(1, def.Steps5h);
        Assert.Equal(3, def.Steps7d);
        Assert.Equal(11010, def.Tokens7d);
        Assert.Equal(10000, def.Tokens24h);
        // default (Ultra) used 10,000 cost units of Gemini 2 h ago: a 5h window is open, against the Ultra seed
        var defGem = def.Quota!.Single(q => q.Group == QuotaGroup.Gemini);
        Assert.Equal(TimeSpan.FromHours(3), defGem.FiveHour.ResetIn);
        Assert.False(defGem.FiveHour.Official);

        Assert.Equal(0, cus.Steps5h);
        Assert.Equal(2, cus.Steps7d);
        Assert.Equal(200, cus.Tokens7d);
        // legacy per-account call limits (1 call) are ignored: 200 cost units is ~0% of a Pro weekly limit
        var cusGem = cus.Quota!.Single(q => q.Group == QuotaGroup.Gemini);
        Assert.Equal(0, cusGem.Weekly.Percent);
        Assert.Equal(0, cusGem.FiveHour.Percent);
        Assert.Equal(10000, snap.TotalTokens24h);
    }
}
