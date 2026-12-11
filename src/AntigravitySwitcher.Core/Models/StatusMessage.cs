namespace AntigravitySwitcher.Core.Models;

/// <summary>
/// Footer status sent to the page as a translation key + arguments + semantic tone.
/// The page owns the wording (zh / en) and maps the tone to a colour token.
/// Tones: busy, ok, attention, error, info, neutral.
/// </summary>
public sealed record StatusMessage(string Key, IReadOnlyDictionary<string, string> Args, string Tone)
{
    public const string ToneBusy = "busy";
    public const string ToneOk = "ok";
    public const string ToneAttention = "attention";
    public const string ToneError = "error";
    public const string ToneInfo = "info";
    public const string ToneNeutral = "neutral";

    public static readonly IReadOnlyList<string> AllKeys = new[]
    {
        "st_refreshed",
        "st_closing", "st_closed",
        "st_resettingSignIn", "st_signInReopened",
        "st_removingDisk", "st_removingList",
        "st_hidPrimary", "st_removedDisk", "st_removedList",
        "st_restoredPrimary",
        "st_openedForSignIn", "st_created",
        "st_updatingShare", "st_updated",
        "st_switching", "st_active",
        "st_switchError", "st_actionError",
        "st_nameIsMask",
        "st_connectOpened", "st_connectAlreadyOpen", "st_connectUnavailable",
        "st_connectOpening", "st_connectFailed",
        "st_refreshedOfficial", "st_refreshedFloor", "st_refreshedFloorJustNow", "st_refreshedReadFailed",
    };

    private static StatusMessage Of(string key, string tone, params (string Name, string Value)[] args) =>
        new(key, args.ToDictionary(a => a.Name, a => a.Value), tone);

    public static StatusMessage Refreshed() => Of("st_refreshed", ToneInfo);
    public static StatusMessage Closing(string name) => Of("st_closing", ToneBusy, ("n", name));
    public static StatusMessage Closed(string name) => Of("st_closed", ToneNeutral, ("n", name));
    public static StatusMessage ResettingSignIn() => Of("st_resettingSignIn", ToneBusy);
    public static StatusMessage SignInReopened() => Of("st_signInReopened", ToneAttention);
    public static StatusMessage Removing(bool deleteDisk) => Of(deleteDisk ? "st_removingDisk" : "st_removingList", ToneBusy);
    public static StatusMessage HidPrimary() => Of("st_hidPrimary", ToneNeutral);
    public static StatusMessage Removed(bool deleteDisk) => Of(deleteDisk ? "st_removedDisk" : "st_removedList", ToneNeutral);
    public static StatusMessage RestoredPrimary() => Of("st_restoredPrimary", ToneOk);
    public static StatusMessage OpenedForSignIn(string name) => Of("st_openedForSignIn", ToneAttention, ("n", name));
    public static StatusMessage Created(string name) => Of("st_created", ToneOk, ("n", name));
    public static StatusMessage UpdatingShare(string name) => Of("st_updatingShare", ToneBusy, ("n", name));
    // Edit flow only; new accounts report Created / OpenedForSignIn.
    public static StatusMessage Updated(string name) => Of("st_updated", ToneOk, ("n", name));
    public static StatusMessage Switching(string name) => Of("st_switching", ToneBusy, ("n", name));
    public static StatusMessage Active(string name) => Of("st_active", ToneOk, ("n", name));
    public static StatusMessage SwitchError(string detail) => Of("st_switchError", ToneError, ("msg", detail));
    // Add-account refused: the typed name is a mask (privacy mode), which must never become an account's name.
    public static StatusMessage NameIsMask() => Of("st_nameIsMask", ToneError);
    // AGS-7: the user's "Connect official quota" click opened agy's sign-in console for this account, or could not.
    public static StatusMessage ConnectOpened(string name) => Of("st_connectOpened", ToneAttention, ("n", name));
    public static StatusMessage ConnectAlreadyOpen() => Of("st_connectAlreadyOpen", ToneAttention);
    public static StatusMessage ConnectUnavailable() => Of("st_connectUnavailable", ToneError);
    public static StatusMessage ConnectOpening(string name) => Of("st_connectOpening", ToneAttention, ("n", name));
    public static StatusMessage ConnectFailed() => Of("st_connectFailed", ToneError);
    // AGS-8: what one refresh click came to, said after the click finished (the official reads it caused included).
    public static StatusMessage RefreshedOfficial() => Of("st_refreshedOfficial", ToneOk);
    public static StatusMessage RefreshedFloor(int minutes) => minutes < 1
        ? Of("st_refreshedFloorJustNow", ToneInfo)
        : Of("st_refreshedFloor", ToneInfo, ("m", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    public static StatusMessage RefreshedReadFailed() => Of("st_refreshedReadFailed", ToneAttention);

    /// <summary>The footer after a refresh click: read, floor, off / nothing connected (the plain line), failed or capped.</summary>
    public static StatusMessage ForRefresh(RefreshQuotaOutcome outcome) => outcome.Result switch
    {
        RefreshQuotaResult.Read => RefreshedOfficial(),
        RefreshQuotaResult.Floor => RefreshedFloor(outcome.MinutesSinceRead),
        RefreshQuotaResult.Failed or RefreshQuotaResult.TimedOut => RefreshedReadFailed(),
        _ => Refreshed(),   // off, or no account connected
    };

    public static StatusMessage ActionError(string detail) => Of("st_actionError", ToneError, ("msg", detail));
}
