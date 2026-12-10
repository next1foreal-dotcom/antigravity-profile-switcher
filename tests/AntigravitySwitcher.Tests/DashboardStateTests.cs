using System.Text.Json;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class DashboardStateTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public void Rows_CarryBothWindows_RoundedPercents_LevelsAndStatus()
    {
        var a = AccountProfile.CreateIsolated("a", "A", "", "#38BDF8", @"C:\Vault\A");
        var b = AccountProfile.CreateIsolated("b", "B", "", "#38BDF8", @"C:\Vault\B");
        b.Steps5hLimit = 50;
        var metrics = new Dictionary<string, AccountUsageMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new("a", "PRO", 3, 95, 1, 1, 1, 0, TimeSpan.FromMinutes(30), Steps7d: 300, Tokens7d: 9, Limit5h: 119, Limit7d: 720),
            ["b"] = new("b", "PRO", 0, 0, 0, 0, 0, 0, null, Steps7d: 730, Tokens7d: 5, Limit5h: 50, Limit7d: 720),
        };
        var running = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase) { ["a"] = new() { 1 } };
        var state = DashboardStateBuilder.Build(new DashboardInputs(
            new[] { a, b }, running, new UsageSnapshot(metrics, 0, 0, 0, 0, 0), _ => true, _ => true, _ => null,
            "", false, null, false, null, new UiPreferencesState("system", "system", "en")));

        var ra = state.Accounts.Single(x => x.Id == "a");
        Assert.Equal(80, ra.Pct5h);          // 95/119 = 79.8 -> 80
        Assert.Equal("warn", ra.Level5h);
        Assert.Equal(42, ra.Pct7d);          // 300/720 = 41.7 -> 42
        Assert.Equal("ok", ra.Level7d);
        Assert.Equal("near", ra.UsageStatus);
        Assert.Equal(300, ra.Steps7d);
        Assert.Null(ra.Limit5hOverride);

        var rb = state.Accounts.Single(x => x.Id == "b");
        Assert.Equal(101, rb.Pct7d);
        Assert.Equal("crit", rb.Level7d);
        Assert.Equal("limit", rb.UsageStatus);
        Assert.Equal(50, rb.Limit5hOverride);
        Assert.Equal(50, rb.Limit5h);
    }

    private static DashboardState BuildSample(StatusMessage? status, bool acc2Running = true)
    {
        var primary = AccountProfile.CreateDefault();
        var acc2 = AccountProfile.CreateIsolated("acc2", "Acc2", "Isolated Vault (Acc2)", "#38BDF8", @"C:\Vault\Acc2");
        var profiles = new[] { primary, acc2 };

        var metrics = new Dictionary<string, AccountUsageMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            [primary.Id] = new(primary.Id, "PRO", 0, 0, 0, 0, 0, 0, null),
            [acc2.Id] = new(acc2.Id, "ULTRA", 4, 30, 120_000, 4_000, 300_000, 12.5, TimeSpan.FromMinutes(134.5)),
        };
        var snapshot = new UsageSnapshot(metrics, 300_000, 4, 90_000, 30, 71);
        var running = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        if (acc2Running)
            running[acc2.Id] = new() { 4242 };

        return DashboardStateBuilder.Build(new DashboardInputs(
            Profiles: profiles,
            RunningPids: running,
            Usage: snapshot,
            IsAuthenticated: _ => true,
            IsSharedChats: _ => true,
            GetTierOverride: _ => null,
            LogoDataUri: "data:,",
            IsBusy: false,
            BusyProfileId: null,
            HideDefaultProfile: false,
            Status: status,
            Preferences: new UiPreferencesState("system", "dark", "zh")));
    }

    [Fact]
    public void SerializedState_CarriesStatusKeyArgsAndTone_NotPreformattedEnglish()
    {
        var state = BuildSample(StatusMessage.Switching("Acc2"));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(state, CamelCase));
        var root = doc.RootElement;

        Assert.False(root.TryGetProperty("footerText", out _));
        Assert.False(root.TryGetProperty("footerColor", out _));

        var status = root.GetProperty("status");
        Assert.Equal("st_switching", status.GetProperty("key").GetString());
        Assert.Equal("busy", status.GetProperty("tone").GetString());
        Assert.Equal("Acc2", status.GetProperty("args").GetProperty("n").GetString());

        var prefs = root.GetProperty("prefs");
        Assert.Equal("system", prefs.GetProperty("language").GetString());
        Assert.Equal("dark", prefs.GetProperty("theme").GetString());
        Assert.Equal("zh", prefs.GetProperty("resolvedLanguage").GetString());
    }

    [Fact]
    public void SerializedAccount_UsesResetMinutesAndPids_InsteadOfEnglishLabels()
    {
        var state = BuildSample(null);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(state, CamelCase));
        var root = doc.RootElement;

        Assert.Equal(JsonValueKind.Null, root.GetProperty("status").ValueKind);

        var acc2 = root.GetProperty("accounts")[1];
        Assert.False(acc2.TryGetProperty("resetLabel", out _));
        Assert.False(acc2.TryGetProperty("subtitleLine", out _));
        Assert.Equal(134, acc2.GetProperty("resetMinutes").GetInt32());
        Assert.Equal(4242, acc2.GetProperty("pids")[0].GetInt32());
        Assert.True(acc2.GetProperty("isRunning").GetBoolean());
        Assert.True(acc2.GetProperty("isSoleActive").GetBoolean());
        Assert.Equal("ULTRA", acc2.GetProperty("tierBadge").GetString());
        Assert.Equal("Isolated Vault (Acc2)", acc2.GetProperty("rawSubtitle").GetString());

        var primary = root.GetProperty("accounts")[0];
        Assert.Equal(0, primary.GetProperty("resetMinutes").GetInt32());
        Assert.Equal(0, primary.GetProperty("pids").GetArrayLength());
        Assert.Equal("Acc2", root.GetProperty("activeNames")[0].GetString());
    }

    [Fact]
    public void ContextCard_CarriesLiveSessionValues_WhenAnInstanceIsRunning()
    {
        var state = BuildSample(null, acc2Running: true);

        Assert.True(state.HasActiveSession);
        Assert.Equal(90_000, state.ActiveContextTokens);
        Assert.Equal(30, state.ContextBudgetPercent);
    }

    [Fact]
    public void ContextCard_DropsLastSessionLeftovers_WhenNothingIsRunning()
    {
        // The usage snapshot still holds the last session's context (90K tok / 30%),
        // but with no Antigravity instance running the card must not present it as live.
        var state = BuildSample(null, acc2Running: false);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(state, CamelCase));
        var root = doc.RootElement;

        Assert.False(root.GetProperty("hasActiveSession").GetBoolean());
        Assert.Equal(0, root.GetProperty("activeContextTokens").GetInt64());
        Assert.Equal(0, root.GetProperty("contextBudgetPercent").GetDouble());
        Assert.Equal(0, root.GetProperty("activeNames").GetArrayLength());
    }

    [Fact]
    public void EditingAnAccount_ReportsUpdated_NotTheCreateWording()
    {
        var updated = StatusMessage.Updated("Work");
        Assert.Equal("st_updated", updated.Key);
        Assert.Equal("ok", updated.Tone);
        Assert.NotEqual(StatusMessage.Created("Work").Key, updated.Key);
        Assert.Contains("st_updated", StatusMessage.AllKeys);
    }

    [Fact]
    public void EveryStatusFactory_UsesARegisteredKeyAndKnownTone()
    {
        var all = new[]
        {
            StatusMessage.Refreshed(),
            StatusMessage.Closing("A"), StatusMessage.Closed("A"),
            StatusMessage.ResettingSignIn(), StatusMessage.SignInReopened(),
            StatusMessage.Removing(deleteDisk: true), StatusMessage.Removing(deleteDisk: false),
            StatusMessage.HidPrimary(), StatusMessage.Removed(deleteDisk: true), StatusMessage.Removed(deleteDisk: false),
            StatusMessage.RestoredPrimary(),
            StatusMessage.OpenedForSignIn("A"), StatusMessage.Created("A"),
            StatusMessage.UpdatingShare("A"), StatusMessage.Updated("A"),
            StatusMessage.Switching("A"), StatusMessage.Active("A"),
            StatusMessage.SwitchError("boom"), StatusMessage.ActionError("boom"),
            StatusMessage.NameIsMask(),
        };

        var tones = new[] { "busy", "ok", "attention", "error", "info", "neutral" };
        foreach (var msg in all)
        {
            Assert.Contains(msg.Key, StatusMessage.AllKeys);
            Assert.Contains(msg.Tone, tones);
        }
        Assert.Equal(StatusMessage.AllKeys.Count, all.Select(m => m.Key).Distinct().Count());
    }
}
