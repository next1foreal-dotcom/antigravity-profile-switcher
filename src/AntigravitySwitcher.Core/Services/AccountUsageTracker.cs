using System.Globalization;
using System.Text.Json;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public sealed record AccountUsageMetrics(
    string ProfileId,
    string TierBadge,
    int Turns5h,
    int Steps5h,
    long Tokens5h,
    long OutputTokens5h,
    long Tokens24h,
    // Highest 5h quota bar of the two groups, in percent (kept under its old name: it is part of the page payload).
    // Computed from the drawn bars only: a group without an open window and without an official bucket contributes 0.
    double LoadPercent5h,
    // Time to the soonest reset among the drawn 5h bars (null when neither group has one). It is a row-level summary
    // of the bars the page draws, never a value borrowed from a group whose own bar shows no reset.
    TimeSpan? ResetIn,
    int Steps7d = 0,
    long Tokens7d = 0,
    IReadOnlyList<GroupQuota>? Quota = null);

/// <summary>
/// One quota bar: percent used (rounded once), its level, time to the fixed reset (null when no window is open),
/// whether Google switched the bucket off (5h only, when the weekly limit is hit), and whether it is Google's own
/// number (official, from agy) or this app's estimate. An official bar also carries how long ago Google's number was
/// read: its percent is that reading plus this app's estimate of what was spent since (see OfficialBar).
/// </summary>
public sealed record QuotaBar(int Percent, string Level, TimeSpan? ResetIn, bool Disabled, bool Official, TimeSpan? OfficialAge = null)
{
    public static QuotaBar Empty(bool official = false) => new(0, "ok", null, false, official);
}

/// <summary>Both windows of one model group.</summary>
public sealed record GroupQuota(QuotaGroup Group, QuotaBar FiveHour, QuotaBar Weekly);

/// <summary>One limit measured from an official reading, keyed like <see cref="QuotaCalibration.Key"/>.</summary>
public sealed record CalibrationSample(string Key, double Limit);

/// <summary>
/// What the quota estimate needs besides the logs: stored calibration and the official readings to draw, at most one
/// per account (AGS-7: each account has its own; which ones are still fresh is the reader's job).
/// </summary>
public sealed record QuotaInputs(IReadOnlyDictionary<string, double>? Calibration, IReadOnlyList<OfficialQuotaForProfile>? Official);

public sealed record UsageSnapshot(
    IReadOnlyDictionary<string, AccountUsageMetrics> ByProfileId,
    long TotalTokens24h,
    int TotalTurns24h,
    long ActiveContextTokens,
    double ActiveContextBudgetPercent,
    double ActiveCacheHitPercent,
    IReadOnlyList<CalibrationSample>? CalibrationSamples = null);

public sealed class UsageLedgerData
{
    public List<ActiveSessionSpan> Intervals { get; set; } = new();
    public Dictionary<string, string> TierOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Start of the latest fixed window per "profileId|group|window" (see FixedWindows). Kept so a window's start
    /// does not slide when its first responses fall out of the scanned history.
    /// </summary>
    public Dictionary<string, DateTime> WindowStarts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ActiveSessionSpan
{
    public string ProfileId { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
}

public sealed class AccountUsageTracker
{
    private const int ContextSoftBudget = 300_000;

    /// <summary>
    /// How far back transcripts are read. A weekly window open now started at most 7 days ago, and finding where it
    /// started needs the window before it, so two weeks plus a day; the ledger that attributes responses keeps as long.
    /// </summary>
    public static readonly TimeSpan HistoryHorizon = TimeSpan.FromDays(15);

    private readonly string _ledgerFilePath;
    private readonly string _primaryUserHome;
    private UsageLedgerData _ledger;
    private DateTime _lastDiskSaveUtc = DateTime.MinValue;

    private sealed class MutableAcc
    {
        public int Turns5h;
        public int Steps5h;
        public long Tokens5h;
        public long OutputTokens5h;
        public long Tokens24h;
        public int Steps7d;
        public long Tokens7d;
        public DateTime? Oldest5hEventUtc;
        public readonly Dictionary<QuotaGroup, List<(DateTime TimeUtc, double Cost)>> Costs = new()
        {
            [QuotaGroup.ClaudeGpt] = new(),
            [QuotaGroup.Gemini] = new(),
        };
    }

    private sealed record TranscriptStepRecord(
        DateTime TimestampUtc,
        bool IsUserTurn,
        long InputTokens,
        long CacheReadTokens,
        long OutputTokens,
        QuotaGroup Group = QuotaGroup.Gemini);

    private sealed record CachedTranscript(
        DateTime LastWriteUtc,
        long FileLength,
        List<TranscriptStepRecord> Steps);

    private readonly Dictionary<string, CachedTranscript> _transcriptCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public AccountUsageTracker(string ledgerFilePath, string? primaryUserHomeOverride = null)
    {
        _ledgerFilePath = ledgerFilePath;
        _primaryUserHome = string.IsNullOrWhiteSpace(primaryUserHomeOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : primaryUserHomeOverride;
        _ledger = LoadLedger();
    }

    public void RecordActiveHeartbeat(IEnumerable<string> activeProfileIds, DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        bool changed = false;

        foreach (var id in activeProfileIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var last = _ledger.Intervals.LastOrDefault(s =>
                string.Equals(s.ProfileId, id, StringComparison.OrdinalIgnoreCase));

            // Extend existing interval if gap is <= 40 minutes, else start a new span
            if (last != null && (now - last.EndUtc).TotalMinutes <= 40 && now >= last.StartUtc)
            {
                if (now > last.EndUtc)
                {
                    last.EndUtc = now;
                    changed = true;
                }
            }
            else
            {
                _ledger.Intervals.Add(new ActiveSessionSpan
                {
                    ProfileId = id,
                    StartUtc = now,
                    EndUtc = now,
                });
                changed = true;
            }
        }

        // Prune intervals older than the history the quota windows are rebuilt from
        var cutoff = now - HistoryHorizon - TimeSpan.FromDays(1);
        int removed = _ledger.Intervals.RemoveAll(s => s.EndUtc < cutoff);
        if (removed > 0)
            changed = true;

        if (changed && (now - _lastDiskSaveUtc).TotalSeconds >= 15)
        {
            SaveLedger(now);
        }
    }

    public void SetTierOverride(string profileId, string tier)
    {
        if (string.IsNullOrWhiteSpace(tier))
            _ledger.TierOverrides.Remove(profileId);
        else
            _ledger.TierOverrides[profileId] = tier.Trim().ToUpperInvariant();
        SaveLedger(DateTime.UtcNow);
    }

    public string? GetTierOverride(string profileId)
    {
        return _ledger.TierOverrides.TryGetValue(profileId, out var val) ? val : null;
    }

    public string ResolveTierBadge(AccountProfile profile)
    {
        if (_ledger.TierOverrides.TryGetValue(profile.Id, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;

        if (profile.DisplayName.Contains("ultra", StringComparison.OrdinalIgnoreCase))
            return "ULTRA";
        if (profile.DisplayName.Contains("pro", StringComparison.OrdinalIgnoreCase))
            return "PRO";
        return "PRO";
    }

    public UsageSnapshot ComputeSnapshot(IReadOnlyList<AccountProfile> profiles, DateTime? nowUtcOverride = null, QuotaInputs? quota = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        var cutoff5h = now.AddHours(-5);
        var cutoff24h = now.AddHours(-24);
        var cutoff7d = now.AddDays(-7);
        var cutoffHistory = now - HistoryHorizon;

        var accumulators = profiles.ToDictionary(
            p => p.Id,
            p => new MutableAcc(),
            StringComparer.OrdinalIgnoreCase);

        var defaultId = profiles.FirstOrDefault(p => p.IsDefaultProfile)?.Id ?? profiles.FirstOrDefault()?.Id ?? "default";

        long activeContextTokens = 0;
        double activeCacheHitPct = 0;
        DateTime newestTranscriptMtime = DateTime.MinValue;

        // Collect brain directories: primary shared brain + any unlinked isolated profile brains
        var brainDirs = new List<(string Dir, string? FixedOwnerProfileId)>();
        var primaryBrain = Path.Combine(_primaryUserHome, ".gemini", "antigravity", "brain");
        if (Directory.Exists(primaryBrain))
            brainDirs.Add((primaryBrain, null));

        foreach (var p in profiles.Where(p => !p.IsDefaultProfile && !string.IsNullOrWhiteSpace(p.RootPath)))
        {
            var agDir = Path.Combine(p.RootPath, ".gemini", "antigravity");
            if (Directory.Exists(agDir) && !SharedWorkspaceLinker.IsJunctionOrReparsePoint(agDir))
            {
                var isoBrain = Path.Combine(agDir, "brain");
                if (Directory.Exists(isoBrain))
                    brainDirs.Add((isoBrain, p.Id));
            }
        }

        long totalTokens24h = 0;
        int totalTurns24h = 0;

        foreach (var (brainDir, fixedOwner) in brainDirs)
        {
            IEnumerable<string> convDirs;
            try { convDirs = Directory.EnumerateDirectories(brainDir); }
            catch { continue; }

            foreach (var convDir in convDirs)
            {
                var tf = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                FileInfo fi;
                try
                {
                    fi = new FileInfo(tf);
                    if (!fi.Exists)
                        continue;
                }
                catch { continue; }

                // Only parse transcripts touched inside the history the quota windows need (see HistoryHorizon)
                if (fi.LastWriteTimeUtc < cutoffHistory)
                    continue;

                var steps = ReadTranscriptCached(fi);
                if (fi.LastWriteTimeUtc > newestTranscriptMtime && steps.Count > 0)
                {
                    var lastModel = steps.LastOrDefault(s => !s.IsUserTurn && (s.InputTokens + s.CacheReadTokens + s.OutputTokens) > 0);
                    if (lastModel != null)
                    {
                        newestTranscriptMtime = fi.LastWriteTimeUtc;
                        activeContextTokens = lastModel.InputTokens + lastModel.CacheReadTokens + lastModel.OutputTokens;
                        long promptTok = steps.Where(s => !s.IsUserTurn).Sum(s => s.InputTokens + s.CacheReadTokens);
                        long cacheTok = steps.Where(s => !s.IsUserTurn).Sum(s => s.CacheReadTokens);
                        activeCacheHitPct = promptTok > 0 ? Math.Round(cacheTok * 100.0 / promptTok, 1) : 0.0;
                    }
                }

                foreach (var step in steps)
                {
                    if (step.TimestampUtc < cutoffHistory)
                        continue;
                    bool in7d = step.TimestampUtc >= cutoff7d;
                    bool in24h = step.TimestampUtc >= cutoff24h;

                    var ownerId = fixedOwner ?? AttributeTimestampToProfile(step.TimestampUtc, defaultId);
                    if (!accumulators.TryGetValue(ownerId, out var acc))
                    {
                        if (!accumulators.TryGetValue(defaultId, out acc))
                            continue;
                    }

                    long stepTotalTok = step.InputTokens + step.CacheReadTokens + step.OutputTokens;
                    if (!step.IsUserTurn)
                        acc.Costs[step.Group].Add((step.TimestampUtc, UsageLimits.Cost(step.InputTokens, step.CacheReadTokens, step.OutputTokens)));
                    if (!in7d)
                        continue;
                    if (step.IsUserTurn)
                    {
                        if (in24h)
                            totalTurns24h++;
                        if (step.TimestampUtc >= cutoff5h)
                        {
                            acc.Turns5h++;
                            if (acc.Oldest5hEventUtc == null || step.TimestampUtc < acc.Oldest5hEventUtc.Value)
                                acc.Oldest5hEventUtc = step.TimestampUtc;
                        }
                    }
                    else
                    {
                        acc.Steps7d++;
                        acc.Tokens7d += stepTotalTok;
                        if (in24h)
                        {
                            acc.Tokens24h += stepTotalTok;
                            totalTokens24h += stepTotalTok;
                        }
                        if (step.TimestampUtc >= cutoff5h)
                        {
                            acc.Steps5h++;
                            acc.Tokens5h += stepTotalTok;
                            acc.OutputTokens5h += step.OutputTokens;
                            if (acc.Oldest5hEventUtc == null || step.TimestampUtc < acc.Oldest5hEventUtc.Value)
                                acc.Oldest5hEventUtc = step.TimestampUtc;
                        }
                    }
                }
            }
        }

        var metricsMap = new Dictionary<string, AccountUsageMetrics>(StringComparer.OrdinalIgnoreCase);
        var samples = new List<CalibrationSample>();
        var official = quota?.Official ?? Array.Empty<OfficialQuotaForProfile>();
        bool ledgerChanged = false;
        foreach (var p in profiles)
        {
            var acc = accumulators[p.Id];
            var tier = ResolveTierBadge(p);
            // official numbers only for the profile each reading belongs to, and only while it is fresh (caller's job)
            var reading = official.FirstOrDefault(o => string.Equals(o.ProfileId, p.Id, StringComparison.OrdinalIgnoreCase))?.Reading;

            foreach (var g in QuotaGroups.DisplayOrder)
                acc.Costs[g].Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));

            // Once per profile, over every bucket the reading has (not per drawn bar): an official reset says exactly
            // when this account's window opened, so re-anchor on it; and buckets that carry signal give one
            // calibration sample per reading.
            if (reading != null)
            {
                bool sampleThisReading = !_calibratedReadings.Contains((p.Id.ToUpperInvariant(), reading.ReadAtUtc));
                foreach (var b in reading.Buckets)
                {
                    var duration = QuotaGroups.Duration(b.Window);
                    // An official reset is an anchor only when the window it implies was open at the read: the reset
                    // is after the read (else that window had already closed, and its start would hold later events
                    // in a dead window), and at most one duration after it (else the implied start is after the
                    // read, e.g. a weekly reset 29 days out; with no event to overwrite it, it would be trusted once
                    // the clock passed it). Anything else is implausible and must not pin a start in the ledger.
                    if (b.ResetUtc is { } officialReset
                        && officialReset > reading.ReadAtUtc
                        && officialReset <= reading.ReadAtUtc + duration)
                        ledgerChanged |= SetWindowStart(WindowKey(p.Id, b.Group, b.Window), officialReset - duration);
                    if (sampleThisReading && b is { Disabled: false, ResetUtc: { } rs } && rs > reading.ReadAtUtc)
                    {
                        var local = FixedWindows.CostBetween(acc.Costs[b.Group], rs - duration, reading.ReadAtUtc);
                        if (QuotaCalibration.Sample(local, b.RemainingFraction) is { } limit)
                            samples.Add(new CalibrationSample(QuotaCalibration.Key(tier, b.Group, b.Window), limit));
                    }
                }
            }

            var groups = new List<GroupQuota>();
            // Row-level summaries (LoadPercent5h, ResetIn) are derived from the bars that are actually drawn below, so
            // a group whose own 5h bar shows no reset can never be represented by the other group's reset.
            int worst5hPct = 0;
            TimeSpan? soonest5hReset = null;
            foreach (var g in QuotaGroups.DisplayOrder)
            {
                var events = acc.Costs[g];
                QuotaBar Bar(QuotaWindow w)
                {
                    var duration = QuotaGroups.Duration(w);
                    var key = WindowKey(p.Id, g, w);
                    _ledger.WindowStarts.TryGetValue(key, out var anchorValue);
                    DateTime? anchor = _ledger.WindowStarts.ContainsKey(key) ? anchorValue : null;
                    var latest = FixedWindows.LatestStart(anchor, events.Select(e => e.TimeUtc), duration, now);
                    if (latest is { } ls && anchor != ls)
                        ledgerChanged |= SetWindowStart(key, ls);
                    var open = FixedWindows.Open(latest, duration, now);
                    var limit = UsageLimits.ResolveLimit(tier, g, w, quota?.Calibration);

                    // Official per bucket: only a bucket the reading has and that still describes the current
                    // window. A missing bucket, or one whose reset has passed, falls back to this group's own
                    // estimate below (its own reset, or none) - never to the other group's numbers.
                    if (reading?.Find(g, w) is { } bucket && IsDisplayable(bucket, now))
                    {
                        // exclusive at the read time: a response there is already in Google's own number (N-2)
                        var since = FixedWindows.CostBetween(events, FixedWindows.After(reading.ReadAtUtc), now);
                        return OfficialBar(bucket, now, reading.ReadAtUtc, since / limit);
                    }

                    if (open is not { } win)
                        return QuotaBar.Empty();
                    var used = FixedWindows.CostBetween(events, win.Start, now);
                    var pct = UsageLimits.Percent(used, limit);
                    return new QuotaBar(pct, UsageLimits.Level(pct), win.Reset - now, false, false);
                }
                var five = Bar(QuotaWindow.FiveHour);
                var week = Bar(QuotaWindow.Weekly);
                worst5hPct = Math.Max(worst5hPct, five.Percent);
                if (five.ResetIn is { } r5 && (soonest5hReset == null || r5 < soonest5hReset))
                    soonest5hReset = r5;
                groups.Add(new GroupQuota(g, five, week));
            }

            double loadPct = Math.Round((double)worst5hPct, 1);

            metricsMap[p.Id] = new AccountUsageMetrics(
                ProfileId: p.Id,
                TierBadge: tier,
                Turns5h: acc.Turns5h,
                Steps5h: acc.Steps5h,
                Tokens5h: acc.Tokens5h,
                OutputTokens5h: acc.OutputTokens5h,
                Tokens24h: acc.Tokens24h,
                LoadPercent5h: loadPct,
                ResetIn: soonest5hReset,
                Steps7d: acc.Steps7d,
                Tokens7d: acc.Tokens7d,
                Quota: groups);
        }
        foreach (var o in official)
            if (profiles.Any(p => string.Equals(p.Id, o.ProfileId, StringComparison.OrdinalIgnoreCase)))
                _calibratedReadings.Add((o.ProfileId.ToUpperInvariant(), o.Reading.ReadAtUtc));
        if (ledgerChanged && (now - _lastDiskSaveUtc).TotalSeconds >= 15)
            SaveLedger(now);

        double ctxPct = Math.Round((activeContextTokens / (double)ContextSoftBudget) * 100.0, 1);
        return new UsageSnapshot(
            ByProfileId: metricsMap,
            TotalTokens24h: totalTokens24h,
            TotalTurns24h: totalTurns24h,
            ActiveContextTokens: activeContextTokens,
            ActiveContextBudgetPercent: ctxPct,
            ActiveCacheHitPercent: activeCacheHitPct,
            CalibrationSamples: samples);
    }

    /// <summary>
    /// Readings already turned into calibration samples, by account and read time (each reading counts once; two accounts
    /// read at the same instant are two readings).
    /// </summary>
    private readonly HashSet<(string ProfileId, DateTime ReadAtUtc)> _calibratedReadings = new();

    private bool SetWindowStart(string key, DateTime startUtc)
    {
        if (_ledger.WindowStarts.TryGetValue(key, out var old) && old == startUtc)
            return false;
        _ledger.WindowStarts[key] = startUtc;
        return true;
    }

    private static string WindowKey(string profileId, QuotaGroup g, QuotaWindow w) => $"{profileId}|{QuotaGroups.Key(g)}|{QuotaGroups.Key(w)}";

    /// <summary>
    /// Whether an official bucket still describes the current window: a disabled bucket always does; otherwise its
    /// reset must lie ahead, or (no reset) it must be full. Anything else is shown as the estimate instead.
    /// </summary>
    public static bool IsDisplayable(OfficialBucket bucket, DateTime nowUtc) =>
        bucket.Disabled || (bucket.ResetUtc is { } r ? r > nowUtc : bucket.RemainingFraction >= 1);

    /// <summary>
    /// Google's own bucket: % used = 1 - remaining at the read, plus <paramref name="usedSinceFraction"/> (this app's
    /// local cost since the read divided by the current calibrated limit), clamped to 0..100. So the bar keeps moving
    /// between reads instead of freezing on the last number. A disabled 5h bucket (weekly limit hit) counts as at the
    /// limit. A reset already in the past means the bucket has refilled since the reading (callers fall back to the
    /// estimate, see <see cref="IsDisplayable"/>).
    /// </summary>
    public static QuotaBar OfficialBar(OfficialBucket bucket, DateTime nowUtc, DateTime? readAtUtc = null, double usedSinceFraction = 0)
    {
        if (bucket.Disabled)
            return new QuotaBar(UsageLimits.LimitAtPercent, UsageLimits.Level(UsageLimits.LimitAtPercent), null, true, true, Age(readAtUtc, nowUtc));
        if (bucket.ResetUtc is { } r && r <= nowUtc)
            return QuotaBar.Empty(official: true);
        var since = double.IsFinite(usedSinceFraction) ? Math.Max(0, usedSinceFraction) : 0;
        var pct = (int)Math.Round((1 - bucket.RemainingFraction + since) * 100, MidpointRounding.AwayFromZero);
        pct = Math.Clamp(pct, 0, 100);
        return new QuotaBar(pct, UsageLimits.Level(pct), bucket.ResetUtc is { } reset ? reset - nowUtc : null, false, true, Age(readAtUtc, nowUtc));
    }

    private static TimeSpan? Age(DateTime? readAtUtc, DateTime nowUtc) =>
        readAtUtc is { } at ? RoundToMinutes(nowUtc > at ? nowUtc - at : TimeSpan.Zero) : null;

    /// <summary>
    /// The age is rounded (not floored) to whole minutes, because the page shows "official as of HH:MM" by
    /// subtracting it from its own clock: a floored age would put that time up to a minute before the real read.
    /// </summary>
    public static TimeSpan RoundToMinutes(TimeSpan age) =>
        TimeSpan.FromMinutes(Math.Round(age.TotalMinutes, MidpointRounding.AwayFromZero));

    private string AttributeTimestampToProfile(DateTime timestampUtc, string fallbackProfileId)
    {
        // Pass 1: exact match inside recorded interval (avoids brief logins stealing concurrent main session steps)
        for (int i = _ledger.Intervals.Count - 1; i >= 0; i--)
        {
            var span = _ledger.Intervals[i];
            if (timestampUtc >= span.StartUtc && timestampUtc <= span.EndUtc)
                return span.ProfileId;
        }

        // Pass 2: fallback with 2-minute grace buffer
        for (int i = _ledger.Intervals.Count - 1; i >= 0; i--)
        {
            var span = _ledger.Intervals[i];
            if (timestampUtc >= span.StartUtc.AddMinutes(-2) && timestampUtc <= span.EndUtc.AddMinutes(2))
                return span.ProfileId;
        }
        return fallbackProfileId;
    }

    private List<TranscriptStepRecord> ReadTranscriptCached(FileInfo fi)
    {
        if (_transcriptCache.TryGetValue(fi.FullName, out var cached) &&
            cached.LastWriteUtc == fi.LastWriteTimeUtc &&
            cached.FileLength == fi.Length)
        {
            return cached.Steps;
        }

        var steps = new List<TranscriptStepRecord>();
        try
        {
            using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!line.Contains("\"USER_INPUT\"", StringComparison.Ordinal) &&
                    !line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeProp))
                        continue;

                    var typeStr = typeProp.GetString();
                    DateTime createdUtc = fi.LastWriteTimeUtc;
                    if (root.TryGetProperty("created_at", out var createdProp) &&
                        DateTime.TryParse(createdProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedDt))
                    {
                        createdUtc = parsedDt;
                    }

                    if (typeStr == "USER_INPUT")
                    {
                        steps.Add(new TranscriptStepRecord(createdUtc, true, 0, 0, 0));
                    }
                    else if (typeStr == "PLANNER_RESPONSE")
                    {
                        long inp = TryGetLong(root, "input_tokens");
                        long cache = TryGetLong(root, "cache_read_tokens");
                        long outp = TryGetLong(root, "output_tokens");
                        string? model = root.TryGetProperty("model", out var modelProp) && modelProp.ValueKind == JsonValueKind.String
                            ? modelProp.GetString()
                            : null;
                        steps.Add(new TranscriptStepRecord(createdUtc, false, inp, cache, outp, QuotaGroups.Classify(model)));
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        _transcriptCache[fi.FullName] = new CachedTranscript(fi.LastWriteTimeUtc, fi.Length, steps);
        return steps;
    }

    private static long TryGetLong(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v))
            return v;
        return 0;
    }

    private UsageLedgerData LoadLedger()
    {
        try
        {
            if (File.Exists(_ledgerFilePath))
            {
                var json = File.ReadAllText(_ledgerFilePath);
                return JsonSerializer.Deserialize<UsageLedgerData>(json, JsonOpts) ?? new UsageLedgerData();
            }
        }
        catch { }
        return new UsageLedgerData();
    }

    public void SaveLedger(DateTime? nowUtcOverride = null)
    {
        try
        {
            var dir = Path.GetDirectoryName(_ledgerFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_ledgerFilePath, JsonSerializer.Serialize(_ledger, JsonOpts));
            _lastDiskSaveUtc = nowUtcOverride ?? DateTime.UtcNow;
        }
        catch { }
    }
}
