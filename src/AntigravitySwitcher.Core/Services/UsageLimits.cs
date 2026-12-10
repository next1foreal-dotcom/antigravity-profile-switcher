namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// Estimated model-call allowances used to turn locally counted steps into a percentage.
/// Every number here is an ESTIMATE derived from this PC's Antigravity logs; nothing is read from Google.
/// The app never calls any quota API (Google asked tools to stop doing that), so the user can override
/// both limits per account in the edit form.
/// </summary>
public static class UsageLimits
{
    /// <summary>Estimated model calls per rolling 5 hours on a Pro plan.</summary>
    public const int ProSteps5h = 120;
    /// <summary>Estimated model calls per rolling 5 hours on an Ultra plan.</summary>
    public const int UltraSteps5h = 350;
    /// <summary>
    /// Estimate: the 7-day allowance is taken as 16 full 5-hour windows (Pro 1920, Ultra 5600 model calls).
    /// Calibrated on real local logs (2026-12-10): four Pro accounts logged about 1,200-1,800 calls each in
    /// 7 days (5,911 in total) while still in use, so a lower figure (6 windows = 720 was tried first) showed
    /// most accounts at 170-250% "over" a limit they had evidently not hit. 16 windows keeps the busiest
    /// observed account just under the estimate. Still a guess, not Google's number; users can override it.
    /// </summary>
    public const int WeeklyWindowsEstimate = 16;
    /// <summary>Upper bound for a typed-in limit, so a stray extra digit cannot make every bar read 0%.</summary>
    public const int MaxCustom = 100_000;

    public const int WarnAtPercent = 80;
    public const int LimitAtPercent = 100;

    public static int DefaultSteps5h(string? tier) =>
        string.Equals(tier?.Trim(), "ULTRA", StringComparison.OrdinalIgnoreCase) ? UltraSteps5h : ProSteps5h;

    public static int DefaultSteps7d(string? tier) => DefaultSteps5h(tier) * WeeklyWindowsEstimate;

    public static (int Steps5h, int Steps7d) Resolve(string? tier, int? custom5h, int? custom7d) =>
        (custom5h is > 0 ? Math.Min(custom5h.Value, MaxCustom) : DefaultSteps5h(tier),
         custom7d is > 0 ? Math.Min(custom7d.Value, MaxCustom) : DefaultSteps7d(tier));

    /// <summary>Form text to a stored override: a positive whole number, else null (= use the default).</summary>
    public static int? ParseCustom(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t) || !t.All(char.IsAsciiDigit)) return null;
        if (!long.TryParse(t, out var v) || v <= 0) return null;
        return (int)Math.Min(v, MaxCustom);
    }

    /// <summary>Rounded once here; level and label are both read from this value so they never disagree.</summary>
    public static int Percent(int steps, int limit) =>
        limit <= 0 ? 0 : (int)Math.Round(steps * 100.0 / limit, MidpointRounding.AwayFromZero);

    public static string Level(int pct) => pct >= LimitAtPercent ? "crit" : pct >= WarnAtPercent ? "warn" : "ok";

    /// <summary>Row status pill: limit &gt; near &gt; running &gt; idle, judged on the tighter of the two windows.</summary>
    public static string Status(bool isRunning, int pct5h, int pct7d)
    {
        var worst = Math.Max(pct5h, pct7d);
        if (worst >= LimitAtPercent) return "limit";
        if (worst >= WarnAtPercent) return "near";
        return isRunning ? "running" : "idle";
    }

    /// <summary>
    /// Calls that leave the 7-day window together: everything within this span after the oldest call in the
    /// window. One 5-hour window, the unit the 7-day estimate is built from (16 of them). A single call is about
    /// 0.05% of a Pro week, so "when the oldest call leaves" alone would almost never move the bar.
    /// </summary>
    public static readonly TimeSpan FalloffBatch = TimeSpan.FromHours(5);

    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>
    /// Rolling 7-day falloff, the 7-day twin of the 5-hour reset time: when the oldest batch of calls has slid out
    /// of the window, and what the bar reads then. Counts a call while it is at most 7 days old (same as
    /// AccountUsageTracker), so a batch is gone once its last call is 7 days old; <see cref="RollingFalloff.In"/>
    /// is that moment minus now (zero when it is leaving right now). Null when the window holds no calls.
    /// Local estimate only: Google's own weekly reset is not known to the app.
    /// </summary>
    public static RollingFalloff? Falloff7d(IReadOnlyList<DateTime> stepTimesUtc, DateTime nowUtc, int limit7d)
    {
        var cutoff = nowUtc - Week;
        var inWindow = stepTimesUtc.Where(t => t >= cutoff).ToList();
        if (inWindow.Count == 0)
            return null;

        var oldest = inWindow.Min();
        var batchEnd = inWindow.Where(t => t <= oldest + FalloffBatch).Max();
        var remaining = inWindow.Count(t => t > batchEnd);
        var leaves = batchEnd + Week;
        return new RollingFalloff(leaves > nowUtc ? leaves - nowUtc : TimeSpan.Zero, Percent(remaining, limit7d));
    }
}

/// <summary>When the oldest batch of calls leaves the rolling 7-day window, and the percentage after that.</summary>
public sealed record RollingFalloff(TimeSpan In, int PercentAfter);
