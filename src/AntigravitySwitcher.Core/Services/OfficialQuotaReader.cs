using System.Globalization;
using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

/// <summary>A good official reading and the profile it belongs to.</summary>
public sealed record OfficialQuotaForProfile(string ProfileId, OfficialQuotaReading Reading);

/// <summary>
/// Whether an account's own folder is signed in to agy. Unknown = not checked yet. Unavailable = the account has no
/// folder of its own (the primary Windows profile), so agy is never started for it.
/// </summary>
public enum OfficialLink { Unknown, NotConnected, Connected, Mismatch, Error, Unavailable }

/// <summary>What asked for a read: the 2-second poll, the window being opened or shown, or the refresh button.</summary>
public enum QuotaTrigger { Poll, WindowShown, ManualRefresh }

/// <summary>Result of the user's "Connect official quota" click.</summary>
/// <summary>The real outcome of a connect click. Failed = agy was found but its console could not be started.</summary>
public enum ConnectStart { Started, AlreadyOpen, Unavailable, Failed }

/// <summary>
/// Official quota per account (AGS-7). Every agy start runs inside one account's profile folder with a file sign-in
/// (see <see cref="AgyProcessRunner"/>); the global sign-in is never used.
/// <list type="bullet">
/// <item>The active account: one read every 5 minutes, also while the window is hidden.</item>
/// <item>Every other account: only when the window is opened or shown, or on a manual refresh, at most once per 30 minutes
/// each, and never while the window is hidden.</item>
/// <item>A read is <c>login --status</c> when the cached state (an error included) is unknown, older than 30 minutes or due after a connect,
/// then <c>usage --json</c> when the account is connected.</item>
/// <item>One agy process at a time across all accounts: all due accounts run one after another in one background task,
/// and nothing hidden starts while the sign-in console is open.</item>
/// </list>
/// The e-mail from <c>login --status</c> is only compared with the account's own e-mail and then dropped: never stored,
/// shown or logged. Only exit codes of failed launches are logged, without any account name.
/// </summary>
public sealed class OfficialQuotaReader
{
    /// <summary>Read interval of the active account.</summary>
    public static readonly TimeSpan ActiveInterval = TimeSpan.FromMinutes(5);
    /// <summary>Shortest gap between two reads of any other account.</summary>
    public static readonly TimeSpan OtherInterval = TimeSpan.FromMinutes(30);
    /// <summary>A cached sign-in state is re-checked at most this often (and right after a connect).</summary>
    public static readonly TimeSpan StateMaxAge = TimeSpan.FromMinutes(30);
    /// <summary>A manual refresh still waits this long after the previous read of the active account.</summary>
    public static readonly TimeSpan ManualMinInterval = TimeSpan.FromSeconds(10);
    /// <summary>Grace on top of <see cref="ActiveInterval"/> for the active account's reading.</summary>
    public static readonly TimeSpan MaxAgeGrace = TimeSpan.FromMinutes(2);
    /// <summary>Longest age of the active account's reading that is still shown (5 + 2 minutes).</summary>
    public static readonly TimeSpan MaxAge = ActiveInterval + MaxAgeGrace;

    private sealed class Account
    {
        public OfficialLink State = OfficialLink.Unknown;
        public DateTime? StateCheckedUtc;
        public DateTime? LastReadUtc;
        public bool RecheckPending;
        public OfficialQuotaReading? Reading;
    }

    private sealed record Job(string ProfileId, string Home, IReadOnlyList<string> Emails, bool IsActive, bool CheckState,
        DateTime StampUtc, DateTime? PreviousReadUtc, bool WasRecheckPending);

    private readonly IAgyRunner _runner;
    private readonly Func<string?> _locateAgy;
    private readonly Func<string, Version?> _probeVersion;
    private readonly Func<DateTime> _clock;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private Task? _inFlight;
    private Task? _connect;
    private bool _consoleSlotTaken;   // the one agy slot, held by the sign-in console; set and cleared under _gate
    private bool _othersRequested;
    private bool _manualRequested;
    // the refresh clicks waiting for their outcome (AGS-8), one per click: completed by the tick that serves them, never
    // by the page. A click that arrives after a tick took the list waits for a later tick, never for earlier reads.
    private readonly List<TaskCompletionSource<RefreshQuotaOutcome>> _manualWaiters = new();
    private volatile bool _windowVisible;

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

    /// <summary>Setting "Read quota with official agy". Off = no hidden agy start at all; only the user-clicked connect still works.</summary>
    public bool Enabled { get => _enabled; set => _enabled = value; }
    private volatile bool _enabled = true;

    /// <summary>The running background read, if any (tests await it).</summary>
    public Task? InFlight { get { lock (_gate) return _inFlight; } }

    /// <summary>The open sign-in console, if any (completes after it exited and the re-check was queued).</summary>
    public Task? ConnectInFlight { get { lock (_gate) return _connect; } }

    /// <summary>Whether the main window can be seen (shown and not minimized). Re-checked before every start for other accounts.</summary>
    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        if (!visible)
            lock (_gate) _othersRequested = false;
    }

    /// <summary>
    /// A window-shown or manual-refresh request, registered when it happens (not when a dashboard pass happens to run),
    /// so it is served by the next tick whatever the host's refresh coalescing does. Kept while busy; a hidden window
    /// drops the request for the other accounts at the next tick.
    /// For a refresh click the returned ticket completes with what the reads this click caused came to (AGS-8): off at
    /// once when the switch is off; otherwise when the tick that serves the click has finished every read it started, or
    /// found nothing due. Every click gets its own ticket; it reports only the tick that served this click, never the
    /// reads of an earlier click that were already running (AGS-8 R1, m4). Nothing here starts agy.
    /// </summary>
    public QuotaRequestTicket Request(QuotaTrigger trigger)
    {
        if (trigger == QuotaTrigger.Poll) return QuotaRequestTicket.None;
        lock (_gate)
        {
            _othersRequested = true;
            if (trigger != QuotaTrigger.ManualRefresh) return QuotaRequestTicket.None;
            _manualRequested = true;
            if (!Enabled) return new QuotaRequestTicket(Task.FromResult(new RefreshQuotaOutcome(RefreshQuotaResult.Off)));
            var waiter = new TaskCompletionSource<RefreshQuotaOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _manualWaiters.Add(waiter);
            return new QuotaRequestTicket(waiter.Task);
        }
    }

    /// <summary>
    /// Nothing was read for a click: the age of the most recent read of the active account when it is connected, else of
    /// the most recently read connected account; nothing connected at all = <see cref="RefreshQuotaResult.NothingConnected"/>.
    /// Called under <see cref="_gate"/>.
    /// </summary>
    private RefreshQuotaOutcome NothingReadOutcome(string? activeProfileId)
    {
        DateTime? last = null;
        if (activeProfileId != null && _accounts.TryGetValue(activeProfileId, out var active) && active.State == OfficialLink.Connected)
            last = active.LastReadUtc;
        last ??= _accounts.Values.Where(a => a.State == OfficialLink.Connected && a.LastReadUtc != null).Max(a => a.LastReadUtc);
        if (last is not { } at) return new RefreshQuotaOutcome(RefreshQuotaResult.NothingConnected);
        var minutes = (int)Math.Floor((_clock() - at).TotalMinutes);
        return new RefreshQuotaOutcome(RefreshQuotaResult.Floor, Math.Max(0, minutes));
    }

    /// <summary>The account to read every 5 minutes: the last-switched account if it is running, else the only running one.</summary>
    public static string? ActiveProfileId(IReadOnlyDictionary<string, List<int>> runningPids, string? lastActiveProfileId)
    {
        var running = runningPids.Where(kv => kv.Value is { Count: > 0 }).Select(kv => kv.Key).ToList();
        if (lastActiveProfileId != null && running.Contains(lastActiveProfileId, StringComparer.OrdinalIgnoreCase))
            return lastActiveProfileId;
        return running.Count == 1 ? running[0] : null;
    }

    /// <summary>The profile folder agy runs in, or null when the account has none of its own (the primary profile).</summary>
    public static string? ProfileHome(AccountProfile p)
    {
        if (p.IsDefaultProfile || string.IsNullOrWhiteSpace(p.RootPath)) return null;
        try
        {
            var root = CommandLineParser.NormalizePath(p.RootPath);
            return Path.IsPathFullyQualified(root) ? root : null;
        }
        catch { return null; }
    }

    /// <summary>Cached sign-in state of one account.</summary>
    public OfficialLink StateOf(AccountProfile p)
    {
        if (ProfileHome(p) == null) return OfficialLink.Unavailable;
        lock (_gate) return _accounts.TryGetValue(p.Id, out var a) ? a.State : OfficialLink.Unknown;
    }

    /// <summary>
    /// Readings to draw: none while the setting is off; for the active account only while younger than <see cref="MaxAge"/>;
    /// for every other connected account the last reading until the next one replaces it.
    /// </summary>
    public IReadOnlyList<OfficialQuotaForProfile> Current(string? activeProfileId)
    {
        lock (_gate)
        {
            if (!Enabled) return Array.Empty<OfficialQuotaForProfile>();
            var now = _clock();
            var list = new List<OfficialQuotaForProfile>();
            foreach (var (id, a) in _accounts)
            {
                if (a.Reading == null || a.State is not (OfficialLink.Connected or OfficialLink.Error)) continue;
                var age = now - a.Reading.ReadAtUtc;
                if (age < TimeSpan.FromMinutes(-1)) continue;
                bool active = string.Equals(id, activeProfileId, StringComparison.OrdinalIgnoreCase);
                if (active && age > MaxAge) continue;
                list.Add(new OfficialQuotaForProfile(id, a.Reading));
            }
            return list;
        }
    }

    /// <summary>
    /// Called by the poll (every 2 s) and on window-shown / manual-refresh. Starts one background task that reads every
    /// due account one after another, or returns null when nothing is due, the setting is off, or an agy process
    /// (a read or the sign-in console) is already running. A shown/refresh request that arrives while busy is kept
    /// until the next tick (and dropped when the window is hidden).
    /// </summary>
    public Task? Tick(IReadOnlyList<AccountProfile> profiles, string? activeProfileId, bool windowVisible, QuotaTrigger trigger = QuotaTrigger.Poll)
    {
        _windowVisible = windowVisible;
        Request(trigger);
        lock (_gate)
        {
            if (!windowVisible) _othersRequested = false;
            if (!Enabled)
            {
                // the switch is off: a waiting click learns it now (the request itself is kept, as before)
                foreach (var off in _manualWaiters) off.TrySetResult(new RefreshQuotaOutcome(RefreshQuotaResult.Off));
                _manualWaiters.Clear();
                return null;
            }
            if (_inFlight is { IsCompleted: false } || _consoleSlotTaken) return null;
            bool manual = _manualRequested;          // a refresh click, kept until a tick could act on it
            _manualRequested = false;
            // this tick serves the clicks registered so far, so it reports to exactly those
            var waiters = manual ? _manualWaiters.ToArray() : Array.Empty<TaskCompletionSource<RefreshQuotaOutcome>>();
            if (manual) _manualWaiters.Clear();

            var now = _clock();
            var jobs = new List<Job>();
            bool othersServed = false;
            foreach (var p in profiles)
            {
                var home = ProfileHome(p);
                if (home == null) continue;
                if (!_accounts.TryGetValue(p.Id, out var a)) _accounts[p.Id] = a = new Account();
                bool isActive = string.Equals(p.Id, activeProfileId, StringComparison.OrdinalIgnoreCase);
                var since = a.LastReadUtc is { } last && now >= last ? now - last : (TimeSpan?)null;

                bool due;
                if (isActive)
                    due = a.RecheckPending || since == null || since >= ActiveInterval
                          || (manual && since >= ManualMinInterval);
                else
                {
                    if (!windowVisible) continue;          // never in the background for other accounts
                    due = a.RecheckPending || (_othersRequested && (since == null || since >= OtherInterval));
                    othersServed |= _othersRequested;
                }
                if (!due) continue;

                // an error is re-checked on the same 30-minute cap as every other state (each try may be a 30 s timeout)
                bool checkState = a.RecheckPending || a.State is OfficialLink.Unknown
                                  || a.StateCheckedUtc is not { } checkedAt || now < checkedAt || now - checkedAt >= StateMaxAge;
                // a not-connected or mismatched account with a fresh state needs nothing until its state is due again
                if (!checkState && a.State != OfficialLink.Connected) continue;

                jobs.Add(new Job(p.Id, home, EmailsOf(p).ToList(), isActive, checkState, now, a.LastReadUtc, a.RecheckPending));
                a.LastReadUtc = now;
                a.RecheckPending = false;
            }
            if (othersServed || !windowVisible) _othersRequested = false;
            if (jobs.Count == 0)
            {
                var nothing = NothingReadOutcome(activeProfileId);
                foreach (var w in waiters) w.TrySetResult(nothing);
                return null;
            }

            // active account first, then the others in list order
            jobs = jobs.OrderByDescending(j => j.IsActive).ToList();
            _inFlight = Task.Run(async () =>
            {
                RefreshQuotaOutcome outcome;
                try { outcome = await RunJobsAsync(jobs, activeProfileId).ConfigureAwait(false); }
                catch { outcome = new RefreshQuotaOutcome(RefreshQuotaResult.Failed); }
                foreach (var w in waiters) w.TrySetResult(outcome);   // after the readings are stored
            });
            return _inFlight;
        }
    }

    /// <summary>What one job came to, for the refresh click's outcome.</summary>
    private enum JobResult { Read, Failed, NoRead }

    /// <summary>Runs the jobs one after another and sums them up: any read = read, else any failure = failed, else nothing read.</summary>
    private async Task<RefreshQuotaOutcome> RunJobsAsync(IReadOnlyList<Job> jobs, string? activeProfileId)
    {
        string? exe;
        try
        {
            exe = _locateAgy();
            var version = exe == null ? null : _probeVersion(exe);
            if (exe == null || version == null || version < AgyCommands.MinimumVersion) exe = null;
        }
        catch { exe = null; }
        if (exe == null)
        {
            // no usable agy: nothing to do, nothing to log. A click with a connected account could not be read.
            lock (_gate)
                return _accounts.Values.Any(a => a.State == OfficialLink.Connected)
                    ? new RefreshQuotaOutcome(RefreshQuotaResult.Failed)
                    : new RefreshQuotaOutcome(RefreshQuotaResult.NothingConnected);
        }

        bool read = false, failed = false;
        foreach (var job in jobs)
        {
            JobResult r;
            try { r = await ReadOneAsync(exe, job).ConfigureAwait(false); }
            catch { r = JobResult.Failed; /* keep the last good reading; no dialogs, no output in the log */ }
            read |= r == JobResult.Read;
            failed |= r == JobResult.Failed;
        }
        if (read) return new RefreshQuotaOutcome(RefreshQuotaResult.Read);
        if (failed) return new RefreshQuotaOutcome(RefreshQuotaResult.Failed);
        if (!Enabled) return new RefreshQuotaOutcome(RefreshQuotaResult.Off);
        lock (_gate) return NothingReadOutcome(activeProfileId);
    }


    /// <summary>Re-checked right before each start: setting on and, for other accounts, the window still visible.</summary>
    private bool MayStart(Job job) => Enabled && (job.IsActive || _windowVisible);

    /// <summary>A job that never started (window hidden or setting off meanwhile) is still owed: undo its stamp.</summary>
    private void Unstamp(Job job)
    {
        lock (_gate)
        {
            var a = _accounts[job.ProfileId];
            if (a.LastReadUtc != job.StampUtc) return;
            a.LastReadUtc = job.PreviousReadUtc;
            a.RecheckPending |= job.WasRecheckPending;
        }
    }

    private async Task<JobResult> ReadOneAsync(string exe, Job job)
    {
        if (!MayStart(job)) { Unstamp(job); return JobResult.NoRead; }
        if (job.CheckState)
        {
            var login = await _runner.RunAsync(exe, AgyCommand.LoginStatus, job.Home).ConfigureAwait(false);
            var state = ClassifyLogin(login, job.Emails);
            if (state == OfficialLink.Error)
                _log?.Invoke("agy login --status exit " + ExitText(login));   // exit code only, never output or account
            lock (_gate)
            {
                var a = _accounts[job.ProfileId];
                a.State = state;
                a.StateCheckedUtc = _clock();
                if (state is OfficialLink.NotConnected or OfficialLink.Mismatch) a.Reading = null;   // never someone else's numbers
            }
            if (state == OfficialLink.Error) return JobResult.Failed;
            if (state != OfficialLink.Connected) return JobResult.NoRead;
        }

        if (!MayStart(job)) return JobResult.NoRead;
        var usage = await _runner.RunAsync(exe, AgyCommand.UsageJson, job.Home).ConfigureAwait(false);
        if (usage.TimedOut || usage.ExitCode != 0)
        {
            _log?.Invoke("agy usage --json exit " + ExitText(usage));
            return JobResult.Failed;
        }
        var reading = AgyOutput.ParseUsage(usage.StdOut, _clock());
        if (reading == null) return JobResult.Failed;
        lock (_gate)
        {
            var a = _accounts[job.ProfileId];
            if (a.State != OfficialLink.Connected) return JobResult.NoRead;
            a.Reading = reading;
            return JobResult.Read;
        }
    }

    private static string ExitText(AgyRunResult r) =>
        r.TimedOut ? "timeout" : r.ExitCode.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// exit 1 = not signed in; exit 0 = signed in, and connected only when the e-mail agy reports equals the account's
    /// own e-mail (otherwise mismatch); anything else (other exit codes, timeout) = error. The e-mail is not kept.
    /// </summary>
    public static OfficialLink ClassifyLogin(AgyRunResult login, IReadOnlyList<string> accountEmails)
    {
        if (login.TimedOut) return OfficialLink.Error;
        if (login.ExitCode == 1) return OfficialLink.NotConnected;
        if (login.ExitCode != 0) return OfficialLink.Error;
        var email = AgyOutput.ParseLoginEmail(login.StdOut) ?? AgyOutput.ParseLoginEmail(login.StdErr);
        return EmailMatches(email, accountEmails) ? OfficialLink.Connected : OfficialLink.Mismatch;
    }

    /// <summary>
    /// True only when the account names exactly one e-mail (in its name, note or folder) and agy's e-mail equals it,
    /// ignoring case. No e-mail, or two different ones, can never be verified, so it is a mismatch.
    /// </summary>
    public static bool EmailMatches(string? agyEmail, IReadOnlyList<string> accountEmails)
    {
        if (string.IsNullOrWhiteSpace(agyEmail)) return false;
        var distinct = accountEmails.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count == 1 && string.Equals(distinct[0], agyEmail.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex Email = new(@"[\p{L}\p{M}\p{N}._%+-]+@[\p{L}\p{M}\p{N}-]+(?:\.[\p{L}\p{M}\p{N}-]+)+", RegexOptions.CultureInvariant);

    /// <summary>The e-mails written in an account's name, note and vault folder name.</summary>
    public static IEnumerable<string> EmailsOf(AccountProfile p)
    {
        string folder = string.Empty;
        try { folder = string.IsNullOrWhiteSpace(p.RootPath) ? string.Empty : Path.GetFileName(p.RootPath.TrimEnd('\\', '/')); }
        catch { }
        foreach (var text in new[] { p.DisplayName, p.Subtitle, folder })
            foreach (Match m in Email.Matches(text ?? string.Empty))
                yield return m.Value;
    }

    /// <summary>
    /// The user's "Connect official quota" click, and the only way the visible <c>agy login --no-browser</c> console is
    /// ever started. Works with the setting off. Waits for a running hidden read to finish first (one agy at a time), then
    /// opens the console in the account's folder. When it exits, the account's state is re-checked on the next tick.
    /// A second click while a console is open starts nothing. The returned task completes with the real outcome once the
    /// console was started (or could not be): <see cref="ConnectStart.Failed"/> when the start threw.
    /// </summary>
    public Task<ConnectStart> ConnectAsync(AccountProfile profile)
    {
        var home = ProfileHome(profile);
        if (home == null) return Task.FromResult(ConnectStart.Unavailable);
        string? exe;
        try
        {
            exe = _locateAgy();
            if (exe == null) return Task.FromResult(ConnectStart.Unavailable);
            var version = _probeVersion(exe);
            if (version == null || version < AgyCommands.MinimumVersion) return Task.FromResult(ConnectStart.Unavailable);
        }
        catch { return Task.FromResult(ConnectStart.Unavailable); }

        var outcome = new TaskCompletionSource<ConnectStart>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_consoleSlotTaken) return Task.FromResult(ConnectStart.AlreadyOpen);
            _consoleSlotTaken = true;   // taken now: no hidden read starts meanwhile
            if (!_accounts.ContainsKey(profile.Id)) _accounts[profile.Id] = new Account();
            var before = _inFlight;
            var id = profile.Id;
            _connect = Task.Run(async () =>
            {
                Task? exited = null;
                try
                {
                    if (before != null)
                        try { await before.ConfigureAwait(false); } catch { }
                    try
                    {
                        exited = _runner.RunConnectConsoleAsync(exe, home);   // throws when the console cannot be started
                        if (exited.IsFaulted) throw exited.Exception!.GetBaseException();
                    }
                    catch { exited = null; }
                    if (exited != null)
                    {
                        outcome.TrySetResult(ConnectStart.Started);       // the slot stays taken until the console exits
                        try { await exited.ConfigureAwait(false); } catch { }
                    }
                }
                finally
                {
                    // the slot is free before a failure is logged or returned, so a quick second click is never
                    // answered "already open" by a console that never opened
                    lock (_gate)
                    {
                        _consoleSlotTaken = false;
                        if (exited != null) _accounts[id].RecheckPending = true;
                    }
                    if (exited == null)
                    {
                        _log?.Invoke("agy login --no-browser failed to start");
                        outcome.TrySetResult(ConnectStart.Failed);
                    }
                }
            });
            return outcome.Task;
        }
    }
}
