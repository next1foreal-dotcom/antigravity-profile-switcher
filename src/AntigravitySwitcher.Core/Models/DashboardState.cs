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
    // Highest 5h quota bar of the two groups, in percent (old name kept: it is part of the page payload).
    double LoadPercent5h,
    int ResetMinutes,
    int Steps7d = 0,
    long Tokens7d = 0,
    string UsageStatus = "idle",
    uint AvatarSeed = 0,
    IReadOnlyList<GroupQuotaState>? Quota = null,
    // AGS-7: this account's own agy sign-in: "none" (not connected or not checked yet), "connected", "mismatch" (agy is
    // signed in as a different account), "error" (the check failed), "unavailable" (no folder of its own: primary profile).
    string OfficialLink = "none");

/// <summary>
/// One model group of one account row: Claude/GPT first, then Gemini. Percentages arrive rounded and graded
/// (UsageLimits), resets as whole minutes (0 = no open window), so the page only renders. Official = Google's own
/// number read with agy; otherwise this app's estimate. OfficialAge*Minutes = how long ago Google's number was read
/// (-1 when the bar is an estimate): an official bar is that number plus this app's estimate of use since.
/// </summary>
public sealed record GroupQuotaState(
    string Group,
    int Pct5h,
    string Level5h,
    int Reset5hMinutes,
    bool Disabled5h,
    bool Official5h,
    int Pct7d,
    string Level7d,
    int Reset7dMinutes,
    bool Official7d,
    int OfficialAge5hMinutes = -1,
    int OfficialAge7dMinutes = -1);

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
    bool ReadQuotaWithAgy = true);
