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
    int ResetMinutes);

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
    IReadOnlyList<AccountState> Accounts);
