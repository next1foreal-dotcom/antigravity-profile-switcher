using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// AGS-8: what one refresh click's official reads came to, reported by the reader to the host. Uses the AGS-7 fake agy
/// and rig (this is the same partial class), so no test starts agy. Identities are synthetic.
/// </summary>
public partial class Ags7QuotaTests
{
    private static RefreshQuotaOutcome OutcomeOf(QuotaRequestTicket ticket)
    {
        Assert.True(ticket.Outcome.Wait(TimeSpan.FromSeconds(10)), "the refresh outcome never arrived");
        return ticket.Outcome.Result;
    }

    /// <summary>Bounded wait, so a broken outcome is a red test, not a hang.</summary>
    private static bool DoneWithin(Task task, int ms) => task.Wait(TimeSpan.FromMilliseconds(ms));

    private static RefreshQuotaOutcome OutcomeOfClick(Task<RefreshQuotaOutcome?> run) => run.Result!.Value;

    [Fact]
    public void Ags8_Read_IsReportedOnlyAfterTheReadFinished_WithTheNewReadTime()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(11));
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.False(ticket.Outcome.IsCompleted);                              // registered, not served yet
        r.Agy.Gate = new TaskCompletionSource();
        var pass = r.Tick("alex", visible: true);
        Assert.NotNull(pass);
        Assert.False(DoneWithin(ticket.Outcome, 200));                         // the read is still running
        r.Agy.Gate.SetResult();
        r.Run(pass);
        Assert.Equal(new RefreshQuotaOutcome(RefreshQuotaResult.Read), OutcomeOf(ticket));
        Assert.Equal(r.Now, r.Reader.Current("alex").Single(o => o.ProfileId == "alex").Reading.ReadAtUtc);
        Assert.Equal("st_refreshedOfficial", StatusMessage.ForRefresh(OutcomeOf(ticket)).Key);
    }

    [Fact]
    public void Ags8_Floor_ActiveReadUnder10sAgo_IsJustNow_AndStartsNoAgy()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(3));
        int before = r.Agy.Total;
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.Null(r.Tick("alex", visible: true));
        var o = OutcomeOf(ticket);
        Assert.Equal(new RefreshQuotaOutcome(RefreshQuotaResult.Floor, 0), o);
        Assert.Equal(before, r.Agy.Total);
        Assert.Equal("st_refreshedFloorJustNow", StatusMessage.ForRefresh(o).Key);
    }

    [Fact]
    public void Ags8_Floor_WithoutARunningAccount_ReportsTheMostRecentConnectedRead()
    {
        var r = NewRig();
        r.Run(r.Tick(null, visible: true, QuotaTrigger.WindowShown));         // every account read at T0
        r.Advance(TimeSpan.FromMinutes(20).Add(TimeSpan.FromSeconds(30)));
        int before = r.Agy.Total;
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.Null(r.Tick(null, visible: true));                              // the 30-minute floor holds
        var o = OutcomeOf(ticket);
        Assert.Equal(new RefreshQuotaOutcome(RefreshQuotaResult.Floor, 20), o);
        Assert.Equal(before, r.Agy.Total);
        var msg = StatusMessage.ForRefresh(o);
        Assert.Equal("st_refreshedFloor", msg.Key);
        Assert.Equal("20", msg.Args["m"]);
    }

    [Fact]
    public void Ags8_NothingConnected_IsThePlainRefreshedLine()
    {
        var r = NewRig();
        foreach (var id in new[] { "alex", "jordan", "casey" }) r.Agy.SignedInAs[r.Home(id)] = null;
        var first = r.Reader.Request(QuotaTrigger.ManualRefresh);
        r.Run(r.Tick("alex", visible: true));                                  // login checks only: nobody connected
        Assert.Equal(RefreshQuotaResult.NothingConnected, OutcomeOf(first).Result);
        r.Advance(TimeSpan.FromMinutes(1));
        var second = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.Null(r.Tick("alex", visible: true));                           // nothing due at all
        Assert.Equal(RefreshQuotaResult.NothingConnected, OutcomeOf(second).Result);
        Assert.Equal("st_refreshed", StatusMessage.ForRefresh(OutcomeOf(second)).Key);
        // no agy on this machine: nothing connected either
        var none = NewRig(exe: null);
        var t = none.Reader.Request(QuotaTrigger.ManualRefresh);
        none.Run(none.Tick("alex", visible: true));
        Assert.Equal(RefreshQuotaResult.NothingConnected, OutcomeOf(t).Result);
        Assert.Equal(0, none.Agy.Total);
    }

    [Fact]
    public void Ags8_Off_IsReportedAtOnce_AndAWaitingClickLearnsItWhenTheSwitchTurnsOff()
    {
        var r = NewRig();
        r.Reader.Enabled = false;
        var off = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.True(off.Outcome.IsCompleted);
        Assert.Equal(RefreshQuotaResult.Off, OutcomeOf(off).Result);
        Assert.Null(r.Tick("alex", visible: true));
        Assert.Equal(0, r.Agy.Total);
        Assert.Equal("st_refreshed", StatusMessage.ForRefresh(OutcomeOf(off)).Key);

        var r2 = NewRig();
        var waiting = r2.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.False(waiting.Outcome.IsCompleted);
        r2.Reader.Enabled = false;
        Assert.Null(r2.Tick("alex", visible: true));
        Assert.Equal(RefreshQuotaResult.Off, OutcomeOf(waiting).Result);
        Assert.Equal(0, r2.Agy.Total);
    }

    [Fact]
    public void Ags8_Failed_UsageErrorOrLoginError()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(11));
        r.Agy.UsageExit = 3;
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        r.Run(r.Tick("alex", visible: true));
        var o = OutcomeOf(ticket);
        Assert.Equal(RefreshQuotaResult.Failed, o.Result);
        Assert.Equal("st_refreshedReadFailed", StatusMessage.ForRefresh(o).Key);

        var e = NewRig();
        e.Agy.LoginExitOverride[e.Home("alex")] = 7;
        var t = e.Reader.Request(QuotaTrigger.ManualRefresh);
        e.Run(e.Tick("alex", visible: false));
        Assert.Equal(RefreshQuotaResult.Failed, OutcomeOf(t).Result);
    }

    [Fact]
    public void Ags8_AClickWhileAReadRuns_IsReportedByTheTickThatServesIt_AndEachClickHasItsOwnTicket()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromMinutes(6));
        r.Agy.Gate = new TaskCompletionSource();
        var poll = r.Tick("alex", visible: true);                             // the 5-minute read, not caused by the click
        Assert.NotNull(poll);
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        var again = r.Reader.Request(QuotaTrigger.ManualRefresh);              // a second click before the tick
        Assert.NotSame(ticket.Outcome, again.Outcome);
        Assert.Null(r.Tick("alex", visible: true));                           // busy
        r.Agy.Gate.SetResult();
        r.Run(poll);
        Assert.False(DoneWithin(ticket.Outcome, 200));                        // that read was not this click's
        r.Advance(TimeSpan.FromSeconds(15));
        r.Run(r.Tick("alex", visible: true));                                  // serves both clicks
        Assert.Equal(RefreshQuotaResult.Read, OutcomeOf(ticket).Result);
        Assert.Equal(RefreshQuotaResult.Read, OutcomeOf(again).Result);
    }

    [Fact]
    public void Ags8R1_AClickAfterTheCap_DoesNotReportTheEarlierClicksReads()
    {
        // AGS-8-CR1 m4: click 1's reads are still running when its 35 s cap fires; click 2 must wait for a tick of its own
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(11));
        r.Agy.Gate = new TaskCompletionSource();
        var first = r.Reader.Request(QuotaTrigger.ManualRefresh);
        var firstPass = r.Tick("alex", visible: true);                       // click 1 served: its read runs (gated)
        Assert.NotNull(firstPass);
        var second = r.Reader.Request(QuotaTrigger.ManualRefresh);           // click 2, after click 1's cap
        Assert.NotSame(first.Outcome, second.Outcome);
        r.Agy.UsageExit = 3;                                                  // whatever click 2 reads will fail
        r.Agy.Gate.SetResult();
        r.Run(firstPass);
        Assert.Equal(RefreshQuotaResult.Failed, OutcomeOf(first).Result);    // click 1's own read (exit 3 by now)
        Assert.False(DoneWithin(second.Outcome, 200));                        // not click 1's result
        r.Advance(TimeSpan.FromSeconds(11));
        r.Agy.UsageExit = 0;
        r.Run(r.Tick("alex", visible: true));                                 // the tick that serves click 2
        Assert.Equal(RefreshQuotaResult.Read, OutcomeOf(second).Result);
    }

    [Theory]
    [InlineData(59.9, RefreshQuotaResult.Floor, 0, "st_refreshedFloorJustNow")]
    [InlineData(60.0, RefreshQuotaResult.Floor, 1, "st_refreshedFloor")]
    public void Ags8R1_TheFloorMinute_Boundary(double seconds, RefreshQuotaResult result, int minutes, string key)
    {
        // AGS-8-CR1 m3: 59.9 s is "just checked", 60 s is "1 minute ago"
        var r = NewRig();
        r.Run(r.Tick(null, visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(seconds));
        var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
        Assert.Null(r.Tick(null, visible: true));
        var o = OutcomeOf(ticket);
        Assert.Equal(new RefreshQuotaOutcome(result, minutes), o);
        var msg = StatusMessage.ForRefresh(o);
        Assert.Equal(key, msg.Key);
        if (minutes > 0) Assert.Equal("1", msg.Args["m"]);
    }

    [Fact]
    public void Ags8_TheCapFires_WhileTheClicksReadIsStillRunning()
    {
        var r = NewRig();
        r.Run(r.Tick("alex", visible: true, QuotaTrigger.WindowShown));
        r.Advance(TimeSpan.FromSeconds(11));
        var asked = new List<TimeSpan>();
        var cap = new TaskCompletionSource();
        var click = new RefreshClick(d => { lock (asked) asked.Add(d); return cap.Task; });
        r.Agy.Gate = new TaskCompletionSource();
        Task? pass = null;
        var run = click.RunAsync(async () =>
        {
            var ticket = r.Reader.Request(QuotaTrigger.ManualRefresh);
            pass = r.Tick("alex", visible: true);
            return await ticket.Outcome;
        });
        Assert.NotNull(pass);
        Assert.True(click.Busy);
        cap.SetResult();                                                        // 35 s pass; agy is still reading
        Assert.True(DoneWithin(run, 10_000), "the cap did not end the click");
        var timedOut = OutcomeOfClick(run);
        Assert.Equal(RefreshQuotaResult.TimedOut, timedOut.Result);
        Assert.False(pass!.IsCompleted);
        Assert.False(click.Busy);
        Assert.Equal(new[] { TimeSpan.FromSeconds(35) }, asked);
        Assert.Equal("st_refreshedReadFailed", StatusMessage.ForRefresh(timedOut).Key);
        r.Agy.Gate.SetResult();
        r.Run(pass);
    }
}

/// <summary>AGS-8: the refresh button's gate, its 35 s cap, the footer keys, and the host wiring.</summary>
public class Ags8RefreshClickTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AntigravitySwitcher.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("AntigravitySwitcher.sln not found above test output.");
    }

    [Fact]
    public async Task TheCap_Is35Seconds_FromTheClick_AndEndsTheClick()
    {
        Assert.Equal(TimeSpan.FromSeconds(35), RefreshClick.Cap);
        var asked = new List<TimeSpan>();
        var cap = new TaskCompletionSource();
        var click = new RefreshClick(d => { asked.Add(d); return cap.Task; });
        var never = new TaskCompletionSource<RefreshQuotaOutcome>();
        var run = click.RunAsync(() => never.Task);
        Assert.Equal(new[] { TimeSpan.FromSeconds(35) }, asked);               // armed at the click
        Assert.True(click.Busy);
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        cap.SetResult();
        Assert.Equal(new RefreshQuotaOutcome(RefreshQuotaResult.TimedOut), await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(click.Busy);
    }

    [Fact]
    public async Task ClicksWhileBusy_StartNothing_AndTheNextClickAfterwardsRuns()
    {
        int calls = 0;
        var work = new TaskCompletionSource<RefreshQuotaOutcome>();
        var click = new RefreshClick(_ => new TaskCompletionSource().Task);    // the cap never fires here
        var first = click.RunAsync(() => { calls++; return work.Task; });
        var second = click.RunAsync(() => { calls++; return work.Task; });
        var third = click.RunAsync(() => { calls++; return work.Task; });
        Assert.True(second.IsCompleted && third.IsCompleted);
        Assert.Null(await second);
        Assert.Null(await third);
        Assert.Equal(1, calls);
        work.SetResult(new RefreshQuotaOutcome(RefreshQuotaResult.Read));
        Assert.Equal(RefreshQuotaResult.Read, (await first.WaitAsync(TimeSpan.FromSeconds(5)))!.Value.Result);
        Assert.False(click.Busy);
        var again = click.RunAsync(() => { calls++; return Task.FromResult(new RefreshQuotaOutcome(RefreshQuotaResult.Off)); });
        await again.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AFailingClick_FreesTheButton()
    {
        var click = new RefreshClick(_ => new TaskCompletionSource().Task);
        var run = click.RunAsync(() => throw new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(click.Busy);
    }

    [Theory]
    [InlineData(RefreshQuotaResult.Read, 0, "st_refreshedOfficial", "ok")]
    [InlineData(RefreshQuotaResult.Floor, 7, "st_refreshedFloor", "info")]
    [InlineData(RefreshQuotaResult.Floor, 0, "st_refreshedFloorJustNow", "info")]
    [InlineData(RefreshQuotaResult.Off, 0, "st_refreshed", "info")]
    [InlineData(RefreshQuotaResult.NothingConnected, 0, "st_refreshed", "info")]
    [InlineData(RefreshQuotaResult.Failed, 0, "st_refreshedReadFailed", "attention")]
    [InlineData(RefreshQuotaResult.TimedOut, 0, "st_refreshedReadFailed", "attention")]
    public void TheFooter_SaysWhatHappened(RefreshQuotaResult result, int minutes, string key, string tone)
    {
        var msg = StatusMessage.ForRefresh(new RefreshQuotaOutcome(result, minutes));
        Assert.Equal(key, msg.Key);
        Assert.Equal(tone, msg.Tone);
        Assert.Contains(key, StatusMessage.AllKeys);
        if (key == "st_refreshedFloor") Assert.Equal("7", msg.Args["m"]);
    }

    [Fact]
    public void AllKeys_HoldsTheRefreshKeys_AndTheAgs7ConnectKeys()
    {
        foreach (var k in new[] { "st_refreshedOfficial", "st_refreshedFloor", "st_refreshedFloorJustNow", "st_refreshedReadFailed",
                                  "st_connectOpening", "st_connectFailed" })
            Assert.Contains(k, StatusMessage.AllKeys);
        Assert.Contains(StatusMessage.ConnectOpening("A").Key, StatusMessage.AllKeys);
        Assert.Contains(StatusMessage.ConnectFailed().Key, StatusMessage.AllKeys);
    }

    // ---------- AGS-8 R1 (CR1 M2): the footer has one owner ----------

    [Fact]
    public void Footer_AnotherActionDuringTheClick_Wins_AndNoPassRepostsTheOlderLine()
    {
        var footer = new FooterStatus();
        var old = StatusMessage.Active("A");
        footer.Set(old);
        var atClick = footer.Read().Seq;                                      // the click starts
        var passDuringClick = footer.Read();                                  // a poll pass captures the old line
        var newer = StatusMessage.Switching("B");
        footer.Set(newer);                                                    // another action writes its own line
        Assert.True(footer.IsStale(passDuringClick));                         // that pass must not post the old line
        Assert.False(footer.SetIfUnchangedSince(atClick, StatusMessage.RefreshedOfficial()));   // the click's late line loses
        Assert.Same(newer, footer.Read().Message);
        Assert.False(footer.IsStale(footer.Read()));
    }

    [Fact]
    public void Footer_WithoutAnotherWrite_TheClicksLineIsWritten_AndOlderPassesAreStale()
    {
        var footer = new FooterStatus();
        footer.Set(StatusMessage.Active("A"));
        var atClick = footer.Read().Seq;
        var passBefore = footer.Read();
        var line = StatusMessage.RefreshedReadFailed();
        Assert.True(footer.SetIfUnchangedSince(atClick, line));
        Assert.Same(line, footer.Read().Message);
        Assert.True(footer.IsStale(passBefore));                              // a pass built before it does not post
        Assert.False(footer.SetIfUnchangedSince(atClick, StatusMessage.RefreshedOfficial()));   // a second write with the same mark loses
        // the same message object written again still counts as a new write (the old ReferenceEquals guard did not)
        var mark = footer.Read().Seq;
        footer.Set(line);
        Assert.False(footer.SetIfUnchangedSince(mark, StatusMessage.RefreshedOfficial()));
    }

    // Host wiring the test project cannot execute (WPF): structural on purpose. The behaviour is tested above in Core.
    [Fact]
    public void Host_RunsTheClickThroughTheGate_AwaitsTheReadersOutcome_AndAlwaysTellsThePageItIsDone()
    {
        var host = Regex.Replace(File.ReadAllText(Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "MainWindow.xaml.cs")), @"//[^\n]*", "");
        var refresh = Regex.Match(host, @"case ""refresh"":(.*?)break;", RegexOptions.Singleline);
        Assert.True(refresh.Success, "refresh case not found");
        var body = refresh.Groups[1].Value;
        Assert.Matches(@"_refreshClick\.RunAsync\(async \(\) =>[\s\S]*_officialQuota\.Request\(QuotaTrigger\.ManualRefresh\);[\s\S]*return await ticket\.Outcome;", body);
        Assert.Contains("StatusMessage.ForRefresh(", body);
        Assert.Matches(@"finally \{ PostRefreshDone\(\); \}", body);
        // the footer has one owner: no raw field, every write through SetStatus, the click writes only if nothing newer
        Assert.DoesNotContain("_status", host);
        Assert.Single(Regex.Matches(host, @"_footer\.Set\("));
        Assert.Matches(@"private void SetStatus\(StatusMessage\? message\) => _footer\.Set\(message\);", host);
        Assert.Matches(@"var footerAtClick = _footer\.Read\(\)\.Seq;[\s\S]*_refreshClick\.RunAsync", body);
        Assert.Matches(@"_footer\.SetIfUnchangedSince\(footerAtClick, StatusMessage\.ForRefresh\(done\)\)\)\s*await RefreshDashboardAsync\(\);", body);
        Assert.Matches(@"if \(_footer\.IsStale\(footer\)\) return true;\s*var envelope", host);
        Assert.Matches(@"private void PostRefreshDone\(\)[\s\S]{0,200}""\{\\""type\\"":\\""refreshDone\\""\}""", host);
    }
}
