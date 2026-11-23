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
    double LoadPercent5h,
    bool IsOnCooldown,
    TimeSpan? ResetIn);

public sealed record UsageSnapshot(
    IReadOnlyDictionary<string, AccountUsageMetrics> ByProfileId,
    long TotalTokens24h,
    int TotalTurns24h,
    long ActiveContextTokens,
    double ActiveContextBudgetPercent,
    double ActiveCacheHitPercent);

public sealed class UsageLedgerData
{
    public List<ActiveSessionSpan> Intervals { get; set; } = new();
    public Dictionary<string, DateTime> CooldownUntilUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> TierOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
    private const int UltraSteps5hBudget = 350;
    private const int ProSteps5hBudget = 120;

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
        public DateTime? Oldest5hEventUtc;
    }

    private sealed record TranscriptStepRecord(
        DateTime TimestampUtc,
        bool IsUserTurn,
        long InputTokens,
        long CacheReadTokens,
        long OutputTokens);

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

        // Prune intervals older than 8 days
        var cutoff = now.AddDays(-8);
        int removed = _ledger.Intervals.RemoveAll(s => s.EndUtc < cutoff);
        if (removed > 0)
            changed = true;

        if (changed && (now - _lastDiskSaveUtc).TotalSeconds >= 15)
        {
            SaveLedger(now);
        }
    }

    public void SetCooldown(string profileId, TimeSpan? duration, DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        if (duration.HasValue && duration.Value > TimeSpan.Zero)
        {
            _ledger.CooldownUntilUtc[profileId] = now.Add(duration.Value);
        }
        else
        {
            _ledger.CooldownUntilUtc.Remove(profileId);
        }
        SaveLedger(now);
    }

    public void ToggleCooldown5h(string profileId, DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        if (_ledger.CooldownUntilUtc.TryGetValue(profileId, out var until) && until > now)
            SetCooldown(profileId, null, now);
        else
            SetCooldown(profileId, TimeSpan.FromHours(5), now);
    }

    public IReadOnlySet<string> GetActiveCooldownProfileIds(DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in _ledger.CooldownUntilUtc)
        {
            if (kvp.Value > now)
                set.Add(kvp.Key);
        }
        return set;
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

    public UsageSnapshot ComputeSnapshot(IReadOnlyList<AccountProfile> profiles, DateTime? nowUtcOverride = null)
    {
        var now = nowUtcOverride ?? DateTime.UtcNow;
        var cutoff5h = now.AddHours(-5);
        var cutoff24h = now.AddHours(-24);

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

                // Only parse transcripts touched in the last 36 hours (plus track newest for active context)
                if (fi.LastWriteTimeUtc < cutoff24h.AddHours(-12))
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
                    if (step.TimestampUtc < cutoff24h)
                        continue;

                    var ownerId = fixedOwner ?? AttributeTimestampToProfile(step.TimestampUtc, defaultId);
                    if (!accumulators.TryGetValue(ownerId, out var acc))
                    {
                        if (!accumulators.TryGetValue(defaultId, out acc))
                            continue;
                    }

                    long stepTotalTok = step.InputTokens + step.CacheReadTokens + step.OutputTokens;
                    if (step.IsUserTurn)
                    {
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
                        acc.Tokens24h += stepTotalTok;
                        totalTokens24h += stepTotalTok;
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
        foreach (var p in profiles)
        {
            var acc = accumulators[p.Id];
            var tier = ResolveTierBadge(p);
            int stepBudget = string.Equals(tier, "ULTRA", StringComparison.OrdinalIgnoreCase)
                ? UltraSteps5hBudget
                : ProSteps5hBudget;

            bool isCooldown = _ledger.CooldownUntilUtc.TryGetValue(p.Id, out var cdUntil) && cdUntil > now;
            TimeSpan? resetIn = null;
            if (isCooldown)
            {
                resetIn = cdUntil - now;
            }
            else if (acc.Oldest5hEventUtc.HasValue)
            {
                var windowEnd = acc.Oldest5hEventUtc.Value.AddHours(5);
                if (windowEnd > now)
                    resetIn = windowEnd - now;
            }

            double loadPct = isCooldown
                ? 100.0
                : Math.Min(99.0, Math.Round((acc.Steps5h / (double)stepBudget) * 100.0, 1));

            metricsMap[p.Id] = new AccountUsageMetrics(
                ProfileId: p.Id,
                TierBadge: tier,
                Turns5h: acc.Turns5h,
                Steps5h: acc.Steps5h,
                Tokens5h: acc.Tokens5h,
                OutputTokens5h: acc.OutputTokens5h,
                Tokens24h: acc.Tokens24h,
                LoadPercent5h: loadPct,
                IsOnCooldown: isCooldown,
                ResetIn: resetIn);
        }

        double ctxPct = Math.Round((activeContextTokens / (double)ContextSoftBudget) * 100.0, 1);
        return new UsageSnapshot(
            ByProfileId: metricsMap,
            TotalTokens24h: totalTokens24h,
            TotalTurns24h: totalTurns24h,
            ActiveContextTokens: activeContextTokens,
            ActiveContextBudgetPercent: ctxPct,
            ActiveCacheHitPercent: activeCacheHitPct);
    }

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
                        steps.Add(new TranscriptStepRecord(createdUtc, false, inp, cache, outp));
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
