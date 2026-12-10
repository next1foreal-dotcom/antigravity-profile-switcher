using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>AGS-4 review round 1 (docs/reviews/AGS-4-CR1.md): B1, M2, M4.</summary>
public class PrivacyRoundTwoTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ags4-r2-" + Guid.NewGuid().ToString("N"));

    public PrivacyRoundTwoTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private SwitcherEngine NewEngine() =>
        new(Path.Combine(_tempRoot, "config.json"), Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe", new NoopProcessController());

    // ---- B1: a mask is never persisted as a new account's name ----

    [Theory]
    [InlineData("••••", true)]
    [InlineData("  •• • ", true)]
    [InlineData("al•••••@e•••.com", true)]
    [InlineData("A••••", true)]
    [InlineData("张••••", true)]
    [InlineData("Account 5", false)]
    [InlineData("alex.sample@example.com", false)]
    [InlineData("Bob • Work", false)]
    [InlineData("", false)]
    public void IsMaskLike_RecognisesWhatMaskNameProduces(string name, bool expected)
    {
        Assert.Equal(expected, PrivacyMask.IsMaskLike(name));
    }

    [Fact]
    public void IsMaskLike_IsTrueForEveryMaskNameOutput()
    {
        foreach (var raw in new[] { "alex.sample@example.com", "a@x.io", "Work Account", "张三的号", "Account 5" })
            Assert.True(PrivacyMask.IsMaskLike(PrivacyMask.MaskName(raw)), raw);
    }

    [Theory]
    [InlineData("al•••••@e•••.com")]
    [InlineData("A••••")]
    [InlineData("•••")]
    public void AddProfile_RefusesAMaskedName_AndPersistsNothing(string masked)
    {
        var engine = NewEngine();
        int before = engine.Config.Profiles.Count;

        Assert.Throws<MaskedNameException>(() => engine.AddProfile(masked, "", "#6366F1"));

        Assert.Equal(before, engine.Config.Profiles.Count);
        Assert.Equal(before, NewEngine().Config.Profiles.Count);                       // nothing written to the config
        var profilesRoot = Path.Combine(_tempRoot, "Profiles");
        Assert.False(Directory.Exists(profilesRoot) && Directory.EnumerateDirectories(profilesRoot).Any(), "no vault folder created");
    }

    [Fact]
    public void AddProfile_StillAcceptsARealName()
    {
        var engine = NewEngine();
        var created = engine.AddProfile("alex.sample@example.com", "", "#6366F1");
        Assert.Equal("alex.sample@example.com", created.DisplayName);
    }

    [Fact]
    public void NameIsMaskStatus_IsAHostStatusKey()
    {
        var st = StatusMessage.NameIsMask();
        Assert.Contains(st.Key, StatusMessage.AllKeys);
        Assert.Equal(StatusMessage.ToneError, st.Tone);
    }

    // ---- M2: the real identity is only revealed while privacy mode is on ----

    private static readonly AccountProfile[] Profiles =
    {
        AccountProfile.CreateDefault(),
        AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "my laptop", "#000", @"C:\V\d"),
    };

    [Fact]
    public void RevealDetail_PrivacyOff_RevealsNothing_EvenForAValidAlias()
    {
        Assert.Null(PrivacyMask.RevealDetail(PrivacyMask.AliasId("alex-sample-example-com"), "r1", Profiles, privacyOn: false));
        Assert.Null(PrivacyMask.RevealDetail("alex-sample-example-com", "r1", Profiles, privacyOn: false));
    }

    [Fact]
    public void RevealDetail_PrivacyOn_ReturnsOnlyTheRequestedAccount_EchoingTheAlias()
    {
        var alias = PrivacyMask.AliasId("alex-sample-example-com");
        var d = PrivacyMask.RevealDetail(alias, "r1", Profiles, privacyOn: true);
        Assert.NotNull(d);
        Assert.Equal(alias, d!.Id);
        Assert.Equal("alex.sample@example.com", d.Name);
        Assert.Equal("my laptop", d.Subtitle);
        Assert.Null(PrivacyMask.RevealDetail("p-000000000000", "r1", Profiles, privacyOn: true));
        Assert.Null(PrivacyMask.RevealDetail(null, "r1", Profiles, privacyOn: true));
    }

    // ---- M4: refresh coalescing is bounded and the last pass sees the newest settings ----

    [Fact]
    public async Task Refresh_QuietRun_IsOnePass()
    {
        var runner = new CoalescingRefresh();
        int passes = 0;
        await runner.RunAsync(() => { passes++; return Task.FromResult(false); });
        Assert.Equal(1, passes);
    }

    [Fact]
    public async Task Refresh_RequestDuringAPass_RunsExactlyOneMorePass_ThatSeesTheNewSetting()
    {
        var runner = new CoalescingRefresh();
        bool privacy = false;
        var seen = new List<bool>();
        var gate = new TaskCompletionSource();
        int inFlight = 0, maxInFlight = 0;

        async Task<bool> Pass()
        {
            maxInFlight = Math.Max(maxInFlight, ++inFlight);
            seen.Add(privacy);                       // the pass captures the setting at its start, like prefs
            if (seen.Count == 1) await gate.Task;    // first pass is in flight when the toggle lands
            inFlight--;
            return false;
        }

        var first = runner.RunAsync(Pass);
        privacy = true;                              // user toggles privacy mid-pass ...
        var second = runner.RunAsync(Pass);          // ... and the toggle asks for a refresh: coalesced
        Assert.True(second.IsCompleted);
        gate.SetResult();
        await first;

        Assert.Equal(new[] { false, true }, seen);   // the last state posted was built with privacy on
        Assert.Equal(1, maxInFlight);                // passes never overlap (one payload builder at a time)
    }

    [Fact]
    public async Task Refresh_ContinuousRequests_AreBounded()
    {
        var runner = new CoalescingRefresh();
        int passes = 0;

        async Task<bool> Pass()
        {
            passes++;
            await Task.Yield();
            _ = runner.RunAsync(Pass);               // a poll tick lands during every pass
            return false;
        }

        await runner.RunAsync(Pass);
        Assert.Equal(CoalescingRefresh.MaxPasses, passes);
    }

    [Fact]
    public async Task Refresh_PassReportingStaleSettings_RunsOnceMore_ButStillBounded()
    {
        var runner = new CoalescingRefresh();
        int passes = 0;
        await runner.RunAsync(() => { passes++; return Task.FromResult(true); });   // settings changed every time
        Assert.Equal(CoalescingRefresh.MaxPasses, passes);
    }

    [Fact]
    public async Task Refresh_AfterAFinishedRun_ANewRequestRunsAgain()
    {
        var runner = new CoalescingRefresh();
        int passes = 0;
        await runner.RunAsync(() => { passes++; return Task.FromResult(false); });
        await runner.RunAsync(() => { passes++; return Task.FromResult(false); });
        Assert.Equal(2, passes);
    }

    private sealed class NoopProcessController : IProcessController
    {
        public IReadOnlyList<RunningInstanceInfo> GetRunningMainInstances() => Array.Empty<RunningInstanceInfo>();
        public Task CloseInstanceAsync(int rootProcessId, CancellationToken ct = default) => Task.CompletedTask;
        public void LaunchProfile(AccountProfile profile, string antigravityExePath) { }
        public bool FocusInstance(int rootProcessId) => true;
    }
}
