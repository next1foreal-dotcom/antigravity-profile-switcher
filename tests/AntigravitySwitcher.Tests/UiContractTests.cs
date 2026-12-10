using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;
using Xunit;

namespace AntigravitySwitcher.Tests;

/// <summary>
/// Static contract between Assets/ui.html and the WPF host: every action the page sends has a
/// host case (and vice versa), every host status key has both translations, and the page loads
/// no remote resources.
/// </summary>
public class UiContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string UiHtmlPath = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "Assets", "ui.html");
    private static readonly string MainWindowPath = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "MainWindow.xaml.cs");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AntigravitySwitcher.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("AntigravitySwitcher.sln not found above test output.");
    }

    private static HashSet<string> PageActions(string html) =>
        Regex.Matches(html, @"sendCmd\(\s*['""](\w+)['""]").Select(m => m.Groups[1].Value).ToHashSet();

    private static HashSet<string> HostCases(string cs) =>
        Regex.Matches(cs, @"case\s+""(\w+)""\s*:").Select(m => m.Groups[1].Value).ToHashSet();

    private static HashSet<string> I18nKeys(string html, string lang)
    {
        var m = Regex.Match(html, $@"/\*i18n:{lang}\*/(.*?)/\*end:{lang}\*/", RegexOptions.Singleline);
        Assert.True(m.Success, $"I18N block for '{lang}' missing (expected /*i18n:{lang}*/ ... /*end:{lang}*/).");
        return Regex.Matches(m.Groups[1].Value, @"(?<![\w.])(\w+)\s*:\s*""").Select(x => x.Groups[1].Value).ToHashSet();
    }

    [Fact]
    public void EveryPageActionHasAHostCase_AndNoHostCaseIsOrphaned()
    {
        var page = PageActions(File.ReadAllText(UiHtmlPath));
        var host = HostCases(File.ReadAllText(MainWindowPath));

        Assert.Empty(page.Except(host));
        Assert.Empty(host.Except(page));

        var expected = new[]
        {
            "uiReady", "dragWindow", "minimize", "hideToTray", "close", "refresh", "switchProfile",
            "stopProfile", "saveAccount", "reloginProfile", "deleteProfile", "restoreDefault",
            "openVaultFolder", "setPreferences", "toggleMaximize", "reportLayout", "setPrivacy", "revealAccount",
            "setQuotaSource",
        };
        Assert.Equal(expected.OrderBy(x => x), host.OrderBy(x => x));
    }

    [Fact]
    public void BothLanguagesDefineTheSameKeys_IncludingEveryHostStatusKey()
    {
        var html = File.ReadAllText(UiHtmlPath);
        var en = I18nKeys(html, "en");
        var zh = I18nKeys(html, "zh");

        Assert.Empty(en.Except(zh));
        Assert.Empty(zh.Except(en));
        Assert.Empty(StatusMessage.AllKeys.Except(en));
    }

    [Fact]
    public void EveryKeyReferencedByThePageIsTranslated()
    {
        var html = File.ReadAllText(UiHtmlPath);
        var en = I18nKeys(html, "en");

        var referenced = new HashSet<string>();
        foreach (Match m in Regex.Matches(html, @"data-i18n(?:-title|-ph)?=""(\w+)"""))
            referenced.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(html, @"\bt\(\s*""(\w+)"""))
            referenced.Add(m.Groups[1].Value);

        Assert.NotEmpty(referenced);
        Assert.Empty(referenced.Except(en));
    }

    [Fact]
    public void EditBranchOfSaveAccount_ReportsUpdated()
    {
        var host = File.ReadAllText(MainWindowPath);
        int start = host.IndexOf("var existing = _engine.Config.Profiles.First", StringComparison.Ordinal);
        int end = host.IndexOf("Task RefreshDashboardAsync()", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start, "edit branch not found");
        var edit = host[start..end];

        Assert.Contains("StatusMessage.Updated(", edit);
        Assert.DoesNotContain("StatusMessage.Saved(", edit);
        Assert.DoesNotContain("StatusMessage.Created(", edit);
    }

    [Fact]
    public void HostTheme_IsTakenFromThePageReport()
    {
        var host = File.ReadAllText(MainWindowPath);
        // uiReady and setPreferences (incl. matchMedia-triggered ones) both resolve through the same rule.
        Assert.True(Regex.Matches(host, @"UiLocalization\.ResolveHostDark\(").Count >= 2);
    }

    [Fact]
    public void FormControlsAreThemed_NoNativeSelectOrSystemCheckbox()
    {
        var html = File.ReadAllText(UiHtmlPath);

        // Plan picker is a themed listbox, not a native <select> (whose popup is drawn by Windows).
        Assert.DoesNotContain("<select", html);
        Assert.Contains("role=\"listbox\"", html);
        Assert.Contains("role=\"option\"", html);
        Assert.Contains("aria-haspopup=\"listbox\"", html);
        Assert.Contains("aria-expanded", html);

        // Checkboxes draw their own box from tokens.
        Assert.Matches(@"\.f-check input\{[^}]*appearance:none", html);
    }

    [Fact]
    public void HostScalesThePageWithTheWindow()
    {
        var host = File.ReadAllText(MainWindowPath);
        Assert.Contains("UiScale.For(", host);
        Assert.Contains("_contentHeight", host);
        Assert.Contains("ZoomFactor", host);
    }

    [Fact]
    public void UsageComesFromLocalLogsOnly_NoQuotaApiNoNetworkNoTokenReads()
    {
        var src = Path.Combine(RepoRoot, "src");
        var files = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".html") || f.EndsWith(".xaml"))
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .ToList();
        Assert.True(files.Count > 20, "scanned too few source files: " + files.Count);
        string[] banned = { "retrieveUserQuotaSummary", "cloudcode-pa", "googleapis.com", "HttpClient", "WebClient", "HttpWebRequest", "fetch(", "XMLHttpRequest", "WebSocket" };
        foreach (var f in files)
        {
            var text = File.ReadAllText(f);
            foreach (var b in banned)
                Assert.False(text.Contains(b, StringComparison.Ordinal), $"{Path.GetFileName(f)} contains '{b}'");
            // The OAuth marker may be checked for existence or deleted on relogin, never opened or read.
            Assert.DoesNotMatch(@"(ReadAll\w*|OpenRead|OpenText|new\s+FileStream|new\s+StreamReader)\([^;]*(GetOAuthMarkerPath|tokenPath|oauth)", text);
            // AGS-6: no credential store and no token/credential file, by name, anywhere (agy's own files included).
            foreach (var b in new[] { "CredRead", "CredEnumerate", "PasswordVault", "oauth_creds", "google_accounts.json", "credentials.json", "id_token", "refresh_token", "access_token" })
                Assert.False(text.Contains(b, StringComparison.OrdinalIgnoreCase), $"{Path.GetFileName(f)} contains '{b}'");
        }

        // AGS-6: the usage code starts exactly one kind of process, the official agy, and only from AgyCli.cs.
        var services = Path.Combine(src, "AntigravitySwitcher.Core", "Services");
        string[] usageCode = { "AccountUsageTracker.cs", "UsageLimits.cs", "OfficialQuotaReader.cs", "DashboardStateBuilder.cs", "AgyCli.cs" };
        foreach (var name in usageCode)
        {
            var text = File.ReadAllText(Path.Combine(services, name));
            bool starts = Regex.IsMatch(text, @"ProcessStartInfo|Process\s*\.\s*Start\s*\(|new\s+Process\b|\.\s*Start\s*\(\s*\)");
            Assert.True(name == "AgyCli.cs" ? starts : !starts, $"{name}: only AgyCli.cs may start a process in the usage code");
        }
        // N-4: AgyCli.cs itself has exactly one process start, and it is the ProcessStartInfo built from the fixed
        // command table (AgyProcessRunner.BuildStartInfo -> AgyCommands.Arguments). Nothing else there starts anything.
        var cliPath = Path.Combine(services, "AgyCli.cs");
        var cli = Regex.Replace(File.ReadAllText(cliPath), @"//[^\n]*|/\*.*?\*/", "", RegexOptions.Singleline);
        // R3-3: whitespace is allowed anywhere in the call ("Process.Start (psi)", "proc . Start ( )")
        Assert.Single(Regex.Matches(cli, @"\.\s*Start\s*\("));
        Assert.Single(Regex.Matches(cli, @"proc\.Start\(\)"));
        Assert.Empty(Regex.Matches(cli, @"Process\s*\.\s*Start\s*\("));
        Assert.Matches(@"var\s+psi\s*=\s*BuildStartInfo\(agyExePath,\s*command\);\s*using\s+var\s+proc\s*=\s*new\s+Process\s*\{\s*StartInfo\s*=\s*psi\s*\};\s*proc\.Start\(\);?",
            Regex.Replace(File.ReadAllText(cliPath), @"\s+", " "));
        Assert.Single(Regex.Matches(cli, @"AgyCommands\.Arguments\("));

        // every process start in the whole app is in a known file, and none of the others mentions agy
        var starters = files.Where(f => Regex.IsMatch(File.ReadAllText(f), @"ProcessStartInfo|Process\s*\.\s*Start\s*\(|new\s+Process\b"))
            .Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "AgyCli.cs", "MainWindow.xaml.cs", "SharedWorkspaceLinker.cs", "WindowsProcessController.cs" }, starters);
        foreach (var f in files.Where(f => Path.GetFileName(f) != "AgyCli.cs" && starters.Contains(Path.GetFileName(f))))
            Assert.DoesNotMatch(@"(?i)agy\.exe|""agy""|AgyCommands\.|AgyCommand\.|AgyProcessRunner\.BuildStartInfo", File.ReadAllText(f));
        // no way around the checks above by building names at run time: no Process type by reflection, no "agy" or
        // ".exe" glued together from pieces, anywhere in the app
        foreach (var f in files)
            Assert.DoesNotMatch(@"GetType\(\s*""System\.Diagnostics|Activator\.CreateInstance\([^)]*Process|(?i)""a""\s*\+\s*""gy|""agy""\s*\+|\+\s*""\.exe""", File.ReadAllText(f));
    }

    /// <summary>
    /// AGS-6 hard constraint: agy is only ever started with exactly <c>login --status</c> or <c>usage --json</c>.
    /// Static on purpose (it must never start agy to check): the command table holds exactly those two sets, the
    /// enum has exactly two values, the arguments reach the process only through that table, and no other
    /// command-line flag is written anywhere in AgyCli.cs.
    /// </summary>
    [Fact]
    public void AgyIsOnlyEverStartedWithLoginStatusOrUsageJson()
    {
        var path = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.Core", "Services", "AgyCli.cs");
        var code = Regex.Replace(File.ReadAllText(path), @"//[^\n]*|/\*.*?\*/", "", RegexOptions.Singleline);

        var enumBody = Regex.Match(code, @"enum\s+AgyCommand\s*\{([^}]*)\}");
        Assert.True(enumBody.Success, "AgyCommand enum not found");
        Assert.Equal(new[] { "LoginStatus", "UsageJson" }, enumBody.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var table = Regex.Match(code, @"IReadOnlyList<string>\s+Arguments\(AgyCommand command\)\s*=>\s*command\s+switch\s*\{(.*?)\};", RegexOptions.Singleline);
        Assert.True(table.Success, "AgyCommands.Arguments table not found");
        var sets = Regex.Matches(table.Groups[1].Value, @"new\s*(?:string)?\[\]\s*\{([^}]*)\}")
            .Select(m => string.Join(" ", Regex.Matches(m.Groups[1].Value, "\"([^\"]*)\"").Select(x => x.Groups[1].Value)))
            .ToArray();
        Assert.Equal(new[] { "login --status", "usage --json" }, sets);
        var arms = table.Groups[1].Value.Split("=>").Length - 1;
        Assert.Equal(3, arms);                                     // two commands + the refusing default arm
        Assert.Contains("throw new ArgumentOutOfRangeException", table.Groups[1].Value);

        // arguments reach the process only through the table: one ArgumentList.Add, fed by Arguments(command)
        Assert.Single(Regex.Matches(code, @"ArgumentList\.Add\("));
        Assert.Matches(@"var\s+args\s*=\s*AgyCommands\.Arguments\(command\);[\s\S]*foreach\s*\(var\s+a\s+in\s+args\)\s*psi\.ArgumentList\.Add\(a\);", code);
        Assert.DoesNotMatch(@"\.Arguments\s*=|Arguments\s*=\s*[$""]|ProcessStartInfo\([^)]*,|Process\.Start\(", code);
        Assert.Single(Regex.Matches(code, @"new\s+ProcessStartInfo\("));
        Assert.Single(Regex.Matches(code, @"new\s+Process\s*\{"));

        // no other flag or sub-command is spelled anywhere in the file
        var flags = Regex.Matches(code, "\"(-{1,2}[A-Za-z][\\w-]*)\"").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "--json", "--status" }, flags);
        foreach (var word in new[] { "logout", "version", "update", "upgrade", "auth", "token", "config", "chat", "run", "exec", "serve", "daemon", "--version", "-v" })
            Assert.DoesNotMatch($"\"{Regex.Escape(word)}\"", code);

        // and nothing else in src names an agy argument set or starts agy by name
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot, "src"), "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                                 && Path.GetFileName(f) != "AgyCli.cs"))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotMatch(@"""--status""|""--json""|""usage""\s*,|""login""\s*,", text);
        }
    }

    [Fact]
    public void UsageIsLabelledAsAnEstimate_InBothLanguages()
    {
        var html = File.ReadAllText(UiHtmlPath);
        Assert.Contains("estimateTip", html);
        Assert.Contains("非 Google 官方额度", html);
        Assert.Contains("not Google's official quota", html);
        Assert.Contains("win7d", html);
        var readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));
        Assert.Contains("local logs", readme);
    }

    [Fact]
    public void ReleaseBuildCarriesNoDebugCommandLineBackdoors()
    {
        var appPath = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "App.xaml.cs");
        var sources = new[] { File.ReadAllText(appPath), File.ReadAllText(MainWindowPath), File.ReadAllText(UiHtmlPath) };
        var banned = new[] { "--self-screenshot", "--open-add-modal", "Wv2Preview", "CapturePreviewAsync", "openAddModal", "SelfScreenshot", "SelfTest" };

        foreach (var src in sources)
            foreach (var token in banned)
                Assert.DoesNotContain(token, src);
    }

    // The page half (the windowState message flips the button, the button posts toggleMaximize) is a behaviour
    // test now: PageBehaviourTests.WindowStateMessage_FlipsTheMaximizeButton_AndTheButtonAsksTheHost (AGS-2-CR1 #6).
    // What stays here is host code the test project cannot run (WPF).
    [Fact]
    public void Host_ReportsTheWindowState_AndClampsMaximizeToTheWorkArea()
    {
        var host = File.ReadAllText(MainWindowPath);

        // Host pushes the window state so the button icon follows Win+Up, snap and double-click.
        // (the host writes the JSON inside a C# string, so the quotes there are escaped)
        Assert.Contains("\\\"type\\\":\\\"windowState\\\"", host);
        Assert.Matches(@"OnWindowStateChanged[^}]*PostWindowState\(\)", host);

        // Maximized bounds are clamped to the monitor work area (taskbar stays visible).
        Assert.Contains("WM_GETMINMAXINFO", host);
        Assert.Contains("WindowGeometry.MaximizedPlacement", host);
    }

    [Fact]
    public void PageLoadsNoRemoteResources_AndBundledFontsExist()
    {
        var html = File.ReadAllText(UiHtmlPath);
        Assert.DoesNotMatch(@"https?://", html);

        var fontUrls = Regex.Matches(html, @"url\(\s*['""]?(fonts/[\w.\-]+\.woff2)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(fontUrls);
        var assets = Path.GetDirectoryName(UiHtmlPath)!;
        foreach (var rel in fontUrls)
            Assert.True(File.Exists(Path.Combine(assets, rel)), $"Missing bundled font {rel}");

        Assert.True(File.Exists(Path.Combine(assets, "fonts", "OFL-Fraunces.txt")));
        Assert.True(File.Exists(Path.Combine(assets, "fonts", "OFL-Geist.txt")));
    }

    [Fact]
    public void PrivacyToggle_IsAnAccessibleTitleBarButton_InBothLanguages()
    {
        var html = File.ReadAllText(UiHtmlPath);
        Assert.Matches(@"<button id=""btnPrivacy""[^>]*aria-pressed=", html);
        Assert.Contains("privacy", I18nKeys(html, "zh"));
        Assert.Contains("privacy", I18nKeys(html, "en"));
        Assert.Contains("隐私模式（隐藏账号）", html);
        Assert.Contains("Privacy mode (hide accounts)", html);
        Assert.Contains("sendCmd(\"setPrivacy\"", html);
    }

    // Page_NeverRendersVaultPaths… and EditInPrivacyMode_FetchesRealValuesOnDemand… were substring checks
    // (AGS-4-CR1 M6); they are now behaviour tests in PageBehaviourTests (vaultPath, privacyEdit).

    [Fact]
    public void Host_ResolvesAliasedIds_ForEveryIdCarryingCommand()
    {
        var cs = File.ReadAllText(MainWindowPath);
        // Every id the page sends back is read through ReadProfileId, which maps privacy aliases to real ids:
        // no handler reads "id" / "editingId" itself, and each id-carrying action goes through the helper.
        Assert.DoesNotMatch(@"TryGetProperty\(\s*""(id|editingId)""", cs);
        Assert.Matches(@"ReadProfileId\(root, ""editingId""\)", cs);
        Assert.True(Regex.Matches(cs, @"ReadProfileId\(root, ""id""\)").Count >= 4, "switch/stop/relogin/delete must resolve ids");
        // reveal resolves the alias inside RevealDetail, which also refuses to answer while privacy is off
        Assert.Contains("PrivacyMask.RevealDetail(ReadString(root, \"id\"), ReadString(root, \"requestId\"), _engine.Config.Profiles, PrivacyOn)", cs);
        Assert.Contains("requestId = shown.RequestId", cs);
        Assert.Contains("PrivacyMask.ResolveId", cs);
    }

    // Host wiring the test project cannot execute (WPF/WinForms): structural on purpose. The behaviour behind each
    // call is tested in Core (TrayPalette, HostStrings.ErrorDialogBody, PrivacyMask.TrayLabels).
    [Fact]
    public void Host_ThemesTheTray_AndKeepsHandledErrorsOutOfTheErrorDialog()
    {
        var host = File.ReadAllText(MainWindowPath);
        var app = File.ReadAllText(Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "App.xaml.cs"));
        var tray = File.ReadAllText(Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "Services", "TrayIconService.cs"));
        // tray follows the resolved theme: on every host re-theme and at tray creation; labels come from TrayLabels
        // each call must start its own line, so a commented-out call does not count
        Assert.Matches(@"void ApplyHostTheme\(bool dark\)[^}]*\n[ \t]*_trayService\?\.SetTheme\(dark\);", host);
        Assert.Matches(@"\n[ \t]*_trayService\.SetTheme\(_isDarkTheme\);", host);
        Assert.Contains("PrivacyMask.TrayLabels(", tray);
        Assert.Contains("TrayPalette.For(dark)", tray);
        // a failing poll, or a failing refresh after an action error, is logged rather than shown as a second report
        Assert.Matches(@"_pollTimer\.Tick \+= async[\s\S]{0,300}catch \(Exception ex\) \{ App\.LogError\(ex\); \}", host);
        Assert.Matches(@"StatusMessage\.ActionError\(ex\.Message\);[\s\S]{0,300}try \{ await RefreshDashboardAsync\(\); \}\s*catch \(Exception again\) \{ App\.LogError\(again\); \}", host);
        // the dialog body is the localized sentence around the masked detail
        Assert.Contains("strings.ErrorDialogBody(message)", app);
    }
}
