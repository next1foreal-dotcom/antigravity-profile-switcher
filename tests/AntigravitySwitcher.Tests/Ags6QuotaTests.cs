using System.Diagnostics;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// AGS-6: fixed windows, calibration, the agy parsers, the process runner's refusals, the 5-minute throttle and the
/// settings switch, and the tracker end to end. No test starts the real agy: the reader gets a fake runner, and the
/// one real-process test starts a copy of Windows' hostname.exe renamed agy.exe in a temp folder.
/// Identities are synthetic (example.com / example.org).
/// </summary>
public class Ags6QuotaTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "AgAgs6Tests_" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan H5 = TimeSpan.FromHours(5);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public Ags6QuotaTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // Real `agy usage --json` output (agy 1.5.27/1.5.28) as given in the package; it carries no e-mail.
    private const string UsageFixture = """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-weekly","window":"weekly","remaining_fraction":0.0362,"reset_time":"2026-12-12T21:51:26Z"},{"id":"gemini-5h","window":"5h","remaining_fraction":1,"reset_time":"2026-12-10T22:13:21Z"}]},{"name":"Claude and GPT models","buckets":[{"id":"3p-weekly","window":"weekly","remaining_fraction":0,"reset_time":"2026-12-12T20:21:20Z"},{"id":"3p-5h","window":"5h","disabled":true,"remaining_fraction":1}]}]}}}""";
    private static readonly DateTime FixtureReadAt = new(2026, 12, 11, 22, 13, 0, DateTimeKind.Utc);
    // The same real payload, read 1 h later. Both weekly resets (2026-12-12) are then in the future and inside the next
    // week, so they are plausible anchors. The gemini-5h reset (2026-12-10T22:13Z) is a day before the read: it is no
    // anchor, and the Gemini 5h bar falls back to the estimate. 3p-5h is disabled and has no reset.
    private static readonly DateTime FixtureReadAtPlus1h = FixtureReadAt.AddHours(1);

    // ---------------- fixed windows ----------------

    [Fact]
    public void FixedWindow_StartsAtTheFirstResponse_AndResetsExactlyOneDurationLater()
    {
        var times = new[] { T0.AddHours(1), T0.AddHours(2), T0.AddHours(4) };
        var now = T0.AddHours(3);
        var start = FixedWindows.LatestStart(null, times, H5, now);
        Assert.Equal(T0.AddHours(1), start);                       // the 4 h response is in the future: ignored
        var open = FixedWindows.Open(start, H5, now);
        Assert.Equal((T0.AddHours(1), T0.AddHours(6)), open);
    }

    [Fact]
    public void FixedWindow_RollsOver_AtTheFirstResponseAfterTheEnd_NotAtTheEnd()
    {
        // window 1: 00:00-05:00. A response at 05:00 exactly opens window 2 at 05:00; at 04:59 it is still window 1.
        var times = new[] { T0, T0.AddHours(4).AddMinutes(59), T0.AddHours(5), T0.AddHours(7) };
        Assert.Equal(T0, FixedWindows.LatestStart(null, times.Take(2), H5, T0.AddHours(8)));
        Assert.Equal(T0.AddHours(5), FixedWindows.LatestStart(null, times, H5, T0.AddHours(8)));
        Assert.Equal((T0.AddHours(5), T0.AddHours(10)), FixedWindows.Open(T0.AddHours(5), H5, T0.AddHours(8)));
        // at the reset moment the window is closed: no usage, no reset time
        Assert.Null(FixedWindows.Open(T0.AddHours(5), H5, T0.AddHours(10)));
    }

    [Fact]
    public void FixedWindow_AGapLongerThanTheWindow_StartsTheNextWindowAtTheNextResponse()
    {
        var times = new[] { T0, T0.AddHours(1), T0.AddHours(12), T0.AddHours(13) };
        // between 05:00 and 12:00 nothing is open
        Assert.Null(FixedWindows.Open(FixedWindows.LatestStart(null, times, H5, T0.AddHours(9)), H5, T0.AddHours(9)));
        var start = FixedWindows.LatestStart(null, times, H5, T0.AddHours(14));
        Assert.Equal(T0.AddHours(12), start);                     // not 05:00 or 10:00: windows do not tile the clock
        Assert.Equal(T0.AddHours(17), FixedWindows.Open(start, H5, T0.AddHours(14))!.Value.Reset);
        var events = times.Select(t => (t, 10.0)).ToList();
        Assert.Equal(20, FixedWindows.CostBetween(events, start!.Value, T0.AddHours(14)));

        // weekly: a 10-day gap
        var week = new[] { T0, T0.AddDays(2), T0.AddDays(12) };
        Assert.Equal(T0.AddDays(12), FixedWindows.LatestStart(null, week, Week, T0.AddDays(13)));
        Assert.Null(FixedWindows.Open(T0, Week, T0.AddDays(9)));
    }

    [Fact]
    public void FixedWindow_AKnownStart_IsKept_AndEarlierResponsesDoNotMoveIt()
    {
        var anchor = T0.AddHours(2);
        var times = new[] { T0, T0.AddHours(3) };
        Assert.Equal(anchor, FixedWindows.LatestStart(anchor, times, H5, T0.AddHours(4)));
        Assert.Equal(T0.AddHours(8), FixedWindows.LatestStart(anchor, times.Append(T0.AddHours(8)), H5, T0.AddHours(9)));
        Assert.Null(FixedWindows.LatestStart(null, Array.Empty<DateTime>(), H5, T0));
    }

    [Fact]
    public void FixedWindow_AnEndedOfficialAnchor_IsKept_SoNoPhantomWindowOpensFromEarlierOrInWindowEvents()
    {
        // R3-1: Google's window [t0, t0+5h) held the t0+4.5h response and has closed by t0+6h. The anchor stays in
        // force after its window ends: the t0-1h event is before it and is ignored, the t0+4.5h event is inside it,
        // so no new window opens and nothing is open at t0+6h. Dropping an ended anchor would rebuild the chain from
        // t0-1h and open a phantom window at t0+4.5h (reset t0+9.5h).
        var times = new[] { T0.AddHours(-1), T0.AddHours(4.5) };
        var now = T0.AddHours(6);
        var start = FixedWindows.LatestStart(T0, times, H5, now);
        Assert.Equal(T0, start);
        Assert.Null(FixedWindows.Open(start, H5, now));
    }

    // ---------------- calibration ----------------

    [Fact]
    public void Calibration_LimitIsLocalCostOverTheUsedFraction_AndSkipsWeakReadings()
    {
        Assert.Equal(1000, QuotaCalibration.Sample(500, 0.5)!.Value, 6);
        Assert.Equal(400, QuotaCalibration.Sample(400, 0)!.Value, 6);
        Assert.Equal(56_417_495 / (1 - 0.0362), QuotaCalibration.Sample(56_417_495, 0.0362)!.Value, 3);
        Assert.Equal(2000, QuotaCalibration.Sample(100, 0.95)!.Value, 6);   // exactly 0.95 still counts
        Assert.Null(QuotaCalibration.Sample(100, 0.951));                  // > 0.95: skip
        Assert.Null(QuotaCalibration.Sample(100, 1));
        Assert.Null(QuotaCalibration.Sample(0, 0.5));                      // no local cost: skip
        Assert.Null(QuotaCalibration.Sample(-5, 0.5));
        Assert.Null(QuotaCalibration.Sample(100, -0.1));
        Assert.Null(QuotaCalibration.Sample(double.NaN, 0.5));
    }

    [Fact]
    public void Calibration_MovingAverage_FirstSampleIsTakenAsIs_ThenAlphaPointThree()
    {
        Assert.Equal(0.3, QuotaCalibration.Alpha);
        Assert.Equal(1000, QuotaCalibration.Update(null, 1000));
        Assert.Equal(1000, QuotaCalibration.Update(0, 1000));
        Assert.Equal(1300, QuotaCalibration.Update(1000, 2000), 6);       // 1000 + 0.3 x 1000
        Assert.Equal(1210, QuotaCalibration.Update(1300, 1000), 6);       // 1300 - 0.3 x 300
        Assert.Equal("PRO|claude-gpt|5h", QuotaCalibration.Key("pro", QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour));
        Assert.Equal("ULTRA|gemini|weekly", QuotaCalibration.Key("ULTRA", QuotaGroup.Gemini, QuotaWindow.Weekly));
        Assert.Equal("PRO|gemini|weekly", QuotaCalibration.Key(null, QuotaGroup.Gemini, QuotaWindow.Weekly));
    }

    // ---------------- agy output parsers ----------------

    [Fact]
    public void ParseUsage_RealShape_MapsAllFourBuckets_DisabledAndPastAndMissingResets()
    {
        var r = AgyOutput.ParseUsage(UsageFixture, FixtureReadAt)!;
        Assert.Equal(4, r.Buckets.Count);

        var gw = r.Find(QuotaGroup.Gemini, QuotaWindow.Weekly)!;
        Assert.Equal(0.0362, gw.RemainingFraction, 6);
        Assert.Equal(new DateTime(2026, 12, 12, 21, 51, 26, DateTimeKind.Utc), gw.ResetUtc);
        Assert.Equal(DateTimeKind.Utc, gw.ResetUtc!.Value.Kind);
        Assert.False(gw.Disabled);

        var g5 = r.Find(QuotaGroup.Gemini, QuotaWindow.FiveHour)!;
        Assert.Equal(1, g5.RemainingFraction);
        Assert.Equal(new DateTime(2026, 12, 10, 22, 13, 21, DateTimeKind.Utc), g5.ResetUtc);   // a day before the reading

        var cw = r.Find(QuotaGroup.ClaudeGpt, QuotaWindow.Weekly)!;
        Assert.Equal(0, cw.RemainingFraction);
        Assert.Equal(new DateTime(2026, 12, 12, 20, 21, 20, DateTimeKind.Utc), cw.ResetUtc);

        var c5 = r.Find(QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour)!;
        Assert.True(c5.Disabled);
        Assert.Null(c5.ResetUtc);
    }

    [Fact]
    public void ParseUsage_The1970Reset_IsDropped_AndBadPayloadsGiveNothing()
    {
        var json = UsageFixture.Replace("\"reset_time\":\"2026-12-10T22:13:21Z\"", "\"reset_time\":\"1970-01-01T00:00:00Z\"");
        Assert.Null(AgyOutput.ParseUsage(json, FixtureReadAt)!.Find(QuotaGroup.Gemini, QuotaWindow.FiveHour)!.ResetUtc);

        Assert.Null(AgyOutput.ParseUsage(null, FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage("", FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage("not json", FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage("[1,2]", FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage("""{"status":"ERROR","command":{"data":{"groups":[]}}}""", FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage(UsageFixture.Replace("\"SUCCESS\"", "\"FAILED\""), FixtureReadAt));
        Assert.Null(AgyOutput.ParseUsage("""{"status":"SUCCESS","command":{"data":{"groups":[{"buckets":[{"id":"other","remaining_fraction":0.5}]}]}}}""", FixtureReadAt));
        // a bucket with a non-numeric fraction is left out (that bar then uses the estimate), the rest still parse
        var broken = AgyOutput.ParseUsage(UsageFixture.Replace("\"remaining_fraction\":0.0362", "\"remaining_fraction\":\"x\""), FixtureReadAt)!;
        Assert.Null(broken.Find(QuotaGroup.Gemini, QuotaWindow.Weekly));
        Assert.Equal(3, broken.Buckets.Count);
        // out-of-range fractions are clamped
        Assert.Equal(1, AgyOutput.ParseUsage(UsageFixture.Replace("0.0362", "1.7"), FixtureReadAt)!.Find(QuotaGroup.Gemini, QuotaWindow.Weekly)!.RemainingFraction);
    }

    [Theory]
    [InlineData("Signed in as someone@example.com (Google OAuth).", "someone@example.com")]
    [InlineData("Signed in as Some.One+x@example.org (Google OAuth).\r\n", "Some.One+x@example.org")]
    [InlineData("info: checking\nSigned in as a.b@example.com.", "a.b@example.com")]
    [InlineData("Signed in as a.b@example.com", "a.b@example.com")]
    [InlineData("Not signed in.", null)]
    [InlineData("Signed in as (Google OAuth).", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseLoginEmail_TakesTheAddressAfterSignedInAs(string? output, string? expected)
    {
        Assert.Equal(expected, AgyOutput.ParseLoginEmail(output));
    }

    [Fact]
    public void MatchProfile_NeedsExactlyOneProfile_CaseInsensitive_ByNameNoteOrVaultFolder()
    {
        var a = AccountProfile.CreateIsolated("a", "alex.sample@example.com", "", "#000", @"C:\Vault\alex.sample@example.com");
        var b = AccountProfile.CreateIsolated("b", "Work", "jordan.test@example.org", "#000", @"C:\Vault\Account 2");
        var c = AccountProfile.CreateIsolated("c", "Casey", "", "#000", @"C:\Vault\casey@example.com");
        var profiles = new[] { a, b, c };
        Assert.Equal("a", OfficialQuotaReader.MatchProfile("ALEX.SAMPLE@EXAMPLE.COM", profiles));
        Assert.Equal("b", OfficialQuotaReader.MatchProfile("jordan.test@example.org", profiles));
        Assert.Equal("c", OfficialQuotaReader.MatchProfile("casey@example.com", profiles));
        Assert.Null(OfficialQuotaReader.MatchProfile("nobody@example.com", profiles));
        Assert.Null(OfficialQuotaReader.MatchProfile("sample@example.com", profiles));     // no substring matches
        Assert.Null(OfficialQuotaReader.MatchProfile(null, profiles));
        var dup = AccountProfile.CreateIsolated("d", "Alex again", "alex.sample@example.com", "#000", @"C:\Vault\d");
        Assert.Null(OfficialQuotaReader.MatchProfile("alex.sample@example.com", profiles.Append(dup).ToList()));   // two: none
    }

    // ---------------- process runner ----------------

    [Fact]
    public void Runner_OnlyBuildsTheTwoFixedCommands_ByAbsolutePathToAgyExe_NoWindow_AutoUpdateOff()
    {
        var exe = Path.Combine(_tempRoot, "bin", "agy.exe");
        var login = AgyProcessRunner.BuildStartInfo(exe, AgyCommand.LoginStatus);
        Assert.Equal(new[] { "login", "--status" }, login.ArgumentList);
        Assert.Equal(string.Empty, login.Arguments);
        Assert.Equal(exe, login.FileName);
        Assert.True(login.CreateNoWindow);
        Assert.False(login.UseShellExecute);
        Assert.True(login.RedirectStandardOutput && login.RedirectStandardError);
        Assert.Equal("true", login.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        Assert.Equal(new[] { "usage", "--json" }, AgyProcessRunner.BuildStartInfo(exe, AgyCommand.UsageJson).ArgumentList);
        Assert.Equal(TimeSpan.FromSeconds(30), AgyCommands.Timeout);

        // anything else is refused before a process could start
        Assert.Throws<ArgumentOutOfRangeException>(() => AgyCommands.Arguments((AgyCommand)2));
        Assert.Throws<ArgumentOutOfRangeException>(() => AgyProcessRunner.BuildStartInfo(exe, (AgyCommand)7));
        Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildStartInfo("agy.exe", AgyCommand.LoginStatus));
        Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildStartInfo(Path.Combine(_tempRoot, "cmd.exe"), AgyCommand.LoginStatus));
        Assert.Throws<ArgumentException>(() => AgyProcessRunner.BuildStartInfo("", AgyCommand.UsageJson));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new AgyProcessRunner().RunAsync(exe, (AgyCommand)3)).GetAwaiter().GetResult();
        Assert.Equal(new[] { AgyCommand.LoginStatus, AgyCommand.UsageJson }, Enum.GetValues<AgyCommand>());
    }

    [Fact]
    public void Runner_RealProcess_CapturesExitCodeAndOutput_WithAFakeAgy()
    {
        // fake agy: Windows' hostname.exe copied to <temp>\agy.exe. It ignores/rejects our arguments and exits at once.
        var hostname = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "hostname.exe");
        Assert.True(File.Exists(hostname));
        var fake = Path.Combine(_tempRoot, "fake", "agy.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.Copy(hostname, fake);

        var r = new AgyProcessRunner().RunAsync(fake, AgyCommand.LoginStatus).GetAwaiter().GetResult();
        Assert.False(r.TimedOut);
        Assert.Equal(1, r.ExitCode);                      // hostname.exe refuses arguments with exit code 1 (and no output)
        Assert.Equal("", r.StdOut + r.StdErr);
    }

    [Fact]
    public void Locator_PrefersPath_ThenLocalAppData_AlwaysAbsolute()
    {
        var onPath = Path.Combine(_tempRoot, "p2", "agy.exe");
        var local = Path.Combine(_tempRoot, "la", "agy", "bin", "agy.exe");
        var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { onPath, local, Path.Combine("rel", "agy.exe") };
        var path = string.Join(Path.PathSeparator, "rel", Path.Combine(_tempRoot, "p1"), "\"" + Path.Combine(_tempRoot, "p2") + "\"");
        Assert.Equal(onPath, AgyLocator.Find(path, Path.Combine(_tempRoot, "la"), exists.Contains));
        Assert.Equal(local, AgyLocator.Find("rel", Path.Combine(_tempRoot, "la"), exists.Contains));
        Assert.Null(AgyLocator.Find("rel", null, exists.Contains));
        Assert.Null(AgyLocator.Find(null, Path.Combine(_tempRoot, "none"), exists.Contains));
    }

    [Fact]
    public void VersionProbe_ReadsTheNewestChangelogHeading_FromTheBinary_WithoutRunningIt()
    {
        var f = Path.Combine(_tempRoot, "v", "agy.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        var filler = new byte[(1 << 20) - 31 - 4];   // the "## 1.5.27" heading straddles the 1 MB read boundary
        using (var fs = File.Create(f))
        {
            fs.Write(System.Text.Encoding.ASCII.GetBytes("MZ junk 1.9.9 ## 1.5.9 ## x.y.z"));
            fs.Write(filler);
            fs.Write(System.Text.Encoding.ASCII.GetBytes("## 1.5.27\n- notes\n## 1.5.26\n##1.6.0 ## 1.5.100000"));
        }
        Assert.Equal(new Version(1, 5, 27), AgyVersionProbe.NewestChangelogHeading(f));
        Assert.Equal(new Version(1, 5, 27), AgyVersionProbe.Probe(f));
        Assert.Null(AgyVersionProbe.Probe(Path.Combine(_tempRoot, "missing.exe")));
        Assert.Equal(new Version(1, 5, 22), AgyVersionProbe.TryParse("agy 1.5.22 (abc)"));
        Assert.Null(AgyVersionProbe.TryParse("dev"));
    }

    // ---------------- reader: throttle, single flight, toggle, matching ----------------

    private sealed class FakeAgy : IAgyRunner
    {
        public readonly List<AgyCommand> Calls = new();
        public string LoginOut = "Signed in as alex.sample@example.com (Google OAuth).";
        public int LoginExit = 0;
        public string UsageOut = UsageFixture;
        public int UsageExit = 0;
        public bool Throw;
        public TaskCompletionSource? Gate;

        public async Task<AgyRunResult> RunAsync(string agyExePath, AgyCommand command, CancellationToken ct = default)
        {
            AgyCommands.Arguments(command);   // same refusal as the real runner
            lock (Calls) Calls.Add(command);
            if (Gate != null) await Gate.Task;
            if (Throw) throw new InvalidOperationException("boom");
            return command == AgyCommand.LoginStatus
                ? new AgyRunResult(LoginExit, LoginOut, "", false)
                : new AgyRunResult(UsageExit, UsageOut, "", false);
        }
    }

    private static readonly AccountProfile[] Profiles =
    {
        AccountProfile.CreateIsolated("alex", "alex.sample@example.com", "", "#000", @"C:\Vault\alex"),
        AccountProfile.CreateIsolated("jordan", "jordan.test@example.org", "", "#000", @"C:\Vault\jordan"),
    };

    private (OfficialQuotaReader Reader, FakeAgy Agy, Func<DateTime> Clock, Action<TimeSpan> Advance, List<string> Log) NewReader(
        string? exe = @"C:\Tools\agy.exe", Version? version = null)
    {
        var now = FixtureReadAt;
        var agy = new FakeAgy();
        var log = new List<string>();
        var reader = new OfficialQuotaReader(agy, () => exe, _ => version ?? new Version(1, 5, 28), () => now, log.Add);
        return (reader, agy, () => now, d => now += d, log);
    }

    [Fact]
    public void Reader_ReadsOnce_ThenWaitsFiveMinutes_AndAManualRefreshGetsOneMore()
    {
        var (reader, agy, _, advance, log) = NewReader();

        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Equal(new[] { AgyCommand.LoginStatus, AgyCommand.UsageJson }, agy.Calls);
        Assert.Equal("alex", reader.Current()!.ProfileId);
        Assert.Empty(log);                                   // success logs nothing

        for (int i = 0; i < 149; i++)                        // the 2-second poll for 4 min 58 s
        {
            advance(TimeSpan.FromSeconds(2));
            Assert.Null(reader.TryStart(Profiles));
        }
        Assert.Equal(2, agy.Calls.Count);
        advance(TimeSpan.FromSeconds(2));                    // 5 min
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Equal(4, agy.Calls.Count);

        advance(TimeSpan.FromSeconds(30));
        Assert.Null(reader.TryStart(Profiles));              // poll: still throttled
        reader.TryStart(Profiles, manual: true)!.GetAwaiter().GetResult();
        Assert.Equal(6, agy.Calls.Count);
        advance(TimeSpan.FromSeconds(3));
        Assert.Null(reader.TryStart(Profiles, manual: true));   // a double click is one read
    }

    [Fact]
    public void Reader_OneReadAtATime_EvenForManualRefresh()
    {
        var (reader, agy, _, advance, _) = NewReader();
        agy.Gate = new TaskCompletionSource();
        var first = reader.TryStart(Profiles);
        Assert.NotNull(first);
        advance(TimeSpan.FromMinutes(10));
        Assert.Null(reader.TryStart(Profiles));
        Assert.Null(reader.TryStart(Profiles, manual: true));
        agy.Gate.SetResult();
        first!.GetAwaiter().GetResult();
        Assert.Equal(2, agy.Calls.Count);
    }

    [Fact]
    public void Reader_ToggleOff_StartsNoProcess_AndHidesTheReading()
    {
        var (reader, agy, _, advance, _) = NewReader();
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.NotNull(reader.Current());

        reader.Enabled = false;
        Assert.Null(reader.Current());
        for (int i = 0; i < 5; i++)
        {
            advance(TimeSpan.FromMinutes(10));
            Assert.Null(reader.TryStart(Profiles));
            Assert.Null(reader.TryStart(Profiles, manual: true));
        }
        Assert.Equal(2, agy.Calls.Count);

        // switched off between the two launches of a read: the second one is not started
        var (r2, agy2, _, _, _) = NewReader();
        agy2.Gate = new TaskCompletionSource();
        var t = r2.TryStart(Profiles)!;
        Assert.True(SpinWait.SpinUntil(() => { lock (agy2.Calls) return agy2.Calls.Count == 1; }, 5000));
        r2.Enabled = false;
        agy2.Gate.SetResult();
        t.GetAwaiter().GetResult();
        Assert.Equal(new[] { AgyCommand.LoginStatus }, agy2.Calls);
    }

    [Fact]
    public void Reader_NoAgy_OrTooOld_OrUnknownVersion_StartsNothing_AndLogsNothing()
    {
        foreach (var (exe, ver) in new (string?, Version?)[] { (null, new Version(1, 5, 28)), (@"C:\Tools\agy.exe", new Version(1, 5, 21)) })
        {
            var (reader, agy, _, _, log) = NewReader(exe, ver);
            reader.TryStart(Profiles)!.GetAwaiter().GetResult();
            Assert.Empty(agy.Calls);
            Assert.Empty(log);
            Assert.Null(reader.Current());
        }
        var unknown = new FakeAgy();
        var r = new OfficialQuotaReader(unknown, () => @"C:\Tools\agy.exe", _ => null, () => FixtureReadAt);
        r.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Empty(unknown.Calls);
    }

    [Fact]
    public void Reader_FailuresKeepTheLastGoodReadingForTheThrottlePlusTwoMinutes_AndLogOnlyTheExitCode()
    {
        // N-3: MaxAge is MinInterval + 2 min, so a reading is shown only while it is the newest one the throttle allows
        Assert.Equal(TimeSpan.FromMinutes(5), OfficialQuotaReader.MinInterval);
        Assert.Equal(TimeSpan.FromMinutes(2), OfficialQuotaReader.MaxAgeGrace);
        Assert.Equal(OfficialQuotaReader.MinInterval + TimeSpan.FromMinutes(2), OfficialQuotaReader.MaxAge);

        var (reader, agy, _, advance, log) = NewReader();
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        var good = reader.Current();
        Assert.NotNull(good);

        advance(TimeSpan.FromMinutes(5));
        agy.UsageExit = 3;
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Same(good, reader.Current());
        Assert.Equal(new[] { "agy usage --json exit 3" }, log);

        advance(TimeSpan.FromMinutes(5));
        agy.UsageExit = 0; agy.UsageOut = "{\"unexpected\":true}";
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Null(reader.Current());                      // 10 min old: past MaxAge (7 min), back to the estimate

        advance(TimeSpan.FromMinutes(5));
        agy.UsageExit = 3;
        reader.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Null(reader.Current());                      // 15 min old: still expired

        // the exact boundary: shown up to MaxAge, gone one second later
        var (r1, a1, _, adv1, _) = NewReader();
        r1.TryStart(Profiles)!.GetAwaiter().GetResult();
        var first = r1.Current();
        adv1(OfficialQuotaReader.MaxAge);
        Assert.Same(first, r1.Current());
        adv1(TimeSpan.FromSeconds(1));
        Assert.Null(r1.Current());
        Assert.Equal(2, a1.Calls.Count);

        // a failed read after 5 min keeps it, since 5 min < 7 min
        var (r4, a4, _, adv4, _) = NewReader();
        r4.TryStart(Profiles)!.GetAwaiter().GetResult();
        adv4(TimeSpan.FromMinutes(5));
        a4.UsageExit = 3;
        r4.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.NotNull(r4.Current());

        // signed out / unknown account / two matches: no usage launch, no reading
        var (r2, agy2, _, _, log2) = NewReader();
        agy2.LoginExit = 1;
        r2.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Equal(new[] { AgyCommand.LoginStatus }, agy2.Calls);
        Assert.Equal(new[] { "agy login --status exit 1" }, log2);
        var (r3, agy3, _, _, _) = NewReader();
        agy3.LoginOut = "Signed in as nobody@example.com (Google OAuth).";
        r3.TryStart(Profiles)!.GetAwaiter().GetResult();
        Assert.Equal(new[] { AgyCommand.LoginStatus }, agy3.Calls);
        Assert.Null(r3.Current());
        Assert.DoesNotContain(log.Concat(log2), l => l.Contains('@'));
    }

    // ---------------- tracker end to end ----------------

    private static string Response(DateTime t, string model, long input, long cache = 0, long output = 0) =>
        $"{{\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"{t:yyyy-MM-ddTHH:mm:ssZ}\",\"model\":\"{model}\",\"input_tokens\":{input},\"cache_read_tokens\":{cache},\"output_tokens\":{output}}}";

    private (AccountUsageTracker Tracker, List<AccountProfile> Profiles, string Transcript) TrackerWithOneAccount(string ledger = "ledger.json")
    {
        var acc = AccountProfile.CreateIsolated("alex", "alex.sample@example.com", "", "#000", Path.Combine(_tempRoot, "Alex"));
        var profiles = new List<AccountProfile> { new() { Id = "default", DisplayName = "Primary", IsDefaultProfile = true }, acc };
        var logDir = Path.Combine(acc.RootPath, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        return (new AccountUsageTracker(Path.Combine(_tempRoot, ledger), Path.Combine(_tempRoot, "Home")), profiles, Path.Combine(logDir, "transcript.jsonl"));
    }

    [Fact]
    public void Tracker_SplitsGroupsByModel_UsesCost_FixedWindows_AndTheResetTime()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[]
        {
            Response(now.AddDays(-2), "claude-opus-5-5-medium", 400_000, 0, 20_000),     // weekly window opens here
            Response(now.AddHours(-2), "claude-opus-5-5-medium", 100_000, 1_000_000, 10_000), // 5h opens here
            Response(now.AddHours(-1), "gemini-4-neon-high", 2_000_000, 0, 100_000),
            Response(now.AddHours(-1), "orchestrator-x", 930_000),
        });

        var m = tracker.ComputeSnapshot(profiles, now).ByProfileId["alex"];
        Assert.Equal(new[] { QuotaGroup.ClaudeGpt, QuotaGroup.Gemini }, m.Quota!.Select(q => q.Group));
        var c = m.Quota![0];
        // 5h: 100k + 0.1 x 1M + 5 x 10k = 250k of 1.03M = 24%; weekly: (400k + 100k) + 250k = 750k of 2.05M = 37%
        Assert.Equal(24, c.FiveHour.Percent);
        Assert.Equal(TimeSpan.FromHours(3), c.FiveHour.ResetIn);
        Assert.Equal(37, c.Weekly.Percent);
        Assert.Equal(TimeSpan.FromDays(5), c.Weekly.ResetIn);
        Assert.False(c.FiveHour.Official || c.Weekly.Official);
        var g = m.Quota[1];
        // 2M + 5 x 100k + 930k = 3.43M of 29.3M = 12%; of 58.5M = 6%
        Assert.Equal(12, g.FiveHour.Percent);
        Assert.Equal(6, g.Weekly.Percent);
        Assert.Equal(TimeSpan.FromHours(4), g.FiveHour.ResetIn);
        Assert.Equal(TimeSpan.FromHours(3), m.ResetIn);          // the soonest open 5h reset (Claude/GPT)

        // after the 5h reset with no new response: 0%, no reset time; the weekly bar keeps its count
        var later = tracker.ComputeSnapshot(profiles, now.AddHours(4)).ByProfileId["alex"];
        Assert.Equal(0, later.Quota![1].FiveHour.Percent);
        Assert.Null(later.Quota[1].FiveHour.ResetIn);
        Assert.Equal(6, later.Quota[1].Weekly.Percent);
        // a week after the first response the weekly window has reset too
        var nextWeek = tracker.ComputeSnapshot(profiles, now.AddDays(5)).ByProfileId["alex"];
        Assert.Equal(0, nextWeek.Quota![0].Weekly.Percent);
        Assert.Null(nextWeek.Quota[0].Weekly.ResetIn);
    }

    [Fact]
    public void Tracker_RemembersTheWindowStart_SoItDoesNotSlideWhenOldResponsesLeaveTheLogs()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[]
        {
            Response(now.AddDays(-6), "gemini-4-neon-high", 1_000_000),
            Response(now.AddDays(-1), "gemini-4-neon-high", 1_000_000),
        });
        var first = tracker.ComputeSnapshot(profiles, now).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal(TimeSpan.FromDays(1), first.ResetIn);
        tracker.SaveLedger(now);

        // the old conversation is gone (deleted, or past the scanned history); a new tracker reads the saved start
        File.WriteAllLines(transcript, new[] { Response(now.AddDays(-1), "gemini-4-neon-high", 1_000_000) });
        var fresh = new AccountUsageTracker(Path.Combine(_tempRoot, "ledger.json"), Path.Combine(_tempRoot, "Home"));
        var again = fresh.ComputeSnapshot(profiles, now.AddMinutes(1)).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1), again.ResetIn);   // not 6 days from the -1 d response
    }

    [Fact]
    public void Tracker_OfficialReading_ReplacesTheEstimateForThatAccountOnly_AndYieldsCalibrationOnce()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var other = AccountProfile.CreateIsolated("jordan", "jordan.test@example.org", "", "#000", Path.Combine(_tempRoot, "Jordan"));
        profiles.Add(other);
        var now = FixtureReadAt;
        File.WriteAllLines(transcript, new[]
        {
            Response(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), "gemini-4-neon-high", 50_000_000),   // in the official Gemini week
            Response(new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc), "gemini-4-neon-high", 9_000_000),    // before it: not counted
            Response(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), "claude-opus-5-5-medium", 2_000_000),
        });
        var reading = AgyOutput.ParseUsage(UsageFixture, FixtureReadAtPlus1h)!;
        var inputs = new QuotaInputs(new Dictionary<string, double>(), new OfficialQuotaForProfile("alex", reading));

        var snap = tracker.ComputeSnapshot(profiles, now, inputs);
        var alex = snap.ByProfileId["alex"].Quota!;
        Assert.True(alex[0].FiveHour.Disabled && alex[0].FiveHour.Official);
        Assert.Equal(100, alex[0].FiveHour.Percent);
        Assert.Null(alex[0].FiveHour.ResetIn);
        Assert.Equal(100, alex[0].Weekly.Percent);
        Assert.Equal(new DateTime(2026, 12, 12, 20, 21, 20, DateTimeKind.Utc) - now, alex[0].Weekly.ResetIn);        Assert.Equal(0, alex[1].FiveHour.Percent);                // reset already passed: refilled, so the estimate
        Assert.Null(alex[1].FiveHour.ResetIn);                    // (no Gemini response in the last 5h: no window)
        Assert.False(alex[1].FiveHour.Official);
        Assert.Equal(96, alex[1].Weekly.Percent);                 // 1 - 0.0362
        Assert.All(snap.ByProfileId["jordan"].Quota!, q => Assert.False(q.FiveHour.Official || q.Weekly.Official));

        // calibration: only non-disabled buckets with a future reset and remaining <= 0.95
        var samples = snap.CalibrationSamples!.ToDictionary(s => s.Key, s => s.Limit);
        Assert.Equal(new[] { "PRO|claude-gpt|weekly", "PRO|gemini|weekly" }, samples.Keys.OrderBy(k => k));
        Assert.Equal(50_000_000 / (1 - 0.0362), samples["PRO|gemini|weekly"], 3);
        Assert.Equal(2_000_000, samples["PRO|claude-gpt|weekly"], 3);

        // the same reading is not counted twice
        Assert.Empty(tracker.ComputeSnapshot(profiles, now.AddSeconds(2), inputs).CalibrationSamples!);
    }

    [Fact]
    public void Tracker_UsesTheCalibratedLimit_ForEveryAccountOfThatTier()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[] { Response(now.AddHours(-1), "gpt-6.1-sol", 500_000) });
        var cal = new Dictionary<string, double> { ["PRO|claude-gpt|weekly"] = 1_000_000 };
        var m = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(cal, null)).ByProfileId["alex"];
        Assert.Equal(50, m.Quota![0].Weekly.Percent);
        Assert.Equal(49, m.Quota[0].FiveHour.Percent);            // 500k / 1.03M seed
    }

    private static OfficialQuotaReading Reading(DateTime readAt, params OfficialBucket[] buckets) => new(readAt, buckets);

    [Fact]
    public void Tracker_OfficialBar_KeepsMovingWithLocalUseAfterTheRead_ClampedAt100()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var readAt = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        var reading = Reading(readAt, new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.Weekly, 0.5, readAt.AddDays(3), false));
        var cal = new Dictionary<string, double> { ["PRO|gemini|weekly"] = 10_000_000 };
        var inputs = new QuotaInputs(cal, new OfficialQuotaForProfile("alex", reading));
        File.WriteAllLines(transcript, new[]
        {
            Response(readAt.AddHours(-3), "gemini-4-neon-high", 4_000_000),   // before the read: already in Google's 50%
            Response(readAt.AddMinutes(1), "gemini-4-neon-high", 1_000_000),  // after it: 1M of the 10M limit = +10%
        });

        var at = tracker.ComputeSnapshot(profiles, readAt, inputs).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal((50, true, TimeSpan.Zero), (at.Percent, at.Official, at.OfficialAge));
        var later = tracker.ComputeSnapshot(profiles, readAt.AddMinutes(5), inputs).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal((60, true, TimeSpan.FromMinutes(5)), (later.Percent, later.Official, later.OfficialAge));
        Assert.Equal(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(5), later.ResetIn);

        File.AppendAllLines(transcript, new[] { Response(readAt.AddMinutes(6), "gemini-4-neon-high", 9_000_000) });
        var over = tracker.ComputeSnapshot(profiles, readAt.AddMinutes(7), inputs).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal((100, "crit"), (over.Percent, over.Level));
    }

    /// <summary>
    /// F2 / N-1.4 / N-5: the payload omits Claude/GPT 5h, and that group has no open local window at all. The bar must
    /// then show that group's OWN estimate: 0% and no reset. It must never borrow the Gemini 5h reset (the other group's
    /// reset is open and is the sooner one, so any row-level or soonest-of-both derivation would leak it).
    /// The second half is the other direction: a bucket whose reset already passed falls back to the group's own
    /// estimate too.
    /// </summary>
    [Fact]
    public void Tracker_APayloadMissing3p5h_LeavesThatBarAnEstimate_WithNoResetOfItsOwn_AndAPastResetFallsBackToo()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[]
        {
            // Claude/GPT: a response 8 h ago only, so its 5h window is closed at now (no open local window).
            Response(now.AddHours(-8), "claude-opus-5-5-medium", 515_000),
            // Gemini: 2.93M 2 h ago = 10% of the 29.3M 5h seed, and a weekly response for a weekly bar
            Response(now.AddHours(-2), "gemini-4-neon-high", 2_930_000),
        });
        var reading = Reading(now.AddMinutes(-1),
            new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 0.25, now.AddDays(2), false),
            new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.Weekly, 0.9, now.AddDays(4), false),
            // Gemini 5h: an official bucket whose reset has already passed (refilled since the read)
            new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.FiveHour, 0.2, now.AddMinutes(-30), false));
        var m = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(null, new OfficialQuotaForProfile("alex", reading))).ByProfileId["alex"];
        var q = m.Quota!;

        // the missing bucket: Claude/GPT 5h shows its own estimate, 0%, and no reset at all
        Assert.False(q[0].FiveHour.Official);
        Assert.Equal(0, q[0].FiveHour.Percent);
        Assert.Null(q[0].FiveHour.ResetIn);
        Assert.False(q[0].FiveHour.Disabled);

        // the other group's own 5h reset (2.93M = 10%) is not applied to the empty group, and the Gemini 5h bucket
        // whose reset passed falls back to the Gemini estimate: its own open window, not the reading's stale reset
        Assert.Equal(10, q[1].FiveHour.Percent);
        Assert.Equal(TimeSpan.FromHours(3), q[1].FiveHour.ResetIn);
        Assert.False(q[1].FiveHour.Official);

        // the row-level summary is derived from the drawn bars only: the one open 5h window is Gemini's
        Assert.Equal(10, m.LoadPercent5h);
        Assert.Equal(TimeSpan.FromHours(3), m.ResetIn);
        // ... and with no open 5h window in either group, the row has no reset and 0% (not the other group's value)
        var none = tracker.ComputeSnapshot(profiles, now.AddHours(4), new QuotaInputs(null, null)).ByProfileId["alex"];
        Assert.Null(none.ResetIn);
        Assert.Equal(0, none.LoadPercent5h);
        Assert.All(none.Quota!, g => Assert.Null(g.FiveHour.ResetIn));
        // weekly bars are unaffected: both official
        Assert.Equal((75, true), (q[0].Weekly.Percent, q[0].Weekly.Official));
        Assert.Equal((10, true), (q[1].Weekly.Percent, q[1].Weekly.Official));
    }

    [Fact]
    public void Tracker_AnImplausibleFutureReset_DoesNotReanchorOrPinTheWindow()
    {
        // N-1: a weekly bucket reporting a reset 29 days out. Its implied start (reset - 7 d) is 22 days in the future,
        // after the read, so no window can have started there: implausible, so no anchor is stored. This test alone
        // does not pin the tracker guard (LatestStart ignores a future anchor, and Bar overwrites it in the ledger when
        // the group has events); the two Tracker_AnImplausibleReset_* tests below do.
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[] { Response(now.AddDays(-2), "claude-opus-5-5-medium", 400_000) });

        // baseline: no reading at all
        var before = tracker.ComputeSnapshot(profiles, now).ByProfileId["alex"].Quota![0].Weekly;
        Assert.Equal(TimeSpan.FromDays(5), before.ResetIn);

        var reading = Reading(now,
            new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 0.10, now.AddDays(29), false),
            new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.Weekly, 0.10, now.AddDays(6), false));
        var snap = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(null, new OfficialQuotaForProfile("alex", reading)));
        var withReading = snap.ByProfileId["alex"].Quota![0].Weekly;
        Assert.True(withReading.Official);             // the official bucket itself is still displayed as it is
        Assert.Equal(TimeSpan.FromDays(29), withReading.ResetIn);

        // ... and the implausible reset persists nothing: with the reading gone, the weekly window keeps its local start
        var after = tracker.ComputeSnapshot(profiles, now.AddMinutes(4), new QuotaInputs(null, null)).ByProfileId["alex"].Quota![0].Weekly;
        Assert.False(after.Official);
        Assert.Equal(TimeSpan.FromDays(5) - TimeSpan.FromMinutes(4), after.ResetIn);
        // the ledger is only written every 15 s of heartbeat churn; the window start kept for the local window is the
        // computed one, which is saved by that same path, so what is checked is that no implausible anchor was taken
        tracker.SaveLedger(now.AddMinutes(4));
        var saved = File.ReadAllText(Path.Combine(_tempRoot, "ledger.json"));
        Assert.DoesNotContain($"{now.AddDays(22):O}", saved, StringComparison.Ordinal);
        Assert.DoesNotContain($"{now.AddDays(29):O}", saved, StringComparison.Ordinal);
    }

    [Fact]
    public void Tracker_AnImplausibleReset_AtOrBeforeTheRead_StoresNoAnchor()
    {
        // R3-2: a Gemini 5h reset 2 h before the read implies a start 7 h ago. Taken as an anchor, it would hold the
        // -4 h response in a window that closed 2 h ago and open a new one at -1 h (10%, reset in 4 h). Rejected,
        // the window opens at the -4 h response and holds both (20%, reset in 1 h).
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[]
        {
            Response(now.AddHours(-4), "gemini-4-neon-high", 2_930_000),   // 10% of the 29.3M 5h seed
            Response(now.AddHours(-1), "gemini-4-neon-high", 2_930_000),
        });
        var reading = Reading(now, new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.FiveHour, 0.2, now.AddHours(-2), false));
        var bar = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(null, new OfficialQuotaForProfile("alex", reading)))
            .ByProfileId["alex"].Quota![1].FiveHour;
        Assert.False(bar.Official);                    // the reset has passed: the estimate is drawn
        Assert.Equal(TimeSpan.FromHours(1), bar.ResetIn);
        Assert.Equal(20, bar.Percent);
    }

    [Fact]
    public void Tracker_AnImplausibleReset_MoreThanOneWindowAfterTheRead_StoresNoAnchor()
    {
        // R3-2: a Gemini 5h reset 8 h after the read implies a start 3 h after it. The group has no response yet, so
        // nothing would overwrite such an anchor in the ledger; at +4 h it would be in the past and trusted, so a
        // response at +3.5 h would land in a window "started" at +3 h (reset in 4 h). Rejected, the response opens
        // its own window (reset in 4.5 h).
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[] { Response(now.AddDays(-2), "claude-opus-5-5-medium", 400_000) });
        var reading = Reading(now, new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.FiveHour, 0.5, now.AddHours(8), false));
        var official = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(null, new OfficialQuotaForProfile("alex", reading)))
            .ByProfileId["alex"].Quota![1].FiveHour;
        Assert.True(official.Official);                // Google's bucket itself is still drawn as it is

        File.AppendAllLines(transcript, new[] { Response(now.AddHours(3.5), "gemini-4-neon-high", 2_930_000) });
        var bar = tracker.ComputeSnapshot(profiles, now.AddHours(4), new QuotaInputs(null, null)).ByProfileId["alex"].Quota![1].FiveHour;
        Assert.False(bar.Official);
        Assert.Equal(TimeSpan.FromHours(4.5), bar.ResetIn);
        Assert.Equal(10, bar.Percent);
    }

    [Fact]
    public void Tracker_AStoredStart_InTheFutureIsNoAnchor_AndOneInForceIsHonoured()
    {
        // N-1: a stored start that is still in force is honoured; one that lies in the future is treated as no anchor
        // and must not pin the window or swallow the burst after it. (An ended start is kept as an anchor: see
        // Tracker_AnEndedStoredStart_OpensNoPhantomWindow_TheBarIsEmpty. The round-2 "ended" half was removed in
        // R3-2: it passed on round-1 code as well, so it pinned nothing.)
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        var acc = AccountProfile.CreateIsolated("alex", "alex.sample@example.com", "", "#000", Path.Combine(_tempRoot, "Alex"));
        var profiles = new List<AccountProfile> { new() { Id = "default", DisplayName = "Primary", IsDefaultProfile = true }, acc };
        var logDir = Path.Combine(acc.RootPath, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        var transcript = Path.Combine(logDir, "transcript.jsonl");
        // one gemini response an hour ago: alone it opens a 5h window at now - 1 h and a weekly one too
        File.WriteAllLines(transcript, new[] { Response(now.AddHours(-1), "gemini-4-neon-high", 2_930_000) });   // 10% of the 5h seed

        AccountUsageTracker WithStoredStart(string name, DateTime start)
        {
            var path = Path.Combine(_tempRoot, name);
            File.WriteAllText(path, $$"""{ "Intervals": [], "TierOverrides": {}, "WindowStarts": { "alex|gemini|5h": "{{start:O}}" } }""");
            return new AccountUsageTracker(path, Path.Combine(_tempRoot, "Home"));
        }

        // a start in the future is no anchor
        var future = WithStoredStart("ledger-future.json", now.AddHours(1)).ComputeSnapshot(profiles, now).ByProfileId["alex"].Quota![1].FiveHour;
        Assert.Equal(10, future.Percent);
        Assert.Equal(TimeSpan.FromHours(4), future.ResetIn);

        // a start that is still in force is honoured: the window is counted from it, its reset is start + 5 h
        var kept = WithStoredStart("ledger-kept.json", now.AddHours(-4)).ComputeSnapshot(profiles, now).ByProfileId["alex"].Quota![1].FiveHour;
        Assert.Equal(10, kept.Percent);
        Assert.Equal(TimeSpan.FromHours(1), kept.ResetIn);
    }

    [Fact]
    public void Tracker_AnEndedStoredStart_OpensNoPhantomWindow_TheBarIsEmpty()
    {
        // R3-1 end to end: the stored Gemini 5h start is 6 h ago, so its window closed 1 h ago. The -7 h response is
        // before that start and the -1.5 h response is inside it, so nothing is open now: 0% and no reset. A tracker
        // that dropped the ended anchor would open a window at -1.5 h and show a 3:30 reset.
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        var acc = AccountProfile.CreateIsolated("alex", "alex.sample@example.com", "", "#000", Path.Combine(_tempRoot, "Alex"));
        var profiles = new List<AccountProfile> { new() { Id = "default", DisplayName = "Primary", IsDefaultProfile = true }, acc };
        var logDir = Path.Combine(acc.RootPath, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), new[]
        {
            Response(now.AddHours(-7), "gemini-4-neon-high", 2_930_000),
            Response(now.AddHours(-1.5), "gemini-4-neon-high", 2_930_000),
        });
        var ledger = Path.Combine(_tempRoot, "ledger-ended-anchor.json");
        File.WriteAllText(ledger, $$"""{ "Intervals": [], "TierOverrides": {}, "WindowStarts": { "alex|gemini|5h": "{{now.AddHours(-6):O}}" } }""");

        var bar = new AccountUsageTracker(ledger, Path.Combine(_tempRoot, "Home")).ComputeSnapshot(profiles, now).ByProfileId["alex"].Quota![1].FiveHour;
        Assert.Null(bar.ResetIn);
        Assert.Equal(0, bar.Percent);
        Assert.False(bar.Official);
    }

    [Fact]
    public void Tracker_TheOfficialSinceBoundary_IsExclusiveAtTheRead_AndTheAgeIsRounded()
    {
        // N-2: a response exactly at ReadAtUtc is already inside Google's number, so it is not added again. The
        // weekly reset here is 6 days out, which is a plausible anchor, so the local weekly window is the official
        // one and the official bar is drawn (a narrower reset is implausible, see N-1).
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var readAt = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[] { Response(readAt, "gemini-4-neon-high", 1_000_000) });
        var reading = Reading(readAt, new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.Weekly, 0.5, readAt.AddDays(6), false));
        var cal = new Dictionary<string, double> { ["PRO|gemini|weekly"] = 10_000_000 };
        var inputs = new QuotaInputs(cal, new OfficialQuotaForProfile("alex", reading));

        var w = tracker.ComputeSnapshot(profiles, readAt, inputs).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal(50, w.Percent);                   // not 60: the response on the read second is not counted twice
        Assert.Equal(TimeSpan.Zero, w.OfficialAge);
        // the weekly bar's reset: Google's plausible anchor (start + 7 d); see the age note below
        Assert.Equal(TimeSpan.FromHours(144), w.ResetIn);

        // the age is rounded to whole minutes, never floored: 5 min 31 s reads as 6 minutes
        var later = tracker.ComputeSnapshot(profiles, readAt.AddSeconds(331), inputs).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal(TimeSpan.FromMinutes(6), later.OfficialAge);
        Assert.Equal(50, later.Percent);
        Assert.Equal(TimeSpan.FromMinutes(6), AccountUsageTracker.RoundToMinutes(TimeSpan.FromSeconds(330.0)));
        Assert.Equal(TimeSpan.FromMinutes(2), AccountUsageTracker.RoundToMinutes(TimeSpan.FromSeconds(149)));
        Assert.Equal(TimeSpan.FromMinutes(2), AccountUsageTracker.RoundToMinutes(TimeSpan.FromSeconds(119.6)));   // floored would be 1
        // the bound is exclusive: a reading one tick after the response is not counted in "since", while the local
        // cost after any read still moves the bar (OfficialBar is where that term enters, so it is checked directly)
        var readingAfterTheResponse = new OfficialQuotaReading(readAt.AddTicks(1), reading.Buckets);
        var justAfter = tracker.ComputeSnapshot(profiles, readAt.AddSeconds(1),
            new QuotaInputs(cal, new OfficialQuotaForProfile("alex", readingAfterTheResponse))).ByProfileId["alex"].Quota![1].Weekly;
        Assert.Equal(50, justAfter.Percent);
        Assert.Equal(TimeSpan.Zero, justAfter.OfficialAge);           // rounded to the minute
        Assert.Equal(60, AccountUsageTracker.OfficialBar(reading.Buckets[0], readAt.AddHours(2), readingAfterTheResponse.ReadAtUtc, 0.1).Percent);
        Assert.Equal(50, w.Percent);                                  // the response AT the read is in Google's number
    }

    [Fact]
    public void Tracker_OfficialReading_ReanchorsAndCalibratesEveryBucketOncePerProfile()
    {
        var (tracker, profiles, transcript) = TrackerWithOneAccount();
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllLines(transcript, new[]
        {
            Response(now.AddDays(-3), "claude-opus-5-5-medium", 1_000_000),
            Response(now.AddHours(-1), "claude-opus-5-5-medium", 400_000),
        });
        // Google says the Claude/GPT week started 1 day ago (resets in 6 days), not at the -3 d response,
        // and the 5h window started 2 hours ago: only the 400k from -1 h is in either window; the 1M at -3 d is before
        // both starts, so it is counted in neither (both samples below are 400k / 0.4)
        var reading = Reading(now,
            new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 0.6, now.AddDays(6), false),
            new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, 0.6, now.AddHours(3), false));
        var snap = tracker.ComputeSnapshot(profiles, now, new QuotaInputs(null, new OfficialQuotaForProfile("alex", reading)));

        var samples = snap.CalibrationSamples!;
        Assert.Equal(new[] { "PRO|claude-gpt|5h", "PRO|claude-gpt|weekly" }, samples.Select(s => s.Key).OrderBy(k => k));
        Assert.Equal(1_000_000, samples.Single(s => s.Key == "PRO|claude-gpt|weekly").Limit, 3);  // 400k / 0.4: the -3 d one is outside
        Assert.Equal(1_000_000, samples.Single(s => s.Key == "PRO|claude-gpt|5h").Limit, 3);

        // the weekly and 5h anchors stay after the reading is gone, and the estimate uses Google's window starts:
        // 20 min later both re-anchored windows are still open (weekly started 1 d ago, 5h started 2 h ago), so the
        // resets below come from those stored starts, not from the -1 h response.
        var after = tracker.ComputeSnapshot(profiles, now.AddMinutes(20), new QuotaInputs(null, null)).ByProfileId["alex"].Quota![0];
        Assert.False(after.Weekly.Official || after.FiveHour.Official);
        Assert.Equal(TimeSpan.FromDays(6) - TimeSpan.FromMinutes(20), after.Weekly.ResetIn);  // anchored 1 d ago
        Assert.Equal(TimeSpan.FromHours(3) - TimeSpan.FromMinutes(20), after.FiveHour.ResetIn);   // anchored 2 h ago
        Assert.Equal(20, after.Weekly.Percent);                   // 400k of the 2.05M weekly seed
        Assert.Equal(39, after.FiveHour.Percent);                // 400k of the 1.03M 5h seed
    }

    [Fact]
    public void OfficialBar_MapsRemainingToUsed_DisabledToTheLimit()
    {
        var now = FixtureReadAt;
        var b = AccountUsageTracker.OfficialBar(new OfficialBucket(QuotaGroup.Gemini, QuotaWindow.Weekly, 0.5, now.AddHours(2), false), now);
        Assert.Equal((50, "ok", TimeSpan.FromHours(2), false, true), (b.Percent, b.Level, b.ResetIn, b.Disabled, b.Official));
        var d = AccountUsageTracker.OfficialBar(new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour, 1, null, true), now);
        Assert.Equal((100, "crit", (TimeSpan?)null, true), (d.Percent, d.Level, d.ResetIn, d.Disabled));
        var full = AccountUsageTracker.OfficialBar(new OfficialBucket(QuotaGroup.ClaudeGpt, QuotaWindow.Weekly, 0, now.AddDays(1), false), now);
        Assert.Equal("crit", full.Level);
    }
}
