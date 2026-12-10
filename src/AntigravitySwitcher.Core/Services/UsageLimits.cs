namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// Google meters two model groups apart, each with a 5-hour and a weekly limit (from <c>agy usage --json</c>).
/// Claude/GPT is listed first everywhere because it is the group Fei uses most.
/// </summary>
public enum QuotaGroup { ClaudeGpt, Gemini }

/// <summary>The two fixed windows of each group: they start at first use and reset all at once.</summary>
public enum QuotaWindow { FiveHour, Weekly }

/// <summary>
/// The one place that decides which group a model belongs to. Rule: a model id that starts with "claude" or "gpt"
/// (case-insensitive, after trimming) is metered in the Claude/GPT group (Google's bucket ids <c>3p-*</c>);
/// everything else, i.e. gemini*, orchestrator*, placeholders, unknown or missing ids, is in the Gemini group.
/// Note: a response with an unknown or missing model is metered as Gemini. On this PC 19,002 of 41,044 responses have
/// no model field (docs/design/impl/ags6/seed-derivation.md), while the Gemini seed came from attributed data, so the
/// Gemini bars lean high (fill too early): the conservative side.
/// </summary>
public static class QuotaGroups
{
    public static readonly IReadOnlyList<QuotaGroup> DisplayOrder = new[] { QuotaGroup.ClaudeGpt, QuotaGroup.Gemini };

    public static QuotaGroup Classify(string? model)
    {
        var m = model?.Trim() ?? string.Empty;
        return m.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || m.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
            ? QuotaGroup.ClaudeGpt
            : QuotaGroup.Gemini;
    }

    public static string Key(QuotaGroup g) => g == QuotaGroup.ClaudeGpt ? "claude-gpt" : "gemini";

    public static string Key(QuotaWindow w) => w == QuotaWindow.FiveHour ? "5h" : "weekly";

    public static TimeSpan Duration(QuotaWindow w) => w == QuotaWindow.FiveHour ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);
}

/// <summary>
/// Estimated quota for the accounts agy is not signed into. Google uses quota in proportion to the cost of the
/// tokens, so usage is counted in "cost units" (<see cref="Cost"/>), inside fixed windows (<see cref="FixedWindows"/>),
/// against per-tier limits that start at the seeds below and are then calibrated against official readings
/// (<see cref="QuotaCalibration"/>). Every number here is an ESTIMATE; the UI keeps saying so.
/// </summary>
public static class UsageLimits
{
    /// <summary>Cost weight of one fresh input token (estimate).</summary>
    public const double InputTokenWeight = 1.0;
    /// <summary>Cost weight of one cache-read input token (estimate).</summary>
    public const double CacheReadTokenWeight = 0.1;
    /// <summary>Cost weight of one output token (estimate).</summary>
    public const double OutputTokenWeight = 5.0;

    /// <summary>Cost of one model response: input + 0.1 x cache read + 5 x output (an estimate of Google's weighting).</summary>
    public static double Cost(long inputTokens, long cacheReadTokens, long outputTokens) =>
        InputTokenWeight * Math.Max(0, inputTokens)
        + CacheReadTokenWeight * Math.Max(0, cacheReadTokens)
        + OutputTokenWeight * Math.Max(0, outputTokens);

    // ---- seed limits (cost units), used until a calibration exists for the tier/group/window ----
    //
    // Derived ONCE, at build time (2026-12-11), from this PC's transcripts plus the official `agy usage --json`
    // reading taken 2026-12-11 ~22:13Z for the account agy is signed into (a Pro account). Full derivation, with
    // numbers in and out: docs/design/impl/ags6/seed-derivation.md.
    //  - Gemini weekly: 4% left (0.0362), reset 2026-12-12T21:51:26Z, so the window opened 2026-12-05T21:51:26Z.
    //    Local cost of that account in that window = 56,417,495. Limit = 56,417,495 / (1 - 0.0362) = 58,536,517
    //    -> 58.5M. (Responses this PC could not attribute to any current profile add up to 22.8M in the same
    //    window; counting them would give 82.2M. The low end is used.)
    //  - Claude/GPT weekly: 0% left, reset 2026-12-12T20:21:20Z (window from 2026-12-05T20:21:20Z). Local cost in
    //    the window = 2,054,648. At 0% left the account was blocked, so the limit is about that cost (only a
    //    bound, not a measurement) -> 2.05M.
    //  - 5-hour limits: no official 5h data. Fei's screenshot of another Pro account showed Claude/GPT 5h at 0% left
    //    while weekly was at 50% left, so weekly ~= 2 x 5h: Claude/GPT 5h = 2.05M / 2 -> 1.03M. Gemini 5h uses the
    //    same ratio as an ASSUMPTION: 58.5M / 2 -> 29.3M (above the largest Gemini 5h window seen locally, 24.7M).
    //  - Ultra: no Ultra data at all. The old call-count estimate's Ultra/Pro ratio (350 / 120) is kept as a guess.
    public const double ProClaudeGptWeeklySeed = 2_050_000;
    public const double ProClaudeGpt5hSeed = 1_030_000;
    public const double ProGeminiWeeklySeed = 58_500_000;
    public const double ProGemini5hSeed = 29_300_000;
    /// <summary>Ultra seeds are the Pro seeds times this guess (no Ultra data exists).</summary>
    public const double UltraOverProRatio = 350.0 / 120.0;

    public const int WarnAtPercent = 80;
    public const int LimitAtPercent = 100;

    public static bool IsUltra(string? tier) => string.Equals(tier?.Trim(), "ULTRA", StringComparison.OrdinalIgnoreCase);

    public static string TierKey(string? tier) => IsUltra(tier) ? "ULTRA" : "PRO";

    public static double SeedLimit(string? tier, QuotaGroup group, QuotaWindow window)
    {
        double pro = (group, window) switch
        {
            (QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour) => ProClaudeGpt5hSeed,
            (QuotaGroup.ClaudeGpt, QuotaWindow.Weekly) => ProClaudeGptWeeklySeed,
            (QuotaGroup.Gemini, QuotaWindow.FiveHour) => ProGemini5hSeed,
            _ => ProGeminiWeeklySeed,
        };
        return IsUltra(tier) ? Math.Round(pro * UltraOverProRatio) : pro;
    }

    /// <summary>The calibrated limit for the tier/group/window when one is stored, else the seed.</summary>
    public static double ResolveLimit(string? tier, QuotaGroup group, QuotaWindow window, IReadOnlyDictionary<string, double>? calibration)
    {
        if (calibration != null && calibration.TryGetValue(QuotaCalibration.Key(tier, group, window), out var v) && v > 0 && double.IsFinite(v))
            return v;
        return SeedLimit(tier, group, window);
    }

    /// <summary>Rounded once here; level and label are both read from this value so they never disagree.</summary>
    public static int Percent(double used, double limit) =>
        limit <= 0 || used <= 0 ? 0 : (int)Math.Round(used * 100.0 / limit, MidpointRounding.AwayFromZero);

    public static string Level(int pct) => pct >= LimitAtPercent ? "crit" : pct >= WarnAtPercent ? "warn" : "ok";

    /// <summary>Row status pill: limit &gt; near &gt; running &gt; idle, judged on the worst of the bars.</summary>
    public static string Status(bool isRunning, params int[] percents)
    {
        var worst = percents.Length == 0 ? 0 : percents.Max();
        if (worst >= LimitAtPercent) return "limit";
        if (worst >= WarnAtPercent) return "near";
        return isRunning ? "running" : "idle";
    }
}

/// <summary>
/// Google's windows are fixed: one starts at the first use after the previous one ended and lasts exactly its
/// duration, then everything resets at once. They do not roll.
/// </summary>
public static class FixedWindows
{
    /// <summary>
    /// Start of the latest window, walking <paramref name="sortedTimesUtc"/> (ascending) from <paramref name="anchorUtc"/>
    /// (a known window start, or null to start at the first event). An anchor in the future is treated as no anchor,
    /// so it cannot pin a window or swallow the events before it. An anchor whose window has ended is still kept:
    /// events before it are ignored, so they cannot rebuild a phantom window, and the next window opens at the first
    /// event at or after anchor + duration (R3-1). A new window opens at the first event at or after the previous
    /// start + duration, however long the gap. Null when there is neither a usable anchor nor an event.
    /// </summary>
    public static DateTime? LatestStart(DateTime? anchorUtc, IEnumerable<DateTime> sortedTimesUtc, TimeSpan duration, DateTime nowUtc)
    {
        var anchor = anchorUtc is { } a && a <= nowUtc ? a : (DateTime?)null;
        DateTime? start = anchor;
        foreach (var t in sortedTimesUtc)
        {
            if (t > nowUtc) break;
            if (anchor.HasValue && t < anchor.Value) continue;
            if (start == null || t >= start.Value + duration)
                start = t;
        }
        return start;
    }

    /// <summary>The window that is open at <paramref name="nowUtc"/> (start, reset), or null when it has ended.</summary>
    public static (DateTime Start, DateTime Reset)? Open(DateTime? latestStartUtc, TimeSpan duration, DateTime nowUtc)
    {
        if (latestStartUtc is not { } s || s > nowUtc) return null;
        var reset = s + duration;
        return nowUtc < reset ? (s, reset) : null;
    }

    /// <summary>Sum of the costs with fromUtc &lt;= time &lt;= toUtc.</summary>
    public static double CostBetween(IEnumerable<(DateTime TimeUtc, double Cost)> events, DateTime fromUtc, DateTime toUtc) =>
        events.Where(e => e.TimeUtc >= fromUtc && e.TimeUtc <= toUtc).Sum(e => e.Cost);

    /// <summary>
    /// The exclusive lower bound for "what was spent after an official reading": one tick after it. A response that
    /// lands exactly on the read time is already inside Google's number, and <see cref="CostBetween"/> includes both
    /// ends, so counting it again would double it.
    /// </summary>
    public static DateTime After(DateTime readAtUtc) => readAtUtc.AddTicks(1);
}

/// <summary>
/// Turns official readings into limits for every account of the same tier: for a bucket with
/// remaining_fraction &lt;= 0.95 and local cost &gt; 0 inside the official window, limit = cost / (1 - remaining);
/// the stored value is an exponential moving average of those samples.
/// </summary>
public static class QuotaCalibration
{
    /// <summary>Buckets with more than this left carry too little signal (a rounding error would dominate).</summary>
    public const double MaxRemainingForSample = 0.95;
    /// <summary>Weight of a new sample in the moving average.</summary>
    public const double Alpha = 0.3;

    public static string Key(string? tier, QuotaGroup group, QuotaWindow window) =>
        $"{UsageLimits.TierKey(tier)}|{QuotaGroups.Key(group)}|{QuotaGroups.Key(window)}";

    /// <summary>One limit sample, or null when the reading cannot be used (too much left, no local cost, bad numbers).</summary>
    public static double? Sample(double localCostInOfficialWindow, double remainingFraction)
    {
        if (!double.IsFinite(localCostInOfficialWindow) || localCostInOfficialWindow <= 0) return null;
        if (!double.IsFinite(remainingFraction) || remainingFraction < 0 || remainingFraction > MaxRemainingForSample) return null;
        return localCostInOfficialWindow / (1 - remainingFraction);
    }

    /// <summary>
    /// Moving-average update. The first sample (no previous value) is taken as is: averaging it with the seed would
    /// keep a build-time guess in the value for many readings, while the sample is a real measurement.
    /// </summary>
    public static double Update(double? previous, double sample) =>
        previous is { } p && p > 0 && double.IsFinite(p) ? p + Alpha * (sample - p) : sample;
}
