using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public sealed record DashboardInputs(
    IReadOnlyList<AccountProfile> Profiles,
    IReadOnlyDictionary<string, List<int>> RunningPids,
    UsageSnapshot Usage,
    Func<AccountProfile, bool> IsAuthenticated,
    Func<AccountProfile, bool> IsSharedChats,
    Func<string, string?> GetTierOverride,
    string LogoDataUri,
    bool IsBusy,
    string? BusyProfileId,
    bool HideDefaultProfile,
    StatusMessage? Status,
    UiPreferencesState Preferences);

public static class DashboardStateBuilder
{
    public static DashboardState Build(DashboardInputs input)
    {
        bool IsRunning(AccountProfile p) =>
            input.RunningPids.TryGetValue(p.Id, out var pids) && pids.Count > 0;

        int runningCount = input.Profiles.Count(IsRunning);

        var accounts = input.Profiles.Select(p =>
        {
            input.RunningPids.TryGetValue(p.Id, out var pids);
            bool running = pids is { Count: > 0 };
            var m = input.Usage.ByProfileId[p.Id];
            int pct5h = UsageLimits.Percent(m.Steps5h, m.Limit5h);
            int pct7d = UsageLimits.Percent(m.Steps7d, m.Limit7d);
            return new AccountState(
                Id: p.Id,
                DisplayName: p.DisplayName,
                RawSubtitle: p.Subtitle,
                Initials: p.Initials,
                AccentHex: p.AccentHex,
                RootPath: p.RootPath,
                IsDefaultProfile: p.IsDefaultProfile,
                IsRunning: running,
                IsSoleActive: running && runningCount == 1,
                IsAuthenticated: input.IsAuthenticated(p),
                IsSharedChats: input.IsSharedChats(p),
                Pids: running ? pids!.ToArray() : Array.Empty<int>(),
                TierBadge: m.TierBadge,
                TierOverride: input.GetTierOverride(p.Id) ?? string.Empty,
                Turns5h: m.Turns5h,
                Steps5h: m.Steps5h,
                Tokens5h: m.Tokens5h,
                Tokens24h: m.Tokens24h,
                LoadPercent5h: m.LoadPercent5h,
                ResetMinutes: UiLocalization.ToResetMinutes(m.ResetIn),
                Steps7d: m.Steps7d,
                Tokens7d: m.Tokens7d,
                Limit5h: m.Limit5h,
                Limit7d: m.Limit7d,
                Pct5h: pct5h,
                Pct7d: pct7d,
                Level5h: UsageLimits.Level(pct5h),
                Level7d: UsageLimits.Level(pct7d),
                UsageStatus: UsageLimits.Status(running, pct5h, pct7d),
                Limit5hOverride: p.Steps5hLimit,
                Limit7dOverride: p.Steps7dLimit);
        }).ToList();

        bool hasActiveSession = input.Profiles.Any(IsRunning);

        return new DashboardState(
            LogoDataUri: input.LogoDataUri,
            ActiveNames: input.Profiles.Where(IsRunning).Select(p => p.DisplayName).ToList(),
            HasActiveSession: hasActiveSession,
            IsBusy: input.IsBusy,
            BusyProfileId: input.BusyProfileId,
            HideDefaultProfile: input.HideDefaultProfile,
            // The usage ledger keeps the last session's context after Antigravity exits; only a running
            // instance has a live context, so the card shows its empty state instead of stale numbers.
            ActiveContextTokens: hasActiveSession ? input.Usage.ActiveContextTokens : 0,
            ContextBudgetPercent: hasActiveSession ? input.Usage.ActiveContextBudgetPercent : 0,
            ActiveCacheHitPercent: input.Usage.ActiveCacheHitPercent,
            TotalTokens24h: input.Usage.TotalTokens24h,
            TotalTurns24h: input.Usage.TotalTurns24h,
            Status: input.Status,
            Prefs: input.Preferences,
            Accounts: accounts,
            LimitDefaults: new UsageLimitDefaults(
                UsageLimits.DefaultSteps5h("PRO"), UsageLimits.DefaultSteps7d("PRO"),
                UsageLimits.DefaultSteps5h("ULTRA"), UsageLimits.DefaultSteps7d("ULTRA")));
    }
}
