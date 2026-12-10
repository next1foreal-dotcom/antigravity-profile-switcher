using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// With privacy mode on, the state the host posts to ui.html must not carry any account identity in
/// clear: not the e-mail, not the e-mail-derived id slug, not the vault path. Identities are synthetic.
/// The two payloads are written for the screenshot harness only when <see cref="DumpDirVariable"/> names a
/// folder; by default nothing is written (the plaintext payload must not sit next to the test binaries).
/// </summary>
public class PrivacyStateTests
{
    /// <summary>Folder the screenshot harness reads the host payloads from; unset = write nothing.</summary>
    public const string DumpDirVariable = "AGS_PRIVACY_DUMP_DIR";

    private static void DumpForHarness(string fileName, string json)
    {
        var dir = Environment.GetEnvironmentVariable(DumpDirVariable);
        if (string.IsNullOrWhiteSpace(dir))
            return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, fileName), json);
    }

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex FullEmail = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+");

    private static readonly string[] Secrets =
    {
        "alex.sample", "jordan.test", "example.com", "example.org", "alex-sample-example-com", "jordan-test-example-org", @"C:\Vault",
        "Casey's laptop", "Casey",
    };

    private static DashboardState Build(bool privacy, StatusMessage? status = null, string? busyId = null)
    {
        var a = AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "alex.sample@example.com", "#38BDF8", @"C:\Vault\alex.sample@example.com");
        var b = AccountProfile.CreateIsolated("jordan-test-example-org", "jordan.test@example.org", "Isolated Vault (jordan.test@example.org)", "#38BDF8", @"C:\Vault\jordan.test@example.org");
        var c = AccountProfile.CreateIsolated("casey", "Casey", "Casey's laptop", "#38BDF8", @"C:\Vault\Casey");
        var d = AccountProfile.CreateDefault();
        var profiles = new[] { d, a, b, c };
        var metrics = profiles.ToDictionary(p => p.Id, p => new AccountUsageMetrics(p.Id, "PRO", 1, 10, 1, 1, 1, 0, null, Limit5h: 120, Limit7d: 1920),
            StringComparer.OrdinalIgnoreCase);
        var running = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase) { ["alex-sample-example-com"] = new() { 4242 } };
        return DashboardStateBuilder.Build(new DashboardInputs(
            profiles, running, new UsageSnapshot(metrics, 0, 0, 0, 0, 0), _ => true, _ => true, _ => null,
            "", busyId != null, busyId, false, status, new UiPreferencesState("system", "system", "en", privacy)));
    }

    private static string Json(DashboardState s) => JsonSerializer.Serialize(new { type = "state", payload = s }, CamelCase);

    [Fact]
    public void PrivacyOn_StatePayloadCarriesNoAccountIdentity()
    {
        var json = Json(Build(true,
            StatusMessage.SwitchError(@"C:\Vault\jordan.test@example.org\UserData is locked"),
            busyId: "alex-sample-example-com"));
        // JSON escapes non-ASCII; decode so the assertions see what the page sees.
        var text = Regex.Unescape(json);

        Assert.DoesNotMatch(FullEmail, text);
        foreach (var s in Secrets)
            Assert.DoesNotContain(s, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("al•••••@e•••.com", text);
        DumpForHarness("privacy-state-on.json", json);
    }

    [Fact]
    public void PrivacyOn_MasksNamesNotesInitialsMastheadAndStatusArgs_AndAliasesIds()
    {
        var s = Build(true, StatusMessage.Active("alex.sample@example.com"), busyId: "alex-sample-example-com");
        var row = s.Accounts.Single(x => x.IsRunning);

        Assert.Equal("al•••••@e•••.com", row.DisplayName);
        Assert.Equal("al•••••@e•••.com", row.RawSubtitle);
        Assert.Equal("••", row.Initials);
        Assert.Equal("", row.RootPath);
        Assert.Equal(PrivacyMask.AliasId("alex-sample-example-com"), row.Id);
        Assert.Equal(PrivacyMask.AliasId("alex-sample-example-com"), s.BusyProfileId);
        Assert.Equal(new[] { "al•••••@e•••.com" }, s.ActiveNames);
        Assert.Equal("al•••••@e•••.com", s.Status!.Args["n"]);
        Assert.True(s.Prefs.PrivacyMode);
        Assert.Equal("Isolated Vault (jo•••••@e•••.org)", s.Accounts.Single(x => x.DisplayName.StartsWith("jo")).RawSubtitle);
        Assert.Equal("C••••", s.Accounts.Single(x => x.DisplayName == "C••••").RawSubtitle);   // a typed note is masked whole
    }

    [Fact]
    public void PrivacyOff_StateIsUnchanged_AndAvatarSeedIsTheSameInBothModes()
    {
        var off = Build(false, StatusMessage.Active("alex.sample@example.com"));
        var on = Build(true);
        var row = off.Accounts.Single(x => x.IsRunning);

        Assert.Equal("alex-sample-example-com", row.Id);
        Assert.Equal("alex.sample@example.com", row.DisplayName);
        Assert.Equal(@"C:\Vault\alex.sample@example.com", row.RootPath);
        Assert.Equal("alex.sample@example.com", off.Status!.Args["n"]);
        Assert.False(off.Prefs.PrivacyMode);
        Assert.Equal(off.Accounts.Select(a => a.AvatarSeed), on.Accounts.Select(a => a.AvatarSeed));
        Assert.Equal(PrivacyMask.AvatarSlot("alex-sample-example-com"), row.AvatarSeed);
        DumpForHarness("privacy-state-off.json", Json(off));
    }
}
