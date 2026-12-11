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
    UiPreferencesState Preferences,
    bool ReadQuotaWithAgy = true,
    Func<AccountProfile, OfficialLink>? GetOfficialLink = null);

public static class DashboardStateBuilder
{
    public static DashboardState Build(DashboardInputs input)
    {
        bool IsRunning(AccountProfile p) =>
            input.RunningPids.TryGetValue(p.Id, out var pids) && pids.Count > 0;

        int runningCount = input.Profiles.Count(IsRunning);

        // Privacy mode: everything that names an account leaves the host already masked (see PrivacyMask).
        bool privacy = input.Preferences.PrivacyMode;
        string Id(string id) => privacy ? PrivacyMask.AliasId(id) : id;
        string Name(string name) => privacy ? PrivacyMask.MaskName(name) : name;

        var accounts = input.Profiles.Select(p =>
        {
            input.RunningPids.TryGetValue(p.Id, out var pids);
            bool running = pids is { Count: > 0 };
            var m = input.Usage.ByProfileId[p.Id];
            var quota = (m.Quota ?? Array.Empty<GroupQuota>()).Select(ToState).ToList();
            var percents = quota.SelectMany(q => new[] { q.Pct5h, q.Pct7d }).ToArray();
            return new AccountState(
                Id: Id(p.Id),
                DisplayName: Name(p.DisplayName),
                RawSubtitle: privacy ? PrivacyMask.MaskSubtitle(p.Subtitle, input.Profiles) : p.Subtitle,
                Initials: privacy ? PrivacyMask.Initials : p.Initials,
                AccentHex: p.AccentHex,
                RootPath: privacy ? string.Empty : p.RootPath,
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
                // the pill judges the group the user is about to hit: the worst of the four bars
                UsageStatus: UsageLimits.Status(running, percents),
                // only the colour slot (0..4), not the full hash of the real id (AGS-4-CR1 N3)
                AvatarSeed: PrivacyMask.AvatarSlot(p.Id),
                Quota: quota,
                OfficialLink: LinkText(input.GetOfficialLink?.Invoke(p) ?? (p.IsDefaultProfile ? Services.OfficialLink.Unavailable : Services.OfficialLink.Unknown)));
        }).ToList();

        bool hasActiveSession = input.Profiles.Any(IsRunning);

        return new DashboardState(
            LogoDataUri: input.LogoDataUri,
            ActiveNames: input.Profiles.Where(IsRunning).Select(p => Name(p.DisplayName)).ToList(),
            HasActiveSession: hasActiveSession,
            IsBusy: input.IsBusy,
            BusyProfileId: input.BusyProfileId == null ? null : Id(input.BusyProfileId),
            HideDefaultProfile: input.HideDefaultProfile,
            // The usage ledger keeps the last session's context after Antigravity exits; only a running
            // instance has a live context, so the card shows its empty state instead of stale numbers.
            ActiveContextTokens: hasActiveSession ? input.Usage.ActiveContextTokens : 0,
            ContextBudgetPercent: hasActiveSession ? input.Usage.ActiveContextBudgetPercent : 0,
            ActiveCacheHitPercent: input.Usage.ActiveCacheHitPercent,
            TotalTokens24h: input.Usage.TotalTokens24h,
            TotalTurns24h: input.Usage.TotalTurns24h,
            Status: privacy ? MaskStatus(input.Status, input.Profiles) : input.Status,
            Prefs: input.Preferences,
            Accounts: accounts,
            ReadQuotaWithAgy: input.ReadQuotaWithAgy);
    }

    /// <summary>The page's names for <see cref="Services.OfficialLink"/>; not-checked-yet reads as not connected.</summary>
    public static string LinkText(OfficialLink link) => link switch
    {
        Services.OfficialLink.Connected => "connected",
        Services.OfficialLink.Mismatch => "mismatch",
        Services.OfficialLink.Error => "error",
        Services.OfficialLink.Unavailable => "unavailable",
        _ => "none",
    };

    private static GroupQuotaState ToState(GroupQuota q) => new(
        Group: q.Group == QuotaGroup.ClaudeGpt ? "claudeGpt" : "gemini",
        Pct5h: q.FiveHour.Percent,
        Level5h: q.FiveHour.Level,
        Reset5hMinutes: UiLocalization.ToResetMinutes(q.FiveHour.ResetIn),
        Disabled5h: q.FiveHour.Disabled,
        Official5h: q.FiveHour.Official,
        Pct7d: q.Weekly.Percent,
        Level7d: q.Weekly.Level,
        Reset7dMinutes: UiLocalization.ToResetMinutes(q.Weekly.ResetIn),
        Official7d: q.Weekly.Official,
        OfficialAge5hMinutes: AgeMinutes(q.FiveHour),
        OfficialAge7dMinutes: AgeMinutes(q.Weekly));

    // the age is already rounded to whole minutes where the bar is built (AccountUsageTracker), so the page's
    // "official as of HH:MM" does not lag the real read
    private static int AgeMinutes(QuotaBar bar) =>
        bar is { Official: true, OfficialAge: { } age } ? (int)Math.Round(age.TotalMinutes, MidpointRounding.AwayFromZero) : -1;

    /// <summary>The footer keeps its key and tone; "n" is always an account name, other args are free text.</summary>
    private static StatusMessage? MaskStatus(StatusMessage? status, IReadOnlyList<AccountProfile> profiles)
    {
        if (status == null)
            return null;
        var args = status.Args.ToDictionary(
            kv => kv.Key,
            kv => kv.Key == "n" ? PrivacyMask.MaskName(kv.Value) : PrivacyMask.MaskText(kv.Value, profiles));
        return status with { Args = args };
    }
}
