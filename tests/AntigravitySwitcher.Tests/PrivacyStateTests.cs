using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// With privacy mode on, the state the host posts to ui.html must not carry any account identity in
/// clear: not the e-mail, not the e-mail-derived id slug, not the vault path. Also writes the two
/// payloads next to the test binaries so the browser harness can render exactly what the host sends.
/// </summary>
public class PrivacyStateTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex FullEmail = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+");

    private static readonly string[] Secrets =
    {
        "duxiaoming", "work.person", "gmail.com", "outlook.com", "duxiaoming-gmail-com", "work-person-outlook-com", @"C:\Vault",
        "Bob's laptop", "Bobby",
    };

    private static DashboardState Build(bool privacy, StatusMessage? status = null, string? busyId = null)
    {
        var a = AccountProfile.CreateIsolated("duxiaoming-gmail-com", "duxiaoming@gmail.com", "duxiaoming@gmail.com", "#38BDF8", @"C:\Vault\duxiaoming@gmail.com");
        var b = AccountProfile.CreateIsolated("work-person-outlook-com", "work.person@outlook.com", "Isolated Vault (work.person@outlook.com)", "#38BDF8", @"C:\Vault\work.person@outlook.com");
        var c = AccountProfile.CreateIsolated("bobby", "Bobby", "Bob's laptop", "#38BDF8", @"C:\Vault\Bobby");
        var d = AccountProfile.CreateDefault();
        var profiles = new[] { d, a, b, c };
        var metrics = profiles.ToDictionary(p => p.Id, p => new AccountUsageMetrics(p.Id, "PRO", 1, 10, 1, 1, 1, 0, null, Limit5h: 120, Limit7d: 1920),
            StringComparer.OrdinalIgnoreCase);
        var running = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase) { ["duxiaoming-gmail-com"] = new() { 4242 } };
        return DashboardStateBuilder.Build(new DashboardInputs(
            profiles, running, new UsageSnapshot(metrics, 0, 0, 0, 0, 0), _ => true, _ => true, _ => null,
            "", busyId != null, busyId, false, status, new UiPreferencesState("system", "system", "en", privacy)));
    }

    private static string Json(DashboardState s) => JsonSerializer.Serialize(new { type = "state", payload = s }, CamelCase);

    [Fact]
    public void PrivacyOn_StatePayloadCarriesNoAccountIdentity()
    {
        var json = Json(Build(true,
            StatusMessage.SwitchError(@"C:\Vault\work.person@outlook.com\UserData is locked"),
            busyId: "duxiaoming-gmail-com"));
        // JSON escapes non-ASCII; decode so the assertions see what the page sees.
        var text = Regex.Unescape(json);

        Assert.DoesNotMatch(FullEmail, text);
        foreach (var s in Secrets)
            Assert.DoesNotContain(s, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("du•••••@g•••.com", text);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "privacy-state-on.json"), json);
    }

    [Fact]
    public void PrivacyOn_MasksNamesNotesInitialsMastheadAndStatusArgs_AndAliasesIds()
    {
        var s = Build(true, StatusMessage.Active("duxiaoming@gmail.com"), busyId: "duxiaoming-gmail-com");
        var row = s.Accounts.Single(x => x.IsRunning);

        Assert.Equal("du•••••@g•••.com", row.DisplayName);
        Assert.Equal("du•••••@g•••.com", row.RawSubtitle);
        Assert.Equal("••", row.Initials);
        Assert.Equal("", row.RootPath);
        Assert.Equal(PrivacyMask.AliasId("duxiaoming-gmail-com"), row.Id);
        Assert.Equal(PrivacyMask.AliasId("duxiaoming-gmail-com"), s.BusyProfileId);
        Assert.Equal(new[] { "du•••••@g•••.com" }, s.ActiveNames);
        Assert.Equal("du•••••@g•••.com", s.Status!.Args["n"]);
        Assert.True(s.Prefs.PrivacyMode);
        Assert.Equal("Isolated Vault (wo•••••@o•••.com)", s.Accounts.Single(x => x.DisplayName.StartsWith("wo")).RawSubtitle);
        Assert.Equal("B••••", s.Accounts.Single(x => x.DisplayName == "B••••").RawSubtitle);   // a typed note is masked whole
    }

    [Fact]
    public void PrivacyOff_StateIsUnchanged_AndAvatarSeedIsTheSameInBothModes()
    {
        var off = Build(false, StatusMessage.Active("duxiaoming@gmail.com"));
        var on = Build(true);
        var row = off.Accounts.Single(x => x.IsRunning);

        Assert.Equal("duxiaoming-gmail-com", row.Id);
        Assert.Equal("duxiaoming@gmail.com", row.DisplayName);
        Assert.Equal(@"C:\Vault\duxiaoming@gmail.com", row.RootPath);
        Assert.Equal("duxiaoming@gmail.com", off.Status!.Args["n"]);
        Assert.False(off.Prefs.PrivacyMode);
        Assert.Equal(off.Accounts.Select(a => a.AvatarSeed), on.Accounts.Select(a => a.AvatarSeed));
        Assert.Equal(PrivacyMask.AvatarSeed("duxiaoming-gmail-com"), row.AvatarSeed);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "privacy-state-off.json"), Json(off));
    }
}
