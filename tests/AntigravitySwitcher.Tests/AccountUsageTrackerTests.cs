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
}
