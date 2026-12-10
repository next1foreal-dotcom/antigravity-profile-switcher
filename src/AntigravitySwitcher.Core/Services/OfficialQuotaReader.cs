using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

/// <summary>The latest good official reading and the profile it belongs to.</summary>
public sealed record OfficialQuotaForProfile(string ProfileId, OfficialQuotaReading Reading);

/// <summary>
/// Official quota for the one account agy is signed into. Runs off the 2-second poll: the poll only asks
/// <see cref="TryStart"/>, which starts at most one background read at a time and at most once every 5 minutes
/// (plus one per manual refresh). A read is <c>login --status</c>, then, when the e-mail matches exactly one profile,
/// <c>usage --json</c>. Only the exit code of a failed launch is logged; the e-mail is used to pick the profile and then dropped.
/// Any failure keeps the last good reading until it expires (see <see cref="MaxAge" />); after that the estimate is used.
/// </summary>
public sealed class OfficialQuotaReader
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);
    /// <summary>A manual refresh still waits this long after the previous launch (so a double click is one read).</summary>
    public static readonly TimeSpan ManualMinInterval = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Grace on top of <see cref="MinInterval"/>: a reading is shown only while it is still the newest one the
    /// throttle allows. A read that succeeds refreshes it well inside this; one that keeps failing is dropped instead
    /// of making the bar creep on a stale number.
    /// </summary>
    public static readonly TimeSpan MaxAgeGrace = TimeSpan.FromMinutes(2);
    /// <summary>Longest age of a reading that is still shown: the throttle interval plus the grace.</summary>
    public static readonly TimeSpan MaxAge = MinInterval + MaxAgeGrace;

    private readonly IAgyRunner _runner;
    private readonly Func<string?> _locateAgy;
    private readonly Func<string, Version?> _probeVersion;
    private readonly Func<DateTime> _clock;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private DateTime? _lastAttemptUtc;
    private Task? _inFlight;
    private OfficialQuotaForProfile? _latest;

    public OfficialQuotaReader(
        IAgyRunner runner,
        Func<string?> locateAgy,
        Func<string, Version?> probeVersion,
        Func<DateTime>? clock = null,
        Action<string>? log = null)
    {
        _runner = runner;
        _locateAgy = locateAgy;
        _probeVersion = probeVersion;
        _clock = clock ?? (() => DateTime.UtcNow);
        _log = log;
    }

    /// <summary>Setting "Read quota with official agy". Off = no agy process is ever started.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The running read, if any (tests await it).</summary>
    public Task? InFlight { get { lock (_gate) return _inFlight; } }

    /// <summary>The last good reading while it is younger than <see cref="MaxAge"/> and the setting is on, else null.</summary>
    public OfficialQuotaForProfile? Current()
    {
        lock (_gate)
        {
            if (!Enabled || _latest == null) return null;
            var age = _clock() - _latest.Reading.ReadAtUtc;
            return age <= MaxAge && age >= TimeSpan.FromMinutes(-1) ? _latest : null;
        }
    }

    /// <summary>
    /// Starts one background read when allowed: setting on, none running, and the last launch at least 5 minutes ago
    /// (10 s for a manual refresh). The attempt is stamped before anything runs, so failures are throttled too.
    /// Returns the started task, or null.
    /// </summary>
    public Task? TryStart(IReadOnlyList<AccountProfile> profiles, bool manual = false)
    {
        lock (_gate)
        {
            if (!Enabled || _inFlight is { IsCompleted: false }) return null;
            var now = _clock();
            var gap = manual ? ManualMinInterval : MinInterval;
            if (_lastAttemptUtc is { } last && now - last < gap && now >= last) return null;
            _lastAttemptUtc = now;
            var snapshot = profiles.ToList();
            _inFlight = Task.Run(() => ReadAsync(snapshot));
            return _inFlight;
        }
    }

    private async Task ReadAsync(IReadOnlyList<AccountProfile> profiles)
    {
        try
        {
            var exe = _locateAgy();
            if (exe == null) return;   // no agy: nothing to do, nothing to log
            var version = _probeVersion(exe);
            if (version == null || version < AgyCommands.MinimumVersion) return;

            if (!Enabled) return;
            var login = await _runner.RunAsync(exe, AgyCommand.LoginStatus).ConfigureAwait(false);
            if (login.TimedOut || login.ExitCode != 0)
            {
                // the exit code only, never the output (it holds the e-mail); a normal run is not logged at all
                _log?.Invoke($"agy login --status exit {(login.TimedOut ? "timeout" : login.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
                return;
            }
            var email = AgyOutput.ParseLoginEmail(login.StdOut) ?? AgyOutput.ParseLoginEmail(login.StdErr);
            var profileId = MatchProfile(email, profiles);
            email = null;   // used only to pick the profile
            if (profileId == null) return;

            if (!Enabled) return;
            var usage = await _runner.RunAsync(exe, AgyCommand.UsageJson).ConfigureAwait(false);
            if (usage.TimedOut || usage.ExitCode != 0)
            {
                // the exit code only, never the output (it holds the e-mail); a normal run is not logged at all
                _log?.Invoke($"agy usage --json exit {(usage.TimedOut ? "timeout" : usage.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
                return;
            }
            var reading = AgyOutput.ParseUsage(usage.StdOut, _clock());
            if (reading == null) return;
            lock (_gate) _latest = new OfficialQuotaForProfile(profileId, reading);
        }
        catch
        {
            // keep the last good reading; no dialogs, no output in the log
        }
    }

    private static readonly Regex Email = new(@"[\p{L}\p{M}\p{N}._%+-]+@[\p{L}\p{M}\p{N}-]+(?:\.[\p{L}\p{M}\p{N}-]+)+", RegexOptions.CultureInvariant);

    /// <summary>
    /// The id of the one profile whose name, note or vault folder holds this e-mail (case-insensitive), or null when
    /// none or more than one does.
    /// </summary>
    public static string? MatchProfile(string? email, IReadOnlyList<AccountProfile> profiles)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var target = email.Trim();
        var hits = profiles.Where(p => EmailsOf(p).Any(e => string.Equals(e, target, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    private static IEnumerable<string> EmailsOf(AccountProfile p)
    {
        string folder = string.Empty;
        try { folder = string.IsNullOrWhiteSpace(p.RootPath) ? string.Empty : Path.GetFileName(p.RootPath.TrimEnd('\\', '/')); }
        catch { }
        foreach (var text in new[] { p.DisplayName, p.Subtitle, folder })
            foreach (Match m in Email.Matches(text ?? string.Empty))
                yield return m.Value;
    }
}
