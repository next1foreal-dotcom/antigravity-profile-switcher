namespace AntigravitySwitcher.Core.Models;

/// <summary>One account row as sent to ui.html (serialized camelCase).</summary>
public sealed record AccountState(
    string Id,
    string DisplayName,
    string RawSubtitle,
    string Initials,
    string AccentHex,
    string RootPath,
    bool IsDefaultProfile,
    bool IsRunning,
    bool IsSoleActive,
    bool IsAuthenticated,
    bool IsSharedChats,
    IReadOnlyList<int> Pids,
    string TierBadge,
    string TierOverride,
    int Turns5h,
    int Steps5h,
    long Tokens5h,
    long Tokens24h,
    double LoadPercent5h,
    int ResetMinutes,
    int Steps7d = 0,
    long Tokens7d = 0,
    int Limit5h = 0,
    int Limit7d = 0,
    int Pct5h = 0,
    int Pct7d = 0,
    string Level5h = "ok",
    string Level7d = "ok",
    string UsageStatus = "idle",
    int? Limit5hOverride = null,
    int? Limit7dOverride = null,
    uint AvatarSeed = 0,
    int Falloff7dMinutes = 0,
    int Falloff7dPct = 0);

/// <summary>
/// The full "state" payload for ui.html. Carries no pre-formatted UI text: the footer is a
/// <see cref="StatusMessage"/> key and the reset time is whole minutes, so the page can render
/// either language.
/// </summary>
public sealed record DashboardState(
    string LogoDataUri,
    IReadOnlyList<string> ActiveNames,
    bool HasActiveSession,
    bool IsBusy,
    string? BusyProfileId,
    bool HideDefaultProfile,
    long ActiveContextTokens,
    double ContextBudgetPercent,
    double ActiveCacheHitPercent,
    long TotalTokens24h,
    int TotalTurns24h,
    StatusMessage? Status,
    UiPreferencesState Prefs,
    IReadOnlyList<AccountState> Accounts,
    UsageLimitDefaults? LimitDefaults = null);

/// <summary>Tier defaults for the estimated limits, so the edit form can show "Default N" without its own copy.</summary>
public sealed record UsageLimitDefaults(int Pro5h, int Pro7d, int Ultra5h, int Ultra7d);
