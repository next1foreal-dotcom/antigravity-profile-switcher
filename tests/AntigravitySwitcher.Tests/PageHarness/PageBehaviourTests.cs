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

    /// <summary>
    /// Loads ui.html with <paramref name="boot"/> as window.__AGS_BOOT, runs one scenario, returns its JSON.
    /// <paramref name="browserArgs"/> are extra Chromium switches, e.g. to pin prefers-reduced-motion (AGS-8 CI fix).
    /// </summary>
    private static JsonElement Run(string scenario, object? boot = null, params string[] browserArgs)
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
            }.Concat(browserArgs).Append(new Uri(page).AbsoluteUri))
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
        // AGS-7: a not-yet-connected account also offers "Connect official quota", walked like every other item
        Assert.Equal(new[] { "edit", "connectOfficial", "relogin", "delete" }, r.GetProperty("open").GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("connectOfficial", S(r, "down"));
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

    // ---------- AGS-6: model groups, official vs estimate ----------

    [Fact]
    public void Rows_ShowBothGroups_ClaudeGptFirst_OfficialMarks_DisabledAndResets_InBothLanguages()
    {
        var r = Run("quota");
        var en = r.GetProperty("en").EnumerateArray().ToList();
        var zh = r.GetProperty("zh").EnumerateArray().ToList();
        string Cell(JsonElement row, int i, string prop) => S(row.GetProperty("cells")[i], prop);

        Assert.Equal(new[] { "claudeGpt:Claude/GPT", "gemini:Gemini" }, en[0].GetProperty("groups").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(4, en[0].GetProperty("cells").GetArrayLength());
        // official row: disabled 5h bucket, full weekly with its fixed reset, the Official mark
        Assert.Equal("5hDisabled", Cell(en[0], 0, "text"));
        Assert.Contains("off", Cell(en[0], 0, "cls"));
        Assert.Contains("crit", Cell(en[0], 0, "cls"));
        Assert.Equal("100%", Cell(en[0], 0, "width"));
        Assert.Equal("Week100%22h8m", Cell(en[0], 1, "text"));
        Assert.Contains("Official", Cell(en[0], 1, "title"));
        Assert.Contains("resets in 22h 8m", Cell(en[0], 1, "title"));
        Assert.Equal("Week96%23h38m", Cell(en[0], 3, "text"));
        Assert.Equal("Official", S(en[0], "src"));
        Assert.Equal("True", S(en[0], "srcOfficial"));
        Assert.Contains("st-limit", S(en[0], "pill"));
        // estimate row: resets in the compact format, days for the weekly window, the worst bar drives the pill
        Assert.Equal("5h34%3h7m", Cell(en[1], 0, "text"));
        Assert.Equal("Week41%6d19h", Cell(en[1], 1, "text"));
        Assert.Contains("warn", Cell(en[1], 3, "cls"));
        Assert.Contains("Estimate", Cell(en[1], 3, "title"));
        Assert.Equal("Estimate", S(en[1], "src"));
        Assert.Equal("False", S(en[1], "srcOfficial"));
        Assert.Contains("st-near", S(en[1], "pill"));
        // a row without any quota still draws both groups with empty tracks
        Assert.Equal(4, en[2].GetProperty("cells").GetArrayLength());
        Assert.All(en[2].GetProperty("cells").EnumerateArray(), c => Assert.Contains("zero", S(c, "cls")));
        Assert.Equal("False", S(r, "oldFieldsInDom"));
        Assert.Contains("not Google's official quota", S(r, "estTip"));
        Assert.Contains("非 Google 官方额度", S(r, "zhEstTip"));

        Assert.Equal("5h已停用", Cell(zh[0], 0, "text"));
        Assert.Equal("本周100%22时8分", Cell(zh[0], 1, "text"));
        Assert.Equal("官方", S(zh[0], "src"));
        Assert.Equal("估算", S(zh[1], "src"));
        Assert.Equal("本周41%6天19时", Cell(zh[1], 1, "text"));
        Assert.Contains("22时8分后重置", Cell(zh[0], 1, "title"));

        // row height unchanged: the two-group grid is exactly as tall as the old two-bar column. Base d2d1750 measures
        // row 67 px / usage column 47 px in this same headless harness (docs/design/impl/ags6/evidence/row-height.json).
        foreach (var row in en.Concat(zh))
        {
            Assert.Equal(47, row.GetProperty("usageH").GetInt32());
            Assert.Equal(67, row.GetProperty("rowH").GetInt32());
        }
    }

    [Fact]
    public void OfficialAgySwitch_IsAPressedTitleBarButton_ThatAsksTheHost_AndFollowsTheHostState()
    {
        var r = Run("agyToggle");
        Assert.Equal("true", S(r, "before.pressed"));
        Assert.Equal("Read quota with official agy", S(r, "before.label"));
        var posted = r.GetProperty("posted").EnumerateArray().ToList();
        Assert.Single(posted);
        Assert.Equal("setQuotaSource", S(posted[0], "action"));
        Assert.Equal("False", S(posted[0], "official"));
        Assert.Equal("false", S(r, "afterClick"));
        Assert.Equal("true", S(r, "hostOn"));
        Assert.Equal("false", S(r, "hostOff"));
        Assert.Equal("用官方 agy 查询额度", S(r, "zhLabel"));
    }
    // ---------- AGS-7: official quota per account ----------

    [Fact]
    public void RowMenu_OffersConnectOfficialQuota_ShowsConnectedAsAState_AndMarksAMismatch()
    {
        var r = Run("officialLink");
        string[] Menu(string id) => r.GetProperty("menus").GetProperty(id).EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(new[] { "edit", "connected(disabled)", "relogin", "delete" }, Menu("c1"));
        Assert.Equal(new[] { "edit", "connectOfficial", "relogin", "delete" }, Menu("n1"));
        Assert.Equal(new[] { "edit", "connectOfficial", "relogin", "delete" }, Menu("m1"));
        Assert.Equal(new[] { "edit", "connectOfficial", "relogin", "delete" }, Menu("e1"));
        Assert.Equal(new[] { "edit", "delete" }, Menu("default"));          // the primary profile has no folder of its own

        Assert.Equal("Connect official quota", S(r, "connectText"));
        Assert.Contains("Open the link in the browser that is signed in to this account", S(r, "connectTip"));
        var posted = r.GetProperty("postedConnect").EnumerateArray().ToList();
        Assert.Single(posted);
        Assert.Equal(("connectOfficialQuota", "n1"), (S(posted[0], "action"), S(posted[0], "id")));
        Assert.Equal("False", S(r, "menuOpenAfterConnect"));
        Assert.Equal("Official quota connected", S(r, "connectedText"));
        Assert.Equal("0", S(r, "postedConnected"));                         // the state line is not an action

        // the row: official bars for the connected account, "Estimate" for the others, the mismatch spelled out
        Assert.Equal("Official", S(r, "en.c1.text"));
        Assert.Equal("Estimate", S(r, "en.n1.text"));
        Assert.Equal("Estimate", S(r, "en.e1.text"));                       // an error stays quiet
        Assert.Equal("Signed in as a different account", S(r, "en.m1.text"));
        Assert.Contains("mismatch", S(r, "en.m1.cls"));
        Assert.Contains("stay the estimate", S(r, "en.m1.title"));
        Assert.Contains("Official as of", S(r, "tip"));
        Assert.Contains("plus estimate since", S(r, "tip"));
        Assert.Equal("官方登录与账号不一致", S(r, "zh.m1.text"));
        Assert.Equal("官方", S(r, "zh.c1.text"));
        Assert.Equal("连接官方额度", S(r, "zhConnect"));
        Assert.Contains("已登录此账号的浏览器", S(r, "zhConnectTip"));
        Assert.Equal("已连接官方额度", S(r, "zhConnected"));

        var priv = r.GetProperty("postedPrivacy").EnumerateArray().ToList();
        Assert.Single(priv);
        Assert.Equal(("connectOfficialQuota", "p-aaaaaaaaaaaa"), (S(priv[0], "action"), S(priv[0], "id")));
    }

    [Fact]
    public void PrivacyMode_KeepsTheMismatchMark_ItIsAFixedSentenceNotAnIdentity()
    {
        var r = Run("officialLink");
        var pm = r.GetProperty("privMismatch");
        Assert.Equal("Signed in as a different account", S(pm, "text"));
        Assert.Contains("mismatch", S(pm, "cls"));
        Assert.Equal("True", S(pm, "shown"));
        Assert.Equal("False", S(pm, "blurred"));
        Assert.Equal("False", S(pm, "pending"));
    }

    // ---------- AGS-8: visible feedback for the refresh button ----------

    // The motion preference is pinned per test: headless Chrome takes it from the OS, and a CI runner with animations
    // off reports "reduce", which turned the first version of this check red there (AGS-8 CI, 2a611e4).
    private const string NoReducedMotion = "--force-prefers-no-reduced-motion";
    private const string ReducedMotion = "--force-prefers-reduced-motion";

    [Fact]
    public void RefreshButton_SpinsFromTheClickUntilTheHostSaysDone_IgnoresClicksMeanwhile_AndStopsAt35s()
    {
        var r = Run("refreshButton", null, NoReducedMotion);
        Assert.Equal("False", S(r, "afterClick.reduced"));                // the pin took effect
        Assert.Equal("False", S(r, "before.spinning"));
        Assert.Equal("false", S(r, "before.busy"));
        Assert.Equal("none", S(r, "before.anim"));
        // the click: spinning at once, the glyph turning, one refresh asked of the host
        Assert.Equal("True", S(r, "afterClick.spinning"));
        Assert.Equal("true", S(r, "afterClick.busy"));
        Assert.Equal("spin", S(r, "afterClick.anim"));
        Assert.Equal(1, r.GetProperty("postedAfterClick").GetInt32());
        Assert.Equal(1, r.GetProperty("postedWhileBusy").GetInt32());     // two more clicks: nothing posted
        Assert.Equal("True", S(r, "afterPoll.spinning"));                 // a state poll does not end it
        Assert.Equal("False", S(r, "afterDone.spinning"));                // the host's "refreshDone" does
        Assert.Equal("false", S(r, "afterDone.busy"));
        Assert.Equal("none", S(r, "afterDone.anim"));
        // the next click spins again, and the 35 s cap ends it even without the host
        Assert.Equal("True", S(r, "afterSecondClick.spinning"));
        Assert.Equal(2, r.GetProperty("postedSecond").GetInt32());
        Assert.Contains(35000, r.GetProperty("capMs").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("False", S(r, "afterCap.spinning"));
        Assert.Equal("True", S(r, "afterThirdClick.spinning"));          // and clicks work again after the cap
        Assert.Equal(3, r.GetProperty("postedThird").GetInt32());
        Assert.Equal("False", S(r, "end.spinning"));
    }

    [Fact]
    public void RefreshButton_WithReducedMotion_ShowsAStaticBusyState_AndBehavesTheSame()
    {
        var r = Run("refreshButton", null, ReducedMotion);
        Assert.Equal("True", S(r, "afterClick.reduced"));                 // the pin took effect
        Assert.Equal("True", S(r, "afterClick.spinning"));
        Assert.Equal("true", S(r, "afterClick.busy"));
        Assert.Equal("none", S(r, "afterClick.anim"));                     // no rotation...
        Assert.Equal("0.45", S(r, "afterClick.glyphOpacity"));             // ...a dimmed glyph instead
        Assert.Equal("1", S(r, "afterDone.glyphOpacity"));
        Assert.Equal(1, r.GetProperty("postedWhileBusy").GetInt32());
        Assert.Equal("True", S(r, "afterPoll.spinning"));
        Assert.Equal("False", S(r, "afterDone.spinning"));
        Assert.Equal("False", S(r, "afterCap.spinning"));
        Assert.Equal(3, r.GetProperty("postedThird").GetInt32());
    }

    [Fact]
    public void OfficialReadTime_InTheTooltip_FollowsEachNewState()
    {
        var r = Run("officialTime");
        Assert.Contains("Official as of " + S(r, "old.expect") + ",", S(r, "old.tip"));
        Assert.Contains("Official as of " + S(r, "fresh.expect") + ",", S(r, "fresh.tip"));
        Assert.NotEqual(S(r, "old.tip"), S(r, "fresh.tip"));
    }

    [Fact]
    public void RefreshFooter_SaysWhatHappened_InBothLanguages()
    {
        var r = Run("refreshFooter");
        Assert.Equal("Refreshed; official quota updated", S(r, "en_read"));
        Assert.Equal("Refreshed; official quota was checked 12 min ago", S(r, "en_floor"));
        Assert.Equal("Refreshed; official quota was just checked", S(r, "en_just"));
        Assert.Equal("Refreshed; official quota could not be read this time", S(r, "en_failed"));
        Assert.Equal("Refreshed accounts and usage", S(r, "en_plain"));
        Assert.Equal("已刷新，官方额度已更新", S(r, "zh_read"));
        Assert.Equal("已刷新；官方额度 12 分钟前刚查过", S(r, "zh_floor"));
        Assert.Equal("已刷新；官方额度刚刚查过", S(r, "zh_just"));
        Assert.Equal("已刷新；官方额度这次没读到", S(r, "zh_failed"));
        Assert.Equal("已刷新账号与用量", S(r, "zh_plain"));
    }
}
