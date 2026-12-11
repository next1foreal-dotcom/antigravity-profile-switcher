using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// AGS-7: official quota per account. Every agy start runs inside the account's own folder with a file sign-in; per-account
/// state (not connected / connected / mismatch / error); the scheduler (active account every 5 min, others only on show or
/// refresh and at most every 30 min, one process at a time, nothing hidden except the active account); and the
/// user-clicked visible sign-in. No test starts agy: the reader gets a fake runner. Identities are synthetic.
/// </summary>
public partial class Ags7QuotaTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "AgAgs7Tests_" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    public Ags7QuotaTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private static string UsageJson(double geminiWeeklyRemaining, DateTime readAt) =>
        "{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":[{\"name\":\"Gemini Models\",\"buckets\":["
        + $"{{\"id\":\"gemini-weekly\",\"window\":\"weekly\",\"remaining_fraction\":{geminiWeeklyRemaining.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"reset_time\":\"{readAt.AddDays(3):yyyy-MM-ddTHH:mm:ssZ}\"}}"
        + "]}]}}}";

    // ---------------- the environment block on every agy start ----------------

    [Fact]
    public void EveryAgyStart_RunsInTheAccountFolder_WithFileSignIn_AndNoAutoUpdate()
    {
        var exe = Path.Combine(_tempRoot, "bin", "agy.exe");
        var home = Path.Combine(_tempRoot, "Profiles", "alex.sample@example.com");
        var all = new[]
        {
            AgyProcessRunner.BuildStartInfo(exe, AgyCommand.LoginStatus, home),
            AgyProcessRunner.BuildStartInfo(exe, AgyCommand.UsageJson, home),
            AgyProcessRunner.BuildConnectStartInfo(exe, home),
        };
        foreach (var psi in all)
        {
            Assert.Equal(home, psi.Environment["HOME"]);
            Assert.Equal(home, psi.Environment["USERPROFILE"]);
            Assert.Equal("true", psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
            Assert.Equal("true", psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.False(psi.UseShellExecute);
            Assert.Equal(exe, psi.FileName);
            Assert.Equal(string.Empty, psi.Arguments);
        }
        // no folder, or a relative one: refused before anything could start
        foreach (var bad in new[] { "", "  ", @"Profiles\alex", "alex" })
        {
            Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildStartInfo(exe, AgyCommand.LoginStatus, bad));
            Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildConnectStartInfo(exe, bad));
        }
        Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildConnectStartInfo("agy.exe", home));
        Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildConnectStartInfo(Path.Combine(_tempRoot, "cmd.exe"), home));
    }

    [Fact]
    public void TheSignIn_IsLoginNoBrowser_InItsOwnVisibleConsole_NothingCaptured()
    {
        var exe = Path.Combine(_tempRoot, "bin", "agy.exe");
        var home = Path.Combine(_tempRoot, "Profiles", "alex");
        var psi = AgyProcessRunner.BuildConnectStartInfo(exe, home);
        Assert.Equal(new[] { "login", "--no-browser" }, psi.ArgumentList);
        Assert.False(psi.CreateNoWindow);
        Assert.False(psi.UseShellExecute);
        Assert.False(psi.RedirectStandardOutput || psi.RedirectStandardError || psi.RedirectStandardInput);
        Assert.Equal(new[] { "login", "--no-browser" }, AgyCommands.ConnectArguments());
        // the hidden ones stay hidden and captured
        var hidden = AgyProcessRunner.BuildStartInfo(exe, AgyCommand.UsageJson, home);
        Assert.True(hidden.CreateNoWindow && hidden.RedirectStandardOutput && hidden.RedirectStandardError);
    }

    // ---------------- fake agy ----------------

    private sealed class FakeAgy : IAgyRunner
    {
        public readonly List<(AgyCommand Command, string Home)> Calls = new();
        public readonly List<string> ConsoleHomes = new();
        /// <summary>Per home: the e-mail agy reports (null = not signed in, exit 1).</summary>
        public readonly Dictionary<string, string?> SignedInAs = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> LoginExitOverride = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, string> UsageFor = _ => UsageJson(0.5, T0);
        public int UsageExit;
        public TaskCompletionSource? Gate;
        public TaskCompletionSource? ConsoleGate;
        public Action<AgyCommand, string>? BeforeRun;
        private int _running;
        public int MaxConcurrent;

        public async Task<AgyRunResult> RunAsync(string agyExePath, AgyCommand command, string profileHome, CancellationToken ct = default)
        {
            AgyCommands.Arguments(command);   // same refusal as the real runner
            int now = Interlocked.Increment(ref _running);
            lock (Calls)
            {
                MaxConcurrent = Math.Max(MaxConcurrent, now);
                Calls.Add((command, profileHome));
            }
            try
            {
                BeforeRun?.Invoke(command, profileHome);
                if (Gate != null) await Gate.Task;
                await Task.Yield();
                if (command == AgyCommand.LoginStatus)
                {
                    if (LoginExitOverride.TryGetValue(profileHome, out var code))
                        return new AgyRunResult(code, "", "", false);
                    SignedInAs.TryGetValue(profileHome, out var email);
                    return email == null
                        ? new AgyRunResult(1, "Not signed in.", "", false)
                        : new AgyRunResult(0, $"Signed in as {email} (Google OAuth).", "", false);
                }
                return new AgyRunResult(UsageExit, UsageFor(profileHome), "", false);
            }
            finally { Interlocked.Decrement(ref _running); }
        }

        public bool ConsoleStartThrows;
        public readonly HashSet<string> ConsoleStartThrowsFor = new(StringComparer.OrdinalIgnoreCase);

        public Task RunConnectConsoleAsync(string agyExePath, string profileHome)
        {
            // like the real runner: the start happens before this returns, and a failed start throws here
            if (ConsoleStartThrows || ConsoleStartThrowsFor.Contains(profileHome)) throw new System.ComponentModel.Win32Exception(5, "Access is denied");
            return RunConsoleAsync(profileHome);
        }

        private async Task RunConsoleAsync(string profileHome)
        {
            int now = Interlocked.Increment(ref _running);
            lock (Calls)
            {
                MaxConcurrent = Math.Max(MaxConcurrent, now);
                ConsoleHomes.Add(profileHome);
            }
            try { if (ConsoleGate != null) await ConsoleGate.Task; }
            finally { Interlocked.Decrement(ref _running); }
        }

        public int Count(AgyCommand c, string? home = null) { lock (Calls) return Calls.Count(x => x.Command == c && (home == null || string.Equals(x.Home, home, StringComparison.OrdinalIgnoreCase))); }
        public int Total { get { lock (Calls) return Calls.Count; } }
    }

    private const string Alex = "alex.sample@example.com";
    private const string Jordan = "jordan.test@example.org";
    private const string Casey = "casey@example.com";

    private sealed class Rig
    {
        public required OfficialQuotaReader Reader;
        public required FakeAgy Agy;
        public required List<string> Log;
        public required List<AccountProfile> Profiles;
        public DateTime Now = T0;
        /// <summary>Runs synchronously inside the reader's log call (a fixed point in its code path).</summary>
        public Action<string>? OnLog;
        public void Advance(TimeSpan d) => Now += d;
        public string Home(string id) => OfficialQuotaReader.ProfileHome(Profiles.First(p => p.Id == id))!;
        public void Run(Task? t) { if (t != null) t.GetAwaiter().GetResult(); }
        public Task? Tick(string? active, bool visible, QuotaTrigger trigger = QuotaTrigger.Poll) => Reader.Tick(Profiles, active, visible, trigger);
        /// <summary>The connect click, waited for its real outcome (at most 10 s).</summary>
        public ConnectStart Connect(AccountProfile p)
        {
            var t = Reader.ConnectAsync(p);
            Assert.True(t.Wait(TimeSpan.FromSeconds(10)), "the connect outcome never arrived");
            return t.Result;
        }
    }

    private Rig NewRig(string? exe = @"C:\Tools\agy.exe", Version? version = null, bool unknownVersion = false)
    {
        var profiles = new List<AccountProfile>
        {
            AccountProfile.CreateDefault(),
            AccountProfile.CreateIsolated("alex", Alex, "", "#000", Path.Combine(_tempRoot, "Profiles", Alex)),
            AccountProfile.CreateIsolated("jordan", "Work", Jordan, "#000", Path.Combine(_tempRoot, "Profiles", "Account 2")),
            AccountProfile.CreateIsolated("casey", "Casey", "", "#000", Path.Combine(_tempRoot, "Profiles", Casey)),
        };
        var agy = new FakeAgy();
        var log = new List<string>();
        Rig? rig = null;
        var reader = new OfficialQuotaReader(agy, () => exe, _ => unknownVersion ? null : version ?? new Version(1, 5, 28), () => rig!.Now, l => { lock (log) log.Add(l); rig!.OnLog?.Invoke(l); });
        rig = new Rig { Reader = reader, Agy = agy, Log = log, Profiles = profiles };
        // everyone signed in to their own folder unless a test says otherwise
        agy.SignedInAs[rig.Home("alex")] = Alex;
        agy.SignedInAs[rig.Home("jordan")] = Jordan;
        agy.SignedInAs[rig.Home("casey")] = Casey;
        return rig;
    }

    // ---------------- per-account state ----------------

    [Fact]
    public void State_NotConnected_Connected_Mismatch_Error_EachInItsOwnFolder()
    {
        var r = NewRig();
        r.Agy.SignedInAs[r.Home("jordan")] = null;                    // exit 1
        r.Agy.SignedInAs[r.Home("casey")] = "someone.else@example.net"; // another account in this folder
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));

        Assert.Equal(OfficialLink.Connected, r.Reader.StateOf(r.Profiles[1]));
        Assert.Equal(OfficialLink.NotConnected, r.Reader.StateOf(r.Profiles[2]));
        Assert.Equal(OfficialLink.Mismatch, r.Reader.StateOf(r.Profiles[3]));
        Assert.Equal(OfficialLink.Unavailable, r.Reader.StateOf(r.Profiles[0]));      // primary: no folder of its own
        // each login --status ran in that account's own folder; usage only for the connected one
        foreach (var id in new[] { "alex", "jordan", "casey" })
            Assert.Equal(1, r.Agy.Count(AgyCommand.LoginStatus, r.Home(id)));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("alex")));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson));
        Assert.DoesNotContain(r.Agy.Calls, c => string.IsNullOrEmpty(c.Home));
        Assert.Equal(new[] { "alex" }, r.Reader.Current("alex").Select(o => o.ProfileId));
        Assert.Empty(r.Log);                                      // normal outcomes log nothing

        // an error (other exit code) is its own state; the log has the exit code only: no e-mail, no account
        var e = NewRig();
        e.Agy.LoginExitOverride[e.Home("alex")] = 7;
        e.Run(e.Tick("alex", visible: false));
        Assert.Equal(OfficialLink.Error, e.Reader.StateOf(e.Profiles[1]));
        Assert.Equal(new[] { "agy login --status exit 7" }, e.Log);
        Assert.Equal(0, e.Agy.Count(AgyCommand.UsageJson));
    }

    [Fact]
    public void Mismatch_DiscardsTheReading_AndNothingOfTheEmailIsKeptOrLogged()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: false));
        Assert.Single(r.Reader.Current("alex"));

        // 30 min later the folder is signed in as someone else: the state flips and the old numbers are dropped
        r.Agy.SignedInAs[r.Home("alex")] = "other.person@example.net";
        r.Advance(TimeSpan.FromMinutes(30));
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(OfficialLink.Mismatch, r.Reader.StateOf(r.Profiles[1]));
        Assert.Empty(r.Reader.Current("alex"));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson));      // no usage read for a mismatched account
        Assert.DoesNotContain(r.Log, l => l.Contains('@') || l.Contains("alex"));

        // signed out later: not connected, still no numbers
        r.Agy.SignedInAs[r.Home("alex")] = null;
        r.Advance(TimeSpan.FromMinutes(30));
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(OfficialLink.NotConnected, r.Reader.StateOf(r.Profiles[1]));
        Assert.Empty(r.Reader.Current("alex"));
    }

    [Fact]
    public void Mismatch_DiscardsTheReading_ItDoesNotComeBackWhenTheFolderIsSignedInAgain()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: false));
        r.Agy.SignedInAs[r.Home("alex")] = "other.person@example.net";
        r.Advance(TimeSpan.FromMinutes(30));
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(OfficialLink.Mismatch, r.Reader.StateOf(r.Profiles[1]));

        // signed in as the right account again, but the usage read fails: the reading from before the mismatch was
        // discarded, not just hidden, so nothing official is drawn
        r.Agy.SignedInAs[r.Home("alex")] = Alex;
        r.Agy.UsageExit = 4;
        r.Advance(TimeSpan.FromMinutes(30));
        r.Run(r.Tick("jordan", visible: false));               // alex is no longer the active account: no 7-min expiry
        r.Run(r.Tick("jordan", visible: true, QuotaTrigger.ManualRefresh));
        Assert.Equal(OfficialLink.Connected, r.Reader.StateOf(r.Profiles[1]));
        Assert.DoesNotContain(r.Reader.Current("jordan"), o => o.ProfileId == "alex");
    }

    [Fact]
    public void WhileHidden_NothingIsEvenQueuedForOtherAccounts_EvenAnOwedReCheck()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: false));                  // the active account was just read
        Assert.Equal(ConnectStart.Started, r.Connect(r.Profiles[2]));
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();      // jordan now owes a re-check
        r.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(r.Tick("alex", visible: false));             // hidden: no task at all, not merely no start
        Assert.Null(r.Tick("alex", visible: false, QuotaTrigger.WindowShown));
        Assert.Equal(0, r.Agy.Count(AgyCommand.LoginStatus, r.Home("jordan")));
        Assert.NotNull(r.Tick("alex", visible: true));           // shown: the owed re-check is scheduled
    }

    [Theory]
    [InlineData("ALEX.SAMPLE@EXAMPLE.COM", new[] { "alex.sample@example.com" }, true)]
    [InlineData("alex.sample@example.com", new[] { "alex.sample@example.com", "Alex.Sample@example.com" }, true)]
    [InlineData("sample@example.com", new[] { "alex.sample@example.com" }, false)]      // no substring matches
    [InlineData("alex.sample@example.com", new string[0], false)]                        // nothing to compare: never connected
    [InlineData("alex.sample@example.com", new[] { "alex.sample@example.com", "jordan.test@example.org" }, false)]   // two: ambiguous
    [InlineData(null, new[] { "alex.sample@example.com" }, false)]
    public void EmailMatch_NeedsExactlyTheAccountsOneEmail(string? agyEmail, string[] accountEmails, bool expected)
    {
        Assert.Equal(expected, OfficialQuotaReader.EmailMatches(agyEmail, accountEmails));
    }

    [Fact]
    public void AccountEmails_ComeFromNameNoteOrFolder_AndAnAccountWithoutOneIsAMismatch()
    {
        var a = AccountProfile.CreateIsolated("a", "Work", "", "#000", @"C:\Vault\alex.sample@example.com");
        Assert.Equal(new[] { "alex.sample@example.com" }, OfficialQuotaReader.EmailsOf(a));
        var b = AccountProfile.CreateIsolated("b", "Work", "jordan.test@example.org", "#000", @"C:\Vault\Account 2");
        Assert.Equal(new[] { "jordan.test@example.org" }, OfficialQuotaReader.EmailsOf(b));

        var noEmail = AccountProfile.CreateIsolated("n", "Account 5", "", "#000", @"C:\Vault\Account 5");
        var signedIn = new AgyRunResult(0, "Signed in as alex.sample@example.com (Google OAuth).", "", false);
        Assert.Equal(OfficialLink.Mismatch, OfficialQuotaReader.ClassifyLogin(signedIn, OfficialQuotaReader.EmailsOf(noEmail).ToList()));
        Assert.Equal(OfficialLink.Connected, OfficialQuotaReader.ClassifyLogin(signedIn, OfficialQuotaReader.EmailsOf(a).ToList()));
        Assert.Equal(OfficialLink.NotConnected, OfficialQuotaReader.ClassifyLogin(new AgyRunResult(1, "", "", false), new[] { "x@example.com" }));
        Assert.Equal(OfficialLink.Error, OfficialQuotaReader.ClassifyLogin(new AgyRunResult(-1, "", "", true), new[] { "x@example.com" }));
        Assert.Equal(OfficialLink.Error, OfficialQuotaReader.ClassifyLogin(new AgyRunResult(2, "", "", false), new[] { "x@example.com" }));
        Assert.Equal(OfficialLink.Mismatch, OfficialQuotaReader.ClassifyLogin(new AgyRunResult(0, "garbled", "", false), OfficialQuotaReader.EmailsOf(a).ToList()));
    }

    [Fact]
    public void ThePrimaryProfile_NeverStartsAgy_AndCannotConnect()
    {
        var r = NewRig();
        var primary = r.Profiles[0];
        Assert.Null(OfficialQuotaReader.ProfileHome(primary));
        r.Run(r.Tick(primary.Id, visible: true, QuotaTrigger.ManualRefresh));
        // the tick did read the other accounts (so an empty call list cannot pass), and only in their own folders
        var otherHomes = new[] { r.Home("alex"), r.Home("jordan"), r.Home("casey") };
        Assert.NotEmpty(r.Agy.Calls);
        Assert.All(r.Agy.Calls, c => Assert.Contains(c.Home, otherHomes));
        Assert.Equal(otherHomes.OrderBy(h => h), r.Agy.Calls.Select(c => c.Home).Distinct().OrderBy(h => h));
        Assert.Equal(ConnectStart.Unavailable, r.Connect(primary));
        Assert.Empty(r.Agy.ConsoleHomes);
    }

    [Fact]
    public void State_IsCached_AndReCheckedAtMostEvery30Minutes()
    {
        var r = NewRig();
        // the active account alone, hidden window: a read every 5 min for an hour
        for (int i = 0; i < 12; i++)
        {
            r.Run(r.Tick("alex", visible: false));
            r.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(12, r.Agy.Count(AgyCommand.UsageJson, r.Home("alex")));
        Assert.Equal(2, r.Agy.Count(AgyCommand.LoginStatus, r.Home("alex")));   // at 0 and 30 min
    }

    // ---------------- the scheduler ----------------

    [Fact]
    public void AnErrorState_IsReCheckedAtMostEvery30Minutes_NotOnEvery5MinuteCycle()
    {
        var r = NewRig();
        r.Agy.LoginExitOverride[r.Home("alex")] = 7;          // e.g. agy keeps failing or timing out
        for (int i = 0; i < 12; i++)
        {
            r.Run(r.Tick("alex", visible: false));
            r.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(OfficialLink.Error, r.Reader.StateOf(r.Profiles[1]));
        Assert.Equal(2, r.Agy.Count(AgyCommand.LoginStatus, r.Home("alex")));   // at 0 and 30 min, not 12 times
        Assert.Equal(0, r.Agy.Count(AgyCommand.UsageJson));
    }

    [Fact]
    public void ManualRefresh_ReadsTheActiveAccountAgainAfter10Seconds_NotSooner()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));        // every account read once
        r.Advance(TimeSpan.FromSeconds(9));
        Assert.Null(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));     // a double click is one read
        r.Advance(TimeSpan.FromSeconds(1));
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));
        Assert.Equal(2, r.Agy.Count(AgyCommand.UsageJson, r.Home("alex")));
        r.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(r.Tick("alex", visible: true));                               // the plain poll still waits 5 min
    }

    [Fact]
    public void Active_IsReadEvery5Minutes_EvenWhileHidden_AndTheOthersNever()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson));
        for (int i = 0; i < 149; i++)                         // the 2-second poll for 4 min 58 s
        {
            r.Advance(TimeSpan.FromSeconds(2));
            Assert.Null(r.Tick("alex", visible: false));
        }
        r.Advance(TimeSpan.FromSeconds(2));                    // 5 min
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(2, r.Agy.Count(AgyCommand.UsageJson));
        // hidden, even with a "shown" or "refresh" trigger: never the other accounts
        r.Advance(TimeSpan.FromHours(2));
        r.Run(r.Tick("alex", visible: false, QuotaTrigger.WindowShown));
        r.Run(r.Tick("alex", visible: false, QuotaTrigger.ManualRefresh));
        Assert.All(r.Agy.Calls, c => Assert.Equal(r.Home("alex"), c.Home));
    }

    [Fact]
    public void Others_OnlyOnShowOrRefresh_AtMostOncePer30Minutes_NeverOnThePollAlone()
    {
        var r = NewRig();
        // visible, polling for an hour: only the active account
        for (int i = 0; i < 30; i++) { r.Run(r.Tick("alex", visible: true)); r.Advance(TimeSpan.FromMinutes(2)); }
        Assert.Equal(0, r.Agy.Count(AgyCommand.LoginStatus, r.Home("jordan")) + r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));

        // the window is shown: each other account once (login --status, then usage)
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("casey")));

        // shown again and refreshed within 30 min: nothing more for them
        r.Advance(TimeSpan.FromMinutes(10));
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromMinutes(10));
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("casey")));

        // 30 min after their last read: the poll alone still does not read them; a refresh does
        r.Advance(TimeSpan.FromMinutes(10));
        r.Run(r.Tick("alex", visible: true));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));
        Assert.Equal(2, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        Assert.Equal(2, r.Agy.Count(AgyCommand.UsageJson, r.Home("casey")));
    }

    [Fact]
    public void OneAgyProcessAtATime_AcrossAllAccounts_RunOneAfterAnother()
    {
        var r = NewRig();
        r.Agy.Gate = new TaskCompletionSource();
        var t = r.Tick("alex", visible: true, QuotaTrigger.WindowShown);
        Assert.NotNull(t);
        // while it runs, nothing else starts, however it is asked
        r.Advance(TimeSpan.FromHours(1));
        Assert.Null(r.Tick("alex", visible: true));
        Assert.Null(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));
        Assert.Null(r.Tick("jordan", visible: true, QuotaTrigger.WindowShown));
        r.Agy.Gate.SetResult();
        r.Run(t);
        Assert.Equal(1, r.Agy.MaxConcurrent);
        // three accounts x (login --status + usage --json), one after another, active first
        Assert.Equal(6, r.Agy.Total);
        Assert.Equal(r.Home("alex"), r.Agy.Calls[0].Home);
        Assert.Equal(r.Home("alex"), r.Agy.Calls[1].Home);
    }

    [Fact]
    public void HidingMidBatch_StopsTheOtherAccounts_TheActiveOneStillRuns()
    {
        var r = NewRig();
        // hide the window as soon as the first agy start of the batch happens
        r.Agy.BeforeRun = (_, _) => r.Reader.SetWindowVisible(false);
        r.Run(r.Tick("jordan", visible: true, QuotaTrigger.WindowShown));
        Assert.All(r.Agy.Calls, c => Assert.Equal(r.Home("jordan"), c.Home));
        Assert.Equal(2, r.Agy.Total);
        // a "shown" request does not survive being hidden
        r.Agy.BeforeRun = null;
        r.Advance(TimeSpan.FromHours(1));
        r.Run(r.Tick("jordan", visible: true));
        Assert.DoesNotContain(r.Agy.Calls, c => c.Home == r.Home("alex"));
    }

    [Fact]
    public void AShowRequestThatArrivesWhileBusy_IsServedOnTheNextTick()
    {
        var r = NewRig();
        r.Agy.Gate = new TaskCompletionSource();
        var t = r.Tick("alex", visible: true);                 // active only
        Assert.Null(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Agy.Gate.SetResult();
        r.Run(t);
        Assert.Equal(0, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        r.Run(r.Tick("alex", visible: true));                  // plain poll, but the show is still owed
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
    }

    [Fact]
    public void ToggleOff_StartsNothingHidden_AndHidesEveryReading()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        Assert.Equal(3, r.Reader.Current("alex").Count);
        int before = r.Agy.Total;
        r.Reader.Enabled = false;
        Assert.Empty(r.Reader.Current("alex"));
        for (int i = 0; i < 5; i++)
        {
            r.Advance(TimeSpan.FromHours(1));
            Assert.Null(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));
            Assert.Null(r.Tick("alex", visible: false));
        }
        Assert.Equal(before, r.Agy.Total);

        // switched off in the middle of a batch: no further start
        var r2 = NewRig();
        r2.Agy.BeforeRun = (_, _) => r2.Reader.Enabled = false;
        r2.Run(r2.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        Assert.Equal(1, r2.Agy.Total);
    }

    [Fact]
    public void NoAgy_OrTooOld_OrUnknownVersion_StartsNothing()
    {
        foreach (var (exe, ver, unknown) in new (string?, Version?, bool)[]
                 { (null, new Version(1, 5, 28), false), (@"C:\Tools\agy.exe", new Version(1, 5, 21), false), (@"C:\Tools\agy.exe", null, true) })
        {
            var r = NewRig(exe, ver, unknown);
            r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
            Assert.Equal(0, r.Agy.Total);
            Assert.Empty(r.Log);
            Assert.Equal(ConnectStart.Unavailable, r.Connect(r.Profiles[1]));
            Assert.Empty(r.Agy.ConsoleHomes);
        }
    }

    [Fact]
    public void Readings_ActiveExpiresAfter7Minutes_OthersShowTheirAgeUntilTheNextRead()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), OfficialQuotaReader.ActiveInterval);
        Assert.Equal(TimeSpan.FromMinutes(30), OfficialQuotaReader.OtherInterval);
        Assert.Equal(TimeSpan.FromMinutes(30), OfficialQuotaReader.StateMaxAge);
        Assert.Equal(TimeSpan.FromMinutes(7), OfficialQuotaReader.MaxAge);

        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Agy.UsageExit = 3;                                   // every later read fails
        r.Advance(OfficialQuotaReader.MaxAge);
        Assert.Equal(new[] { "alex", "casey", "jordan" }, r.Reader.Current("alex").Select(o => o.ProfileId).OrderBy(x => x));
        r.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { "casey", "jordan" }, r.Reader.Current("alex").Select(o => o.ProfileId).OrderBy(x => x));
        r.Advance(TimeSpan.FromHours(3));
        Assert.Equal(2, r.Reader.Current("alex").Count);       // still shown, with their age, until replaced
        // once jordan becomes the active account, its 3-hour-old reading is no longer drawn
        Assert.DoesNotContain(r.Reader.Current("jordan"), o => o.ProfileId == "jordan");

        // a failed read logs the exit code only
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(new[] { "agy usage --json exit 3" }, r.Log);
    }

    [Fact]
    public void ActiveAccount_IsTheLastSwitchedOneIfRunning_ElseTheOnlyRunningOne()
    {
        var running = new Dictionary<string, List<int>> { ["alex"] = new() { 10 }, ["jordan"] = new() { 11 }, ["casey"] = new() };
        Assert.Equal("jordan", OfficialQuotaReader.ActiveProfileId(running, "jordan"));
        Assert.Null(OfficialQuotaReader.ActiveProfileId(running, "casey"));              // not running, two others are
        Assert.Null(OfficialQuotaReader.ActiveProfileId(running, null));
        running["jordan"].Clear();
        Assert.Equal("alex", OfficialQuotaReader.ActiveProfileId(running, "casey"));
        Assert.Null(OfficialQuotaReader.ActiveProfileId(new Dictionary<string, List<int>>(), "alex"));
    }

    // ---------------- the user-clicked sign-in ----------------

    [Fact]
    public void Connect_OpensExactlyTheVisibleSignIn_InThatAccountsFolder_AndNothingElse()
    {
        var r = NewRig();
        r.Reader.Enabled = false;                              // the title-bar switch does not block the user's own click
        r.Agy.ConsoleGate = new TaskCompletionSource();
        Assert.Equal(ConnectStart.Started, r.Connect(r.Profiles[2]));
        Assert.True(SpinWait.SpinUntil(() => { lock (r.Agy.Calls) return r.Agy.ConsoleHomes.Count == 1; }, 5000));
        Assert.Equal(new[] { r.Home("jordan") }, r.Agy.ConsoleHomes);
        Assert.Equal(0, r.Agy.Total);                           // no hidden command with it
        // a second click while it is open starts nothing
        Assert.Equal(ConnectStart.AlreadyOpen, r.Connect(r.Profiles[3]));
        r.Agy.ConsoleGate.SetResult();
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
        Assert.Single(r.Agy.ConsoleHomes);
        Assert.Equal(0, r.Agy.Total);
    }

    [Fact]
    public void Connect_WaitsForARunningHiddenRead_SoTwoAgyProcessesNeverOverlap()
    {
        var r = NewRig();
        r.Agy.Gate = new TaskCompletionSource();
        var batch = r.Tick("alex", visible: true);
        Assert.NotNull(batch);
        Assert.True(SpinWait.SpinUntil(() => r.Agy.Total == 1, 5000));       // login --status of the batch is running
        var outcome = r.Reader.ConnectAsync(r.Profiles[2]);
        Thread.Sleep(200);
        Assert.Empty(r.Agy.ConsoleHomes);                                       // not yet: the hidden read still runs
        Assert.False(outcome.IsCompleted);                                      // so "opened" is not claimed yet either
        r.Agy.Gate.SetResult();
        r.Run(batch);
        Assert.True(outcome.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(ConnectStart.Started, outcome.Result);
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
        Assert.Equal(new[] { r.Home("jordan") }, r.Agy.ConsoleHomes);
        Assert.Equal(1, r.Agy.MaxConcurrent);
    }

    [Fact]
    public void Connect_ReportsFailed_WhenTheConsoleCannotStart_NeverOpened()
    {
        var r = NewRig();
        r.Agy.ConsoleStartThrows = true;
        Assert.Equal(ConnectStart.Failed, r.Connect(r.Profiles[2]));
        Assert.Empty(r.Agy.ConsoleHomes);
        Assert.Contains("agy login --no-browser failed to start", r.Log);
        Assert.DoesNotContain(r.Log, l => l.Contains("Access is denied"));   // exit codes / fixed text only
        // the slot is free again: a second click is not "already open", and with a working start it opens
        r.Agy.ConsoleStartThrows = false;
        Assert.Equal(ConnectStart.Started, r.Connect(r.Profiles[2]));
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
    }

    [Fact]
    public void AFailedStart_FreesTheSlotBeforeTheFailureIsReported_ASecondClickIsNeverAlreadyOpen()
    {
        // Deterministic: the probe runs inside the reader's failure path (its log call), not after some delay. When the
        // failure is reported, the one agy slot must already be free, or a quick second click gets "already open".
        var r = NewRig();
        r.Agy.ConsoleStartThrowsFor.Add(r.Home("jordan"));
        Task<ConnectStart>? second = null;
        r.OnLog = l => { if (l.Contains("failed to start") && second == null) second = r.Reader.ConnectAsync(r.Profiles[3]); };

        Assert.Equal(ConnectStart.Failed, r.Connect(r.Profiles[2]));
        Assert.NotNull(second);
        Assert.True(second!.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(ConnectStart.Started, second.Result);                  // not AlreadyOpen
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
        Assert.Equal(new[] { r.Home("casey") }, r.Agy.ConsoleHomes);
    }

    [Fact]
    public void ARefreshClickDuringABusyPass_IsKept_AndServedByTheNextPlainTick()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));       // everyone read once
        r.Advance(TimeSpan.FromMinutes(31));
        r.Agy.Gate = new TaskCompletionSource();
        var pass = r.Tick("alex", visible: true);                             // the 5-minute read of the active account
        Assert.NotNull(pass);
        int alexBefore = r.Agy.Count(AgyCommand.UsageJson, r.Home("alex")) + 1;  // the read in flight
        int jordanBefore = r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan"));

        r.Reader.Request(QuotaTrigger.ManualRefresh);                         // the click lands while the pass runs
        Assert.Null(r.Tick("alex", visible: true));                           // the 2 s poll meanwhile: busy
        r.Agy.Gate.SetResult();
        r.Run(pass);
        r.Advance(TimeSpan.FromSeconds(15));

        var next = r.Tick("alex", visible: true);                             // a plain poll; no trigger passed
        Assert.NotNull(next);
        r.Run(next);
        Assert.Equal(jordanBefore + 1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));   // the others: refreshed
        Assert.Equal(alexBefore + 1, r.Agy.Count(AgyCommand.UsageJson, r.Home("alex")));       // the active: refresh floor 10 s
        r.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(r.Tick("alex", visible: true));                           // served once, not forever
    }

    [Fact]
    public void ARefreshRequestedWhileHidden_DoesNotReadTheOthers()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromMinutes(31));
        r.Reader.Request(QuotaTrigger.ManualRefresh);
        r.Reader.SetWindowVisible(false);
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        r.Run(r.Tick("alex", visible: true));                                  // shown again without a new request
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
    }

    [Theory]
    [InlineData(@"-o ""x"" --json")]
    [InlineData(@"--status")]
    [InlineData(@"a""b c")]
    public void AFolderNameWithQuotesOrALeadingDash_StaysOneValue_ArgumentsAndEnvironmentIntact(string folderName)
    {
        var home = Path.Combine(@"C:\Profiles", folderName);
        foreach (var psi in new[]
                 {
                     AgyProcessRunner.BuildStartInfo(@"C:\Tools\agy.exe", AgyCommand.LoginStatus, home),
                     AgyProcessRunner.BuildStartInfo(@"C:\Tools\agy.exe", AgyCommand.UsageJson, home),
                     AgyProcessRunner.BuildConnectStartInfo(@"C:\Tools\agy.exe", home),
                 })
        {
            Assert.Equal(@"C:\Tools\agy.exe", psi.FileName);
            Assert.Equal(string.Empty, psi.Arguments);
            Assert.True(psi.ArgumentList.SequenceEqual(new[] { "login", "--status" })
                        || psi.ArgumentList.SequenceEqual(new[] { "usage", "--json" })
                        || psi.ArgumentList.SequenceEqual(new[] { "login", "--no-browser" }), string.Join(" | ", psi.ArgumentList));
            Assert.DoesNotContain(psi.ArgumentList, a => a.Contains(home) || a.Contains("Profiles"));   // the folder never reaches the command line
            Assert.Equal(home, psi.Environment["HOME"]);
            Assert.Equal(home, psi.Environment["USERPROFILE"]);
            Assert.Equal("true", psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
            Assert.Equal("true", psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.Equal(@"C:\Tools", psi.WorkingDirectory);                   // agy's own folder, never the profile
        }
    }

    [Fact]
    public void Runner_RealProcess_TheSignInConsoleStartsAndIsNoticedWhenItExits_WithAFakeAgy()
    {
        // fake agy: Windows' hostname.exe copied to <temp>\agy.exe; it rejects "login --no-browser" and exits at once
        var hostname = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "hostname.exe");
        Assert.True(File.Exists(hostname));
        var fake = Path.Combine(_tempRoot, "fake", "agy.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.Copy(hostname, fake);
        var home = Path.Combine(_tempRoot, "Profiles", "alex");
        Directory.CreateDirectory(home);
        var t = new AgyProcessRunner().RunConnectConsoleAsync(fake, home);
        Assert.True(t.Wait(TimeSpan.FromSeconds(20)), "the console's exit was not noticed");
        Assert.True(t.IsCompletedSuccessfully);
    }

    [Fact]
    public void NoTickEverOpensTheSignIn_HowEverItIsAsked()
    {
        var r = NewRig();
        foreach (var p in r.Profiles) r.Agy.SignedInAs.Remove(OfficialQuotaReader.ProfileHome(p) ?? "-");   // nobody signed in
        foreach (var trigger in Enum.GetValues<QuotaTrigger>())
            foreach (var visible in new[] { true, false })
                foreach (var active in new[] { "alex", "jordan", null })
                {
                    r.Advance(TimeSpan.FromHours(1));
                    r.Run(r.Tick(active, visible, trigger));
                }
        Assert.Empty(r.Agy.ConsoleHomes);
        Assert.All(r.Agy.Calls, c => Assert.Equal(AgyCommand.LoginStatus, c.Command));   // not connected: status only
    }

    [Fact]
    public void WhileTheSignInIsOpen_NoHiddenStart_AfterItCloses_TheAccountIsReChecked()
    {
        var r = NewRig();
        r.Agy.SignedInAs[r.Home("jordan")] = null;
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        Assert.Equal(OfficialLink.NotConnected, r.Reader.StateOf(r.Profiles[2]));
        int before = r.Agy.Total;

        r.Agy.ConsoleGate = new TaskCompletionSource();
        Assert.Equal(ConnectStart.Started, r.Connect(r.Profiles[2]));
        r.Advance(TimeSpan.FromHours(1));
        Assert.Null(r.Tick("alex", visible: true, QuotaTrigger.ManualRefresh));   // the console holds the one slot
        Assert.Equal(before, r.Agy.Total);

        // the user signed in and closed the console
        r.Agy.SignedInAs[r.Home("jordan")] = Jordan;
        r.Agy.ConsoleGate.SetResult();
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
        r.Advance(TimeSpan.FromSeconds(2));
        r.Run(r.Tick("alex", visible: true));                  // a plain poll is enough for the re-check
        Assert.Equal(OfficialLink.Connected, r.Reader.StateOf(r.Profiles[2]));
        Assert.Equal(1, r.Agy.Count(AgyCommand.UsageJson, r.Home("jordan")));
        Assert.Contains(r.Reader.Current("alex"), o => o.ProfileId == "jordan");
    }

    [Fact]
    public void TheReCheckAfterConnect_DoesNotRun_WhileTheSwitchIsOff_OrTheWindowIsHidden()
    {
        var r = NewRig();
        r.Reader.Enabled = false;
        Assert.Equal(ConnectStart.Started, r.Connect(r.Profiles[2]));
        r.Reader.ConnectInFlight!.GetAwaiter().GetResult();
        for (int i = 0; i < 5; i++)
        {
            r.Advance(TimeSpan.FromMinutes(10));
            Assert.Null(r.Tick("alex", visible: true));
        }
        Assert.Equal(0, r.Agy.Total);

        // switched on but hidden, and jordan is not the active account: still nothing for jordan
        r.Reader.Enabled = true;
        r.Run(r.Tick("alex", visible: false));
        Assert.Equal(0, r.Agy.Count(AgyCommand.LoginStatus, r.Home("jordan")));
        // shown: the owed re-check runs
        r.Run(r.Tick("alex", visible: true));
        Assert.Equal(1, r.Agy.Count(AgyCommand.LoginStatus, r.Home("jordan")));
    }

    // ---------------- tracker: each account's own reading, calibration from all ----------------

    private static string Response(DateTime t, string model, long input) =>
        $"{{\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"{t:yyyy-MM-ddTHH:mm:ssZ}\",\"model\":\"{model}\",\"input_tokens\":{input},\"cache_read_tokens\":0,\"output_tokens\":0}}";

    [Fact]
    public void Tracker_EachAccountGetsItsOwnOfficialBars_AndCalibratesFromEveryReading_EvenAtTheSameInstant()
    {
        var now = T0;
        var profiles = new List<AccountProfile> { new() { Id = "default", DisplayName = "Primary", IsDefaultProfile = true } };
        foreach (var (id, name) in new[] { ("alex", Alex), ("jordan", Jordan), ("casey", Casey) })
        {
            var acc = AccountProfile.CreateIsolated(id, name, "", "#000", Path.Combine(_tempRoot, "T", id));
            profiles.Add(acc);
            var logDir = Path.Combine(acc.RootPath, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
            Directory.CreateDirectory(logDir);
            File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), new[] { Response(now.AddHours(-30), "gemini-4-neon-high", 3_000_000) });
        }
        var tracker = new AccountUsageTracker(Path.Combine(_tempRoot, "ledger.json"), Path.Combine(_tempRoot, "Home"));
        // alex and jordan were read at the same instant; casey has no reading
        var a = AgyOutput.ParseUsage(UsageJson(0.75, now), now)!;
        var j = AgyOutput.ParseUsage(UsageJson(0.25, now), now)!;
        var inputs = new QuotaInputs(null, new[] { new OfficialQuotaForProfile("alex", a), new OfficialQuotaForProfile("jordan", j) });
        var snap = tracker.ComputeSnapshot(profiles, now, inputs);

        QuotaBar Week(string id) => snap.ByProfileId[id].Quota!.First(q => q.Group == QuotaGroup.Gemini).Weekly;
        Assert.Equal((25, true), (Week("alex").Percent, Week("alex").Official));
        Assert.Equal((75, true), (Week("jordan").Percent, Week("jordan").Official));
        Assert.False(Week("casey").Official);
        // one calibration sample from each connected account's reading (3M cost / used share)
        var weekly = snap.CalibrationSamples.Where(s => s.Key.EndsWith("weekly", StringComparison.OrdinalIgnoreCase)).Select(s => Math.Round(s.Limit)).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 4_000_000.0, 12_000_000.0 }, weekly);
        // the same readings again: no second sample
        Assert.Empty(tracker.ComputeSnapshot(profiles, now.AddSeconds(2), inputs).CalibrationSamples);
    }

    // ---------------- page payload ----------------

    [Fact]
    public void Dashboard_CarriesEachAccountsLinkState_PrimaryIsUnavailable()
    {
        Assert.Equal("connected", DashboardStateBuilder.LinkText(OfficialLink.Connected));
        Assert.Equal("mismatch", DashboardStateBuilder.LinkText(OfficialLink.Mismatch));
        Assert.Equal("error", DashboardStateBuilder.LinkText(OfficialLink.Error));
        Assert.Equal("unavailable", DashboardStateBuilder.LinkText(OfficialLink.Unavailable));
        Assert.Equal("none", DashboardStateBuilder.LinkText(OfficialLink.NotConnected));
        Assert.Equal("none", DashboardStateBuilder.LinkText(OfficialLink.Unknown));
    }
}
