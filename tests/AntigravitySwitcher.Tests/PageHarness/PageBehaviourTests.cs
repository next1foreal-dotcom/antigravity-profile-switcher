using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// Runs the real Assets/ui.html in headless Chrome (Edge as fallback) with a fake WebView2 host and asserts on
/// what the page actually does: replaces the source greps the reviews called decorative (AGS-2-CR1 #6,
/// AGS-4-CR1 M6) and covers the page-side fixes (M1/M3, AGS-4-CR2 nits, keyboard focus, 7-day falloff).
/// The browser is local, file:// only, with background networking off. No browser = a loud failure, not a skip.
/// </summary>
public class PageBehaviourTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string AssetsDir = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "Assets");
    private static readonly string HarnessDir = Path.Combine(RepoRoot, "tests", "AntigravitySwitcher.Tests", "PageHarness");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AntigravitySwitcher.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("AntigravitySwitcher.sln not found above test output.");
    }

    private static string FindBrowser()
    {
        var env = Environment.GetEnvironmentVariable("AGS_TEST_BROWSER");
        var candidates = new[]
        {
            env,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
        };
        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            ?? throw new InvalidOperationException("No Chrome/Edge found for the page-behaviour tests; set AGS_TEST_BROWSER to a Chromium executable.");
    }

    /// <summary>Loads ui.html with <paramref name="boot"/> as window.__AGS_BOOT, runs one scenario, returns its JSON.</summary>
    private static JsonElement Run(string scenario, object? boot = null)
    {
        var work = Path.Combine(Path.GetTempPath(), "ags-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var fonts = Path.Combine(AssetsDir, "fonts");
            Directory.CreateDirectory(Path.Combine(work, "fonts"));
            foreach (var f in Directory.GetFiles(fonts))
                File.Copy(f, Path.Combine(work, "fonts", Path.GetFileName(f)));

            var html = File.ReadAllText(Path.Combine(AssetsDir, "ui.html"));
            var bootJson = JsonSerializer.Serialize(boot ?? new { language = "en", theme = "dark", resolvedLanguage = "en", privacyMode = false });
            var head = $"<script>window.__AGS_BOOT = {bootJson};</script><script>{File.ReadAllText(Path.Combine(HarnessDir, "host-stub.js"))}</script>";
            const string charset = "<meta charset=\"UTF-8\" />";
            Assert.Contains(charset, html);
            html = html.Replace(charset, charset + head);
            var tail = $"<script>{File.ReadAllText(Path.Combine(HarnessDir, "scenarios.js"))}\nwindow.__runScenario({JsonSerializer.Serialize(scenario)});</script></body>";
            html = html.Replace("</body>", tail);
            var page = Path.Combine(work, "ui.html");
            File.WriteAllText(page, html);

            var psi = new ProcessStartInfo(FindBrowser())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,   // --dump-dom writes UTF-8, not the console code page
            };
            foreach (var a in new[]
            {
                "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions",
                "--disable-background-networking", "--disable-component-update", "--disable-sync", "--window-size=1100,800",
                "--user-data-dir=" + Path.Combine(work, "profile"), "--virtual-time-budget=20000", "--dump-dom",
                new Uri(page).AbsoluteUri,
            })
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(90_000))
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException($"headless browser did not finish scenario '{scenario}'");
            }
            var dom = stdout.Result;
            var debugDir = Environment.GetEnvironmentVariable("AGS_PAGE_DEBUG_DIR");
            if (!string.IsNullOrWhiteSpace(debugDir))
            {
                Directory.CreateDirectory(debugDir);
                File.WriteAllText(Path.Combine(debugDir, scenario + ".dom.html"), dom);
            }
            var m = Regex.Match(dom, "<pre id=\"ags-result\">(.*?)</pre>", RegexOptions.Singleline);
            Assert.True(m.Success, $"scenario '{scenario}' produced no result; DOM tail: {dom[Math.Max(0, dom.Length - 400)..]}");
            var json = JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value)).RootElement.Clone();
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var err))
                Assert.Fail($"scenario '{scenario}' threw: {err.GetString()}");
            return json;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* browser may still hold the profile for a moment */ }
        }
    }

    private static readonly object PrivacyBoot = new { language = "en", theme = "dark", resolvedLanguage = "en", privacyMode = true };

    private static string S(JsonElement e, string path)
    {
        foreach (var part in path.Split('.'))
            e = e.GetProperty(part);
        return e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString();
    }

    // ---------- AGS-2-CR1 #6: behaviour instead of substring checks ----------

    [Fact]
    public void WindowStateMessage_FlipsTheMaximizeButton_AndTheButtonAsksTheHost()
    {
        var r = Run("maximize");
        Assert.Equal("max", S(r, "before.icon"));
        Assert.Equal("restore", S(r, "max.icon"));
        Assert.Equal("Restore", S(r, "max.label"));
        Assert.Equal("True", S(r, "max.cls"));
        Assert.Equal("max", S(r, "back.icon"));
        Assert.Equal("Maximize", S(r, "back.label"));
        Assert.Equal(new[] { "toggleMaximize", "toggleMaximize" }, r.GetProperty("posted").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Page_LoadsNothingFromTheNetwork_WhenRendered()
    {
        var r = Run("noRemote");
        Assert.Equal("file:", S(r, "docUrl"));
        Assert.True(r.GetProperty("fontsLoaded").GetInt32() > 0);  // the page really rendered with its bundled faces
        Assert.Equal("True", S(r, "control"));                       // the probe does see an http request when there is one
        Assert.Empty(r.GetProperty("remote").EnumerateArray());
    }

    [Fact]
    public void Page_NeverPutsAVaultPathIntoTheDom_AndColoursAvatarsFromTheHostSlot()
    {
        var r = Run("vaultPath");
        Assert.Equal("False", S(r, "inDom"));
        Assert.Equal(new[] { "--av:var(--av-3)", "--av:var(--av-1)" }, r.GetProperty("avatarVars").EnumerateArray().Select(x => x.GetString()));
    }

    // ---------- AGS-4-CR1 M3 + M6 ----------

    [Fact]
    public void PrivacyEdit_AsksForOneAccount_GatesSaving_AndOnlyAcceptsTheReplyToTheCurrentRequest()
    {
        var r = Run("privacyEdit", PrivacyBoot);

        Assert.Equal("p-bbbbbbbbbbbb", S(r, "req1.id"));
        Assert.False(string.IsNullOrEmpty(S(r, "req1.requestId")));
        Assert.Equal("True", S(r, "pending.disabled"));
        Assert.Equal("True", S(r, "pending.saveDisabled"));
        Assert.Equal("", S(r, "pending.name"));
        Assert.Equal("0", S(r, "savedWhilePending"));
        Assert.Equal("", S(r, "afterWrongRequest.name"));          // reply without the matching request id
        Assert.Equal("jordan.test@example.org", S(r, "filled.name"));
        Assert.Equal("True", S(r, "filled.obscured"));
        Assert.Equal("False", S(r, "filled.saveDisabled"));
        Assert.Equal("", S(r, "afterClose.name"));
        Assert.NotEqual(S(r, "req1.requestId"), S(r, "req2.requestId"));
        Assert.Equal("", S(r, "afterStale.name"));                  // late reply to the closed sheet, same account
        Assert.Equal("True", S(r, "afterStale.disabled"));
        Assert.Equal("jordan.test@example.org", S(r, "filled2.name"));
    }

    // ---------- AGS-4-CR2 nit 1 (M1 coverage) + AGS-4-CR1 N5 ----------

    [Fact]
    public void PrivacyAtBoot_BlursEveryIdentityUntilTheMaskedStateArrives()
    {
        var r = Run("coldStartBlur", PrivacyBoot);

        Assert.Equal("True", S(r, "firstFrame.pending"));
        Assert.Contains("blur", S(r, "firstFrame.menuFilter"));
        Assert.Equal("True", S(r, "stale.pending"));                 // a stale plaintext state does not lift it
        Assert.Empty(r.GetProperty("stale").GetProperty("unblurred").EnumerateArray());
        Assert.Contains("blur", S(r, "stale.nameFilter"));
        Assert.Contains("blur", S(r, "stale.menuFilter"));
        Assert.Equal("False", S(r, "masked.pending"));
        Assert.Empty(r.GetProperty("masked").GetProperty("leaks").EnumerateArray());
        Assert.Empty(r.GetProperty("masked").GetProperty("menuIds").EnumerateArray());
    }

    [Fact]
    public void OpenRowMenu_WithAPlaintextSlugStartingWithP_IsDroppedWhenAMaskedStateArrives()
    {
        var r = Run("rowMenuAliasGuard");
        Assert.Contains("p-rivate-person-example-com", r.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(r.GetProperty("after").EnumerateArray());
        Assert.Equal("False", S(r, "open"));
    }

    // ---------- AGS-2-CR1 #9: keyboard ----------

    [Fact]
    public void RowMenu_IsKeyboardWalkable_SurvivesTheRerender_AndEscapeReturnsFocus()
    {
        var r = Run("keyboardMenu");

        Assert.Equal("false", S(r, "closedExpanded"));
        Assert.Equal("true", S(r, "open.expanded"));
        Assert.Equal("edit", S(r, "open.focus"));
        Assert.Equal(new[] { "edit", "relogin", "delete" }, r.GetProperty("open").GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("relogin", S(r, "down"));
        Assert.Equal("delete", S(r, "end"));
        Assert.Equal("edit", S(r, "home"));
        Assert.Equal("delete", S(r, "upWraps"));
        Assert.Equal("true", S(r, "afterPoll.expanded"));
        Assert.Equal("True", S(r, "afterPoll.menuOpen"));
        Assert.Equal("True", S(r, "afterPoll.focusInMenu"));
        Assert.Equal("False", S(r, "afterEsc.menuOpen"));
        Assert.Equal("false", S(r, "afterEsc.expanded"));
        Assert.Equal("True", S(r, "afterEsc.focusIsTrigger"));
        Assert.Equal("True", S(r, "rowFocusAfterPoll"));
    }

    [Fact]
    public void Sheets_MakeThePageInert_TrapTab_AndReturnFocusOnEscape()
    {
        var r = Run("keyboardSheet");

        Assert.Equal("True", S(r, "edit.appInert"));
        Assert.Equal("True", S(r, "edit.menuInert"));
        Assert.Equal("True", S(r, "edit.otherSheetInert"));
        Assert.Equal("False", S(r, "edit.sheetInert"));
        Assert.Equal("#inpName", S(r, "edit.focus"));
        Assert.Equal(S(r, "firstIs"), S(r, "tabWrapsTo"));
        Assert.Equal(S(r, "lastIs"), S(r, "shiftTabWrapsTo"));
        Assert.Equal("False", S(r, "afterEsc.open"));
        Assert.Equal("False", S(r, "afterEsc.appInert"));
        Assert.Equal("True", S(r, "afterEsc.focusIsTrigger"));
        Assert.Equal("True", S(r, "delete.isCancel"));
        Assert.Equal("True", S(r, "afterDeleteEsc"));
        Assert.Equal("#inpName", S(r, "add.focus"));
        Assert.Equal("True", S(r, "afterAddEsc"));
    }

    [Fact]
    public void Poll_WhileASheetIsOpen_NeverMovesFocusBackToARow()
    {
        var r = Run("pollWhileSheetOpen");
        Assert.Equal("True", S(r, "before"));
        Assert.Equal("False", S(r, "focusInList"));
    }

    // ---------- 7-day falloff ----------

    [Fact]
    public void SevenDayBar_ShowsWhenItFallsBackAndToWhat_InBothLanguages_OnlyWithUsage()
    {
        var r = Run("falloff");
        var en = r.GetProperty("en").EnumerateArray().ToList();
        var zh = r.GetProperty("zh").EnumerateArray().ToList();

        Assert.Equal("61% in 2d 5h", S(en[0], "fall"));
        Assert.Equal("64%", S(en[0], "pct"));
        Assert.Contains("Not Google's weekly quota reset", S(en[0], "title"));
        Assert.Equal("2天5时后 → 61%", S(zh[0], "fall"));
        Assert.Contains("不是 Google 的周额度重置时间", S(zh[0], "title"));
        Assert.Equal(JsonValueKind.Null, en[1].GetProperty("fall").ValueKind);   // no usage, no falloff
        Assert.DoesNotContain("weekly", S(en[1], "title"));
    }
}
