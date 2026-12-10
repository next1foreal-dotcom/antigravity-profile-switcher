using System.Globalization;
using System.Text.Json;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// AGS-5: the review minors/nits that live in Core (AGS-2-CR1 #4 #7 #10, AGS-4-CR1 M3 M5 N2 N3, AGS-4-CR2 nit 3,
/// masked tray-label collisions, and the rolling 7-day falloff). All identities here are synthetic.
/// </summary>
public class Ags5CoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "Ags5CoreTests_" + Guid.NewGuid().ToString("N"));

    public Ags5CoreTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    // ---------- AGS-2-CR1 #4: normalized Language/Theme reach the file, not only memory ----------

    [Fact]
    public void NormalizedPreferences_AreWrittenBackToDisk()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        File.WriteAllText(configPath, """{ "Language": "klingon", "Theme": "sepia", "Profiles": [] }""");

        new ProfileDiscoveryService().LoadOrInitialize(configPath, Path.Combine(_tempRoot, "Profiles"), @"C:\Fake\Antigravity.exe");

        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("system", doc.RootElement.GetProperty("Language").GetString());
        Assert.Equal("system", doc.RootElement.GetProperty("Theme").GetString());
    }

    // AGS-5-CR1 N4: a config that needs no normalization is not rewritten on every start
    [Fact]
    public void UnchangedConfig_IsNotRewrittenOnStartup()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        var profiles = Path.Combine(_tempRoot, "Profiles");
        var svc = new ProfileDiscoveryService();
        svc.LoadOrInitialize(configPath, profiles, @"C:\Fake\Antigravity.exe");   // first run writes the file
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(configPath, old);
        var before = File.ReadAllBytes(configPath);

        svc.LoadOrInitialize(configPath, profiles, @"C:\Fake\Antigravity.exe");

        Assert.Equal(old, File.GetLastWriteTimeUtc(configPath));
        Assert.Equal(before, File.ReadAllBytes(configPath));
    }

    // ---------- AGS-2-CR1 #7: tray menu follows the resolved theme ----------

    [Fact]
    public void TrayPalette_LightIsTheWhiteboardLook_DarkIsTheBlackboardLook()
    {
        var light = TrayPalette.For(dark: false);
        var dark = TrayPalette.For(dark: true);

        // whiteboard tokens from ui.html :root[data-theme="light"]
        Assert.Equal("#FFFFFF", light.Shell);
        Assert.Equal("#ECEBE7", light.FillHover);
        Assert.Equal("#17181A", light.Ink);
        Assert.Equal("#5C5B56", light.Ink2);
        // blackboard tokens from ui.html :root[data-theme="dark"]
        Assert.Equal("#1A1A1A", dark.Shell);
        Assert.Equal("#262626", dark.FillHover);
        Assert.Equal("#FFFFFF", dark.Ink);
        Assert.NotEqual(light.Shell, dark.Shell);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrayPalette_EveryTextColourIsReadable_OnTheMenuAndOnTheHoverFill(bool dark)
    {
        var p = TrayPalette.For(dark);
        // Resting items draw their own colour on the menu; the hovered item is redrawn in SelectedInk on the
        // hover fill (TrayIconService's renderer), so those are the two pairs that are ever on screen.
        foreach (var text in new[] { p.Ink, p.Ink2, p.Running, p.Danger })
            Assert.True(Contrast(text, p.Shell) >= 4.5, $"{text} on {p.Shell} = {Contrast(text, p.Shell):0.00}");
        Assert.True(Contrast(p.SelectedInk, p.FillHover) >= 4.5, $"{p.SelectedInk} on {p.FillHover}");
    }

    private static double Contrast(string a, string b)
    {
        static double Lum(string hex)
        {
            double Ch(int i)
            {
                var c = int.Parse(hex.Substring(1 + i * 2, 2), NumberStyles.HexNumber) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Ch(0) + 0.7152 * Ch(1) + 0.0722 * Ch(2);
        }
        double la = Lum(a), lb = Lum(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // ---------- AGS-2-CR1 #10: the error dialog body is in the UI language around the (masked) detail ----------

    [Fact]
    public void ErrorDialogBody_IsLocalized_AroundTheDetail()
    {
        var zh = HostStrings.Chinese.ErrorDialogBody("Access to the path is denied.");
        var en = HostStrings.English.ErrorDialogBody("Access to the path is denied.");

        Assert.StartsWith("操作出错", zh);
        Assert.Contains("Access to the path is denied.", zh);
        Assert.Contains("error.log", zh);
        Assert.StartsWith("Something went wrong", en);
        Assert.Contains("error.log", en);
    }

    // ---------- AGS-4-CR1 M3: the reveal reply carries the page's request id ----------

    private static readonly AccountProfile[] RevealProfiles =
    {
        AccountProfile.CreateDefault(),
        AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "my laptop", "#000", @"C:\V\a"),
    };

    [Fact]
    public void RevealDetail_EchoesTheRequestId_AndAnswersNothingWithoutOne()
    {
        var alias = PrivacyMask.AliasId("alex-sample-example-com");
        var d = PrivacyMask.RevealDetail(alias, "r7", RevealProfiles, privacyOn: true);

        Assert.NotNull(d);
        Assert.Equal("r7", d!.RequestId);
        Assert.Equal(alias, d.Id);
        Assert.Null(PrivacyMask.RevealDetail(alias, null, RevealProfiles, privacyOn: true));
        Assert.Null(PrivacyMask.RevealDetail(alias, "", RevealProfiles, privacyOn: true));
        Assert.Null(PrivacyMask.RevealDetail(alias, "r7", RevealProfiles, privacyOn: false));
    }

    // ---------- AGS-4-CR1 M5: mask composition leaks ----------

    [Fact]
    public void MaskSubtitle_OnlyTheGeneratedFormsKeepTheirWording()
    {
        var profiles = new[] { AccountProfile.CreateIsolated("casey", "Casey", "", "#000", @"C:\V\Casey") };

        // a typed note that merely starts like boilerplate is masked whole
        Assert.Equal("V••••", PrivacyMask.MaskSubtitle("Vault: Casey's private notes", profiles));
        Assert.Equal("I••••", PrivacyMask.MaskSubtitle("Isolated Vaults are where I keep Casey's notes", profiles));
        // the generated forms keep their wording, identity inside masked
        Assert.Equal("Isolated Vault (C••••)", PrivacyMask.MaskSubtitle("Isolated Vault (Casey)", profiles));
        Assert.Equal("Isolated Login • C••••", PrivacyMask.MaskSubtitle("Isolated Login • Casey", profiles));
        Assert.Equal("Default Windows Profile", PrivacyMask.MaskSubtitle("Default Windows Profile", profiles));
        Assert.False(PrivacyMask.IsBoilerplateSubtitle("Vault: Casey's private notes"));
    }

    [Fact]
    public void MaskText_AlsoMasksTheEmailLocalPartAndTheVaultFolderName_OnTheirOwn()
    {
        var profiles = new[]
        {
            AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "", "#000", @"C:\Vault\alexvault"),
        };

        var masked = PrivacyMask.MaskText("alex.sample is running; folder alexvault is locked", profiles);

        Assert.DoesNotContain("alex.sample", masked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alexvault", masked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("is running; folder", masked);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("Du")]
    [InlineData("张")]
    public void MaskName_VeryShortNames_ShowNoCharacterAtAll(string raw)
    {
        var m = PrivacyMask.MaskName(raw);
        Assert.Equal(PrivacyMask.MaskName("Work Account").Length, m.Length);
        Assert.DoesNotContain(raw, m);
    }

    [Fact]
    public void MaskName_OneCharacterLocalPart_IsNotShown()
    {
        var m = PrivacyMask.MaskName("q@example.com");
        Assert.StartsWith("•", m);
        Assert.True(PrivacyMask.IsMaskLike(m));
    }

    // ---------- AGS-4-CR1 N2: non-ASCII e-mail addresses ----------

    [Fact]
    public void MaskText_MasksNonAsciiEmailAddresses()
    {
        var masked = PrivacyMask.MaskText("登录失败：张三丰@例子.公司 已锁定", Array.Empty<AccountProfile>());
        Assert.DoesNotContain("张三丰@", masked);
        Assert.DoesNotContain("例子", masked);
        Assert.Contains("已锁定", masked);
    }

    // ---------- AGS-4-CR2 nit 3: IsMaskLike works on text elements ----------

    [Theory]
    [InlineData("😀 smile")]                                   // one astral character (2 UTF-16 units)
    [InlineData("🇨🇳 flag")]                                   // one text element, 4 UTF-16 units
    [InlineData("👨‍👩‍👧 family")]                       // ZWJ sequence, one text element
    [InlineData("👨‍👩‍👧x@example.com")]
    public void IsMaskLike_RecognisesMasksWhoseFirstCharacterIsAstral(string raw)
    {
        Assert.True(PrivacyMask.IsMaskLike(PrivacyMask.MaskName(raw)), PrivacyMask.MaskName(raw));
    }

    // ---------- masked tray labels that collide get a short suffix ----------

    [Fact]
    public void TrayLabels_AddASuffix_OnlyWhenMaskedLabelsCollide()
    {
        var s = HostStrings.English;
        var items = new[]
        {
            ("next.one@gmail.example", false),
            ("next.two@gmail.example", true),
            ("Casey", false),
        };

        var masked = PrivacyMask.TrayLabels(items, s, privacy: true);
        Assert.Equal("○ ne•••••@g•••.example", masked[0]);
        Assert.Equal("● ne•••••@g•••.example ·2  (Running)", masked[1]);
        Assert.Equal("○ C••••", masked[2]);
        Assert.Equal(3, masked.Distinct().Count());

        var plain = PrivacyMask.TrayLabels(items, s, privacy: false);
        Assert.Equal("○ next.one@gmail.example", plain[0]);
        Assert.Equal("● next.two@gmail.example  (Running)", plain[1]);
    }

    // ---------- AGS-4-CR1 N3: the state carries only the colour slot, not a 32-bit fingerprint of the id ----------

    [Fact]
    public void State_AvatarSeed_IsOnlyTheColourSlot_InBothModes()
    {
        foreach (var privacy in new[] { true, false })
        {
            var state = BuildState(privacy, Array.Empty<DateTime>());
            foreach (var a in state.Accounts)
            {
                Assert.InRange(a.AvatarSeed, 0u, (uint)PrivacyMask.AvatarStops - 1);
            }
            var real = state.Accounts.Single(a => !a.IsDefaultProfile);
            Assert.Equal(PrivacyMask.AvatarSeed("alex-sample-example-com") % (uint)PrivacyMask.AvatarStops, real.AvatarSeed);
        }
    }

    // ---------- AGS-4-CR1 M6: the privacy tests leave no payload next to the test binaries ----------

    [Fact]
    public void PrivacyStateTests_WriteNoPayloadFilesIntoTheTestOutput_UnlessAskedTo()
    {
        Assert.Null(Environment.GetEnvironmentVariable(PrivacyStateTests.DumpDirVariable));
        foreach (var f in Directory.GetFiles(AppContext.BaseDirectory, "privacy-state-*.json"))
            File.Delete(f);

        var t = new PrivacyStateTests();
        t.PrivacyOn_StatePayloadCarriesNoAccountIdentity();
        t.PrivacyOff_StateIsUnchanged_AndAvatarSeedIsTheSameInBothModes();

        Assert.Empty(Directory.GetFiles(AppContext.BaseDirectory, "privacy-state-*.json"));
    }

    // ---------- rolling 7-day falloff ----------

    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Falloff7d_NoStepsInTheWindow_IsNull()
    {
        Assert.Null(UsageLimits.Falloff7d(Array.Empty<DateTime>(), Now, 100));
        Assert.Null(UsageLimits.Falloff7d(new[] { Now.AddDays(-8) }, Now, 100));
    }

    [Fact]
    public void Falloff7d_AllStepsAtOneMoment_LeaveTogether_AndTheBarDropsToZero()
    {
        var t = Now.AddDays(-3);
        var f = UsageLimits.Falloff7d(new[] { t, t, t, t, t }, Now, 100);

        Assert.NotNull(f);
        Assert.Equal(TimeSpan.FromDays(4), f!.In);
        Assert.Equal(0, f.PercentAfter);
    }

    [Fact]
    public void Falloff7d_TheEarliestBatchLeaves_AndThePercentIsWhatRemains()
    {
        var first = Now.AddDays(-6).AddHours(-2);           // 6 d 2 h ago
        var times = new[]
        {
            first, first.AddHours(1), first.AddHours(4),     // earliest batch: within 5 h of the first call
            first.AddHours(6),                               // next session, stays
            Now.AddDays(-2), Now.AddDays(-2).AddMinutes(1),  // recent, stay
        };

        var f = UsageLimits.Falloff7d(times, Now, 100);

        Assert.NotNull(f);
        // the batch is gone once its last call (first + 4 h) is 7 days old: 6d2h ago + 4h + 7d = 1d 2h from now
        Assert.Equal(TimeSpan.FromHours(26), f!.In);
        Assert.Equal(3, f.PercentAfter);
        Assert.True(f.PercentAfter < UsageLimits.Percent(times.Length, 100));
    }

    [Fact]
    public void Falloff7d_ContinuousUse_TheAfterPercentIsExactlyWhatIsStillInTheWindowAtThatMoment()
    {
        // AGS-5-CR1 M1: sessions at hours 0, 6, 12 of the oldest day, 10 / 20 / 30 calls each
        var day = Now.AddDays(-7).AddHours(1);
        var times = Enumerable.Repeat(day, 10)
            .Concat(Enumerable.Repeat(day.AddHours(6), 20))
            .Concat(Enumerable.Repeat(day.AddHours(12), 30))
            .ToArray();

        var f = UsageLimits.Falloff7d(times, Now, 100);

        Assert.NotNull(f);
        Assert.Equal(TimeSpan.FromHours(1), f!.In);                  // the hour-0 session leaves first
        var windowStartThen = Now + f.In - UsageLimits.Week;
        Assert.Equal(UsageLimits.Percent(times.Count(t => t > windowStartThen), 100), f.PercentAfter);
        Assert.Equal(50, f.PercentAfter);                            // hour-6 + hour-12 sessions are still inside
    }

    [Fact]
    public void Falloff7d_AStepExactlySevenDaysOld_IsStillCounted_AndLeavesNow()
    {
        var times = new[] { Now.AddDays(-7), Now.AddDays(-7).AddSeconds(-1), Now.AddHours(-1) };

        var f = UsageLimits.Falloff7d(times, Now, 100);

        Assert.NotNull(f);
        Assert.Equal(TimeSpan.Zero, f!.In);
        Assert.Equal(1, f.PercentAfter);
    }

    [Fact]
    public void Tracker_ReportsThe7dFalloff_AndTheStateCarriesItAsMinutesAndPercent()
    {
        var acc = AccountProfile.CreateIsolated("acc2", "Casey", "", "#000", Path.Combine(_tempRoot, "Acc2"));
        var profiles = new List<AccountProfile> { new() { Id = "default", DisplayName = "Primary", IsDefaultProfile = true }, acc };
        var logDir = Path.Combine(acc.RootPath, ".gemini", "antigravity", "brain", "conv-1", ".system_generated", "logs");
        Directory.CreateDirectory(logDir);
        var t0 = Now.AddDays(-6).AddHours(-2);
        string Step(int i, DateTime t) =>
            $"{{\"step_index\":{i},\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"{t:yyyy-MM-ddTHH:mm:ssZ}\",\"input_tokens\":10,\"output_tokens\":1}}";
        File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), new[]
        {
            Step(0, t0), Step(1, t0.AddHours(1)), Step(2, Now.AddDays(-1)),
        });

        var snap = new AccountUsageTracker(Path.Combine(_tempRoot, "ledger.json"), Path.Combine(_tempRoot, "Home"))
            .ComputeSnapshot(profiles, Now);
        var m = snap.ByProfileId["acc2"];

        Assert.Equal(3, m.Steps7d);
        Assert.Equal(TimeSpan.FromHours(23), m.Falloff7dIn);      // t0 + 1 h + 7 d = 23 h from now
        Assert.Equal(UsageLimits.Percent(1, m.Limit7d), m.Falloff7dPct);

        var state = DashboardStateBuilder.Build(new DashboardInputs(
            profiles, new Dictionary<string, List<int>>(), snap, _ => true, _ => true, _ => null,
            "", false, null, false, null, new UiPreferencesState("system", "system", "en", false)));
        var row = state.Accounts.Single(a => a.Id == "acc2");
        Assert.Equal(23 * 60, row.Falloff7dMinutes);
        Assert.Equal(m.Falloff7dPct, row.Falloff7dPct);
    }

    private static DashboardState BuildState(bool privacy, IReadOnlyList<DateTime> _)
    {
        var a = AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "", "#38BDF8", @"C:\Vault\alex");
        var d = AccountProfile.CreateDefault();
        var profiles = new[] { d, a };
        var metrics = profiles.ToDictionary(p => p.Id, p => new AccountUsageMetrics(p.Id, "PRO", 0, 0, 0, 0, 0, 0, null),
            StringComparer.OrdinalIgnoreCase);
        return DashboardStateBuilder.Build(new DashboardInputs(
            profiles, new Dictionary<string, List<int>>(), new UsageSnapshot(metrics, 0, 0, 0, 0, 0), _ => true, _ => true, _ => null,
            "", false, null, false, null, new UiPreferencesState("system", "system", "en", privacy)));
    }
}
