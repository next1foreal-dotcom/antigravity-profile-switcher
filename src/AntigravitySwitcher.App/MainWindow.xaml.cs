using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AntigravitySwitcher.App.Interop;
using AntigravitySwitcher.App.Services;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Microsoft.Web.WebView2.Core;

namespace AntigravitySwitcher.App;

public partial class MainWindow : Window
{
    private readonly SwitcherEngine _engine;
    private readonly WindowsProcessController _processController;
    private readonly DispatcherTimer _pollTimer;
    // Official quota per account (AGS-7): agy runs inside each account's own folder. The active account is read every
    // 5 minutes; the others only when the window is opened or shown, or on refresh. One agy process at a time.
    private readonly OfficialQuotaReader _officialQuota;
    // What the next refresh pass tells the reader: a plain poll, the window just shown, or the refresh button.
    private bool _wasVisible;

    private TrayIconService? _trayService;
    private string _logoDataUri = string.Empty;
    private bool _isWebViewReady;
    // Height (CSS px at zoom 1) the page needs to show every row; reported by the page, used by ApplyUiScale.
    private double _contentHeight = UiScale.BaseHeight;
    private bool _isBusySwitching;
    // One refresh at a time; a request during a pass (privacy toggled mid-poll) is coalesced into one bounded
    // follow-up pass, and a pass whose settings changed while it ran asks for that follow-up itself.
    private readonly CoalescingRefresh _refresh = new();
    // The title-bar refresh button (AGS-8): one click at a time, busy until the reads it caused finished, at most 35 s.
    private readonly RefreshClick _refreshClick = new();

    // Footer status as a translation key; null = the page's default line. Written only through SetStatus, which stamps
    // each write with a sequence number, so a late refresh line never overwrites a newer one (AGS-8 R1).
    private readonly FooterStatus _footer = new();
    private string? _busyProfileId;
    private bool _isDarkTheme = true;

    // Virtual host that serves Assets/ (ui.html + bundled fonts) from the output folder.
    // ".example" is reserved (RFC 2606), so it never collides with a real site or waits on DNS.
    private const string AssetsHost = "appassets.example";

    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Host-side strings (tray, balloon, title, error dialog) in the resolved UI language.</summary>
    public HostStrings Strings => HostStrings.For(ResolvedLanguage);

    private string ResolvedLanguage => UiLocalization.ResolveLanguage(_engine.Config.Language, CultureInfo.CurrentUICulture);

    public MainWindow()
    {
        InitializeComponent();

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultExe = Path.Combine(localAppData, "Programs", "antigravity", "Antigravity.exe");
        var configPath = Path.Combine(localAppData, "AntigravitySwitcher", "switcher-config.json");
        var legacyProfilesRoot = @"C:\AntigravityProfiles";
        var profilesRoot = Directory.Exists(legacyProfilesRoot)
            ? legacyProfilesRoot
            : Path.Combine(localAppData, "AntigravitySwitcher", "Profiles");

        _processController = new WindowsProcessController();
        _engine = new SwitcherEngine(configPath, profilesRoot, defaultExe, _processController);
        _officialQuota = new OfficialQuotaReader(new AgyProcessRunner(), AgyLocator.FindOnThisMachine, AgyVersionProbe.Probe, log: App.LogNote)
        {
            Enabled = _engine.Config.ReadQuotaWithAgy,
        };
        Title = Strings.WindowTitle;
        // First-paint guess only; the page's resolvedTheme takes over at uiReady.
        _isDarkTheme = UiLocalization.ResolveHostDark(null, _engine.Config.Theme, IsWindowsAppsLightTheme());
        ApplyHostTheme(_isDarkTheme);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
        WebView.SizeChanged += (_, _) => ApplyUiScale();
        ApplyResizeInset();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2000),
        };
        // A failing poll is logged, not shown: an unhandled exception here would raise the error dialog every
        // 2 s (DispatcherTimer keeps ticking under the modal), and the next user action reports any lasting problem.
        _pollTimer.Tick += async (_, _) =>
        {
            try { await RefreshDashboardAsync(); }
            catch (Exception ex) { App.LogError(ex); }
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        DwmInterop.ApplyWindows11DarkRoundedFrame(hwnd);
        DwmInterop.ApplyFrameTheme(hwnd, _isDarkTheme);
        HwndSource.FromHwnd(hwnd)?.AddHook(WindowProc);
    }

    // Borderless (WindowStyle=None) windows maximize over the whole monitor by default, hiding the
    // taskbar and overhanging the edges. Clamp the maximized bounds to the monitor's work area.
    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WindowInterop.WM_GETMINMAXINFO && WindowInterop.TryGetMonitorAreas(hwnd, out var monitor, out var work))
            WindowInterop.WriteMaxPlacement(lParam, WindowGeometry.MaximizedPlacement(monitor, work));
        return IntPtr.Zero; // let WPF still apply MinWidth/MinHeight to the same message
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        ApplyResizeInset();
        PostWindowState();
        OnVisibilityChanged();
    }

    /// <summary>Shown and not minimized: only then may agy run for accounts other than the active one.</summary>
    private bool WindowVisible => IsVisible && WindowState != WindowState.Minimized;

    // Hidden to the tray or minimized: the reader stops reading other accounts at once. Shown again: one read of the
    // other accounts is due (each still at most once per 30 minutes).
    private void OnVisibilityChanged()
    {
        var visible = WindowVisible;
        _officialQuota.SetWindowVisible(visible);
        if (visible && !_wasVisible && _isWebViewReady)
        {
            _officialQuota.Request(QuotaTrigger.WindowShown);   // registered now, served by the next pass
            _ = RefreshDashboardSafeAsync();
        }
        _wasVisible = visible;
    }

    private async Task RefreshDashboardSafeAsync()
    {
        try { await RefreshDashboardAsync(); }
        catch (Exception ex) { App.LogError(ex); }
    }

    // Large windows zoom the page as a whole (see UiScale) rather than spreading a small layout across the
    // screen. Programmatic ZoomFactor still works with IsZoomControlEnabled=false (that only blocks Ctrl+wheel).
    // Quantized to 0.01 so a live drag-resize does not re-layout the page on every pixel.
    private void ApplyUiScale()
    {
        var zoom = Math.Round(UiScale.For(WebView.ActualWidth, WebView.ActualHeight, _contentHeight), 2);
        if (Math.Abs(WebView.ZoomFactor - zoom) >= 0.005) WebView.ZoomFactor = zoom;
    }

    // The WebView2 child HWND swallows mouse input, so the WindowChrome resize band is only reachable
    // where the host window itself is exposed: keep a strip as wide as ResizeBorderThickness around the
    // WebView while restored (it is painted in the page colour, so it reads as part of the page).
    // Maximized windows cannot be resized, so the WebView fills the work area edge to edge.
    private void ApplyResizeInset()
    {
        var band = System.Windows.Shell.WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness ?? new Thickness(6);
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(0) : band;
    }

    private void PostWindowState()
    {
        if (!_isWebViewReady || WebView.CoreWebView2 == null)
            return;
        var maximized = WindowState == WindowState.Maximized ? "true" : "false";
        WebView.CoreWebView2.PostWebMessageAsJson($"{{\"type\":\"windowState\",\"maximized\":{maximized}}}");
    }

    /// <summary>The only way the footer line is written: every write gets the next sequence number.</summary>
    private void SetStatus(StatusMessage? message) => _footer.Set(message);

    /// <summary>The refresh click is over (or was ignored): the page stops the busy button.</summary>
    private void PostRefreshDone()
    {
        if (_isWebViewReady && WebView.CoreWebView2 != null)
            WebView.CoreWebView2.PostWebMessageAsJson("{\"type\":\"refreshDone\"}");
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadLogoDataUri();
        InitializeTrayIcon();
        await InitializeWebViewAsync();
    }

    private void LoadLogoDataUri()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/logo.png", UriKind.Absolute);
            var res = Application.GetResourceStream(uri);
            if (res != null)
            {
                using var ms = new MemoryStream();
                res.Stream.CopyTo(ms);
                _logoDataUri = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
            }
        }
        catch { }
    }

    private async Task InitializeWebViewAsync()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cacheDir = Path.Combine(localAppData, "AntigravitySwitcher", "WebView2Cache");

        Directory.CreateDirectory(cacheDir);
        var env = await CoreWebView2Environment.CreateAsync(null, cacheDir);
        await WebView.EnsureCoreWebView2Async(env);

        WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        WebView.CoreWebView2.Settings.IsZoomControlEnabled = false;
        WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        // Serve ui.html and its bundled fonts from <output>/Assets over a virtual https origin so
        // @font-face can use relative URLs; nothing is fetched from the network.
        var assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            AssetsHost, assetsDir, CoreWebView2HostResourceAccessKind.Deny);

        // Hand the stored preferences to the page before its first paint (no language/theme flash).
        var boot = JsonSerializer.Serialize(CurrentPreferences(), CamelCaseJson);
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync($"window.__AGS_BOOT = {boot};");

        WebView.CoreWebView2.Navigate($"https://{AssetsHost}/ui.html");
    }

    private UiPreferencesState CurrentPreferences() =>
        new(_engine.Config.Language, _engine.Config.Theme, ResolvedLanguage, _engine.Config.PrivacyMode);

    private bool PrivacyOn => _engine.Config.PrivacyMode;

    /// <summary>Text the host shows outside the page (error dialog): masked when privacy mode is on.</summary>
    public string MaskForDisplay(string? text) =>
        PrivacyOn ? PrivacyMask.MaskText(text, _engine.Config.Profiles.ToList()) : text ?? string.Empty;

    /// <summary>
    /// Every profile id the page sends back is read here. In privacy mode the page only knows aliases
    /// ("p-…", see PrivacyMask.AliasId); map them to the real id. Real ids pass through unchanged.
    /// </summary>
    private string? ReadProfileId(JsonElement root, string property) =>
        PrivacyMask.ResolveId(ReadString(root, property), _engine.Config.Profiles);

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private void ApplyHostTheme(bool dark)
    {
        _isDarkTheme = dark;
        // Page floor of each joyboi look: blackboard #0A0A0A, whiteboard #F7F7F6.
        Background = new SolidColorBrush(dark ? Color.FromRgb(0x0A, 0x0A, 0x0A) : Color.FromRgb(0xF7, 0xF7, 0xF6));
        var hwnd = new WindowInteropHelper(this).Handle;
        DwmInterop.ApplyFrameTheme(hwnd, dark);
        // The tray menu follows the same resolved theme (AGS-2-CR1 #7).
        _trayService?.SetTheme(dark);
    }

    private static bool IsWindowsAppsLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadResolvedTheme(JsonElement root) =>
        root.TryGetProperty("resolvedTheme", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var actEl))
                return;

            var action = actEl.GetString() ?? string.Empty;
            switch (action)
            {
                case "uiReady":
                    ApplyHostTheme(UiLocalization.ResolveHostDark(ReadResolvedTheme(root), _engine.Config.Theme, IsWindowsAppsLightTheme()));
                    _isWebViewReady = true;
                    PostWindowState();
                    ApplyUiScale();
                    // the window was just opened: the other accounts' official quota is due once (throttled inside)
                    _wasVisible = WindowVisible;
                    _officialQuota.Request(QuotaTrigger.WindowShown);
                    await RefreshDashboardAsync();
                    _pollTimer.Start();
                    break;

                case "dragWindow":
                    var hwnd = new WindowInteropHelper(this).Handle;
                    DwmInterop.BeginNativeWindowDrag(hwnd);
                    break;

                case "minimize":
                    WindowState = WindowState.Minimized;
                    break;

                case "toggleMaximize":
                    ToggleMaximize();
                    break;

                case "reportLayout":
                    if (root.TryGetProperty("height", out var lh) && lh.TryGetDouble(out var need)
                        && double.IsFinite(need) && need is >= 200 and <= 6000)
                    {
                        _contentHeight = need;
                        ApplyUiScale();
                    }
                    break;

                case "hideToTray":
                    Hide();
                    _trayService?.ShowBalloon(Strings.TrayBalloonTitle, Strings.TrayBalloonText);
                    break;

                case "setPreferences":
                    {
                        string? lang = root.TryGetProperty("language", out var lg) ? lg.GetString() : _engine.Config.Language;
                        string? theme = root.TryGetProperty("theme", out var th) ? th.GetString() : _engine.Config.Theme;
                        // Writes the config only when the stored choice changed (a Windows light/dark flip
                        // under Theme = "system" re-sends identical values and must not rewrite the file),
                        // but always re-themes the host from the page's matchMedia result.
                        _engine.SetUiPreferences(lang, theme);
                        ApplyHostTheme(UiLocalization.ResolveHostDark(ReadResolvedTheme(root), _engine.Config.Theme, IsWindowsAppsLightTheme()));
                        Title = Strings.WindowTitle;
                        _trayService?.SetStrings(Strings);
                        await RefreshDashboardAsync();
                    }
                    break;

                case "setPrivacy":
                    if (root.TryGetProperty("enabled", out var pv) && (pv.ValueKind == JsonValueKind.True || pv.ValueKind == JsonValueKind.False))
                    {
                        _engine.SetPrivacyMode(pv.GetBoolean());
                        // The refresh rebuilds both the page state and the tray menu with the new setting.
                        await RefreshDashboardAsync();
                    }
                    break;

                case "revealAccount":
                    // Edit sheet in privacy mode: the real name/note of this one profile only, on demand, and
                    // only while privacy mode is on (RevealDetail returns null otherwise: no reply at all).
                    // The page puts them into obscured inputs and drops them when the sheet closes.
                    // The page's requestId is echoed so a reply to an already-closed sheet is dropped (AGS-4-CR1 M3).
                    if (PrivacyMask.RevealDetail(ReadString(root, "id"), ReadString(root, "requestId"), _engine.Config.Profiles, PrivacyOn) is { } shown)
                    {
                        var detail = JsonSerializer.Serialize(new
                        {
                            type = "accountDetail",
                            id = shown.Id,
                            name = shown.Name,
                            subtitle = shown.Subtitle,
                            requestId = shown.RequestId,
                        }, CamelCaseJson);
                        WebView.CoreWebView2.PostWebMessageAsJson(detail);
                    }
                    break;

                case "close":
                    ExitApplication();
                    break;

                case "refresh":
                    try
                    {
                        var footerAtClick = _footer.Read().Seq;
                        // A click while one runs starts nothing. The page spins the button until "refreshDone".
                        var outcome = await _refreshClick.RunAsync(async () =>
                        {
                            _engine.ReloadProfilesFromDisk();
                            // a manual refresh may read the official quota once more (still one agy process at a time). It is
                            // registered with the reader now, so a pass already in flight (which the coalescer joins) cannot lose it.
                            var ticket = _officialQuota.Request(QuotaTrigger.ManualRefresh);
                            await RefreshDashboardAsync();
                            // what the reads this click caused came to: served by the tick of this or a later pass
                            return await ticket.Outcome;
                        });
                        // the footer says what happened, unless another action wrote its own line meanwhile (that line
                        // wins, and its own refresh already posts it: no pass of ours re-posts an older line)
                        if (outcome is { } done && _footer.SetIfUnchangedSince(footerAtClick, StatusMessage.ForRefresh(done)))
                            await RefreshDashboardAsync();
                    }
                    finally { PostRefreshDone(); }
                    break;

                case "setQuotaSource":
                    if (root.TryGetProperty("official", out var oq) && (oq.ValueKind == JsonValueKind.True || oq.ValueKind == JsonValueKind.False))
                    {
                        _engine.SetReadQuotaWithAgy(oq.GetBoolean());
                        // off: no hidden agy process is started from now on (the reader checks this before every launch);
                        // only the user-clicked connect below still opens agy
                        _officialQuota.Enabled = _engine.Config.ReadQuotaWithAgy;
                        await RefreshDashboardAsync();
                    }
                    break;

                case "connectOfficialQuota":
                    // The user's click on "Connect official quota" in the account's menu: the only way the visible
                    // agy sign-in console is ever opened (it runs in that account's folder; the user pastes the code).
                    if (ReadProfileId(root, "id") is string connectId
                        && _engine.Config.Profiles.FirstOrDefault(p => string.Equals(p.Id, connectId, StringComparison.OrdinalIgnoreCase)) is { } connectProfile)
                    {
                        // the real outcome: "opened" only once the console started; while it waits for a running
                        // hidden read, a neutral "opening…" is shown first
                        var pending = Task.Run(() => _officialQuota.ConnectAsync(connectProfile));
                        if (await Task.WhenAny(pending, Task.Delay(300)) != pending)
                        {
                            SetStatus(StatusMessage.ConnectOpening(connectProfile.DisplayName));
                            await RefreshDashboardAsync();
                        }
                        var outcome = await pending;
                        SetStatus(outcome switch
                        {
                            ConnectStart.Started => StatusMessage.ConnectOpened(connectProfile.DisplayName),
                            ConnectStart.AlreadyOpen => StatusMessage.ConnectAlreadyOpen(),
                            ConnectStart.Failed => StatusMessage.ConnectFailed(),
                            _ => StatusMessage.ConnectUnavailable(),
                        });
                        await RefreshDashboardAsync();
                    }
                    break;

                case "switchProfile":
                    if (ReadProfileId(root, "id") is string targetId)
                        await ExecuteSwitchToProfileAsync(targetId);
                    break;

                case "stopProfile":
                    if (ReadProfileId(root, "id") is string stopId)
                    {
                        var pName = _engine.Config.Profiles.FirstOrDefault(p => p.Id == stopId)?.DisplayName ?? stopId;
                        SetStatus(StatusMessage.Closing(pName));
                        await RefreshDashboardAsync();
                        await Task.Run(async () => await _engine.StopProfileAsync(stopId));
                        SetStatus(StatusMessage.Closed(pName));
                        await RefreshDashboardAsync();
                    }
                    break;

                case "saveAccount":
                    await HandleSaveAccountAsync(root);
                    break;

                case "reloginProfile":
                    if (ReadProfileId(root, "id") is string relogId)
                    {
                        SetStatus(StatusMessage.ResettingSignIn());
                        await RefreshDashboardAsync();
                        await Task.Run(async () => await _engine.ResetAndLaunchSignInAsync(relogId));
                        SetStatus(StatusMessage.SignInReopened());
                        await RefreshDashboardAsync();
                    }
                    break;

                case "deleteProfile":
                    if (ReadProfileId(root, "id") is string deleteId)
                    {
                        bool delDisk = root.TryGetProperty("deleteDisk", out var dd) && dd.GetBoolean();
                        var targetProfile = _engine.Config.Profiles.FirstOrDefault(p =>
                            string.Equals(p.Id, deleteId, StringComparison.OrdinalIgnoreCase));

                        SetStatus(StatusMessage.Removing(delDisk));
                        await RefreshDashboardAsync();

                        await Task.Run(async () =>
                        {
                            if (targetProfile == null || !targetProfile.IsDefaultProfile)
                            {
                                await _engine.StopProfileAsync(deleteId);
                            }
                            _engine.RemoveProfile(deleteId, delDisk);
                        });

                        SetStatus(targetProfile?.IsDefaultProfile == true
                            ? StatusMessage.HidPrimary()
                            : StatusMessage.Removed(delDisk));
                        await RefreshDashboardAsync();
                    }
                    break;

                case "restoreDefault":
                    await Task.Run(() => _engine.RestoreDefaultProfile());
                    SetStatus(StatusMessage.RestoredPrimary());
                    await RefreshDashboardAsync();
                    break;

                case "openVaultFolder":
                    Directory.CreateDirectory(_engine.Config.ProfilesRootDir);
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{_engine.Config.ProfilesRootDir}\"",
                        UseShellExecute = true,
                    });
                    break;
            }
        }
        catch (Exception ex)
        {
            // Reported once, in the footer (localized st_actionError). If even that refresh fails, log it rather
            // than letting it reach the error dialog as a second report of the same failure (AGS-2-CR1 #10).
            var error = StatusMessage.ActionError(ex.Message);
            SetStatus(error);
            try { await RefreshDashboardAsync(); }
            catch (Exception again) { App.LogError(again); }
        }
    }

    private async Task HandleSaveAccountAsync(JsonElement root)
    {
        string? editingId = ReadProfileId(root, "editingId");
        string name = root.GetProperty("name").GetString()?.Trim() ?? string.Empty;
        string subtitle = root.TryGetProperty("subtitle", out var sb) ? (sb.GetString()?.Trim() ?? string.Empty) : string.Empty;
        string tierOverride = root.TryGetProperty("tierOverride", out var tr) ? (tr.GetString()?.Trim() ?? string.Empty) : string.Empty;
        bool shareChats = !root.TryGetProperty("shareChats", out var sc) || sc.GetBoolean();
        // The per-account 5h/7d call limits (AGS-4) no longer fit the cost-based quota: the form no longer sends them
        // and the stored Steps5hLimit/Steps7dLimit stay in the config untouched (AGS-6).
        // The page no longer picks an accent (avatar colour is derived from the account id);
        // keep whatever the host already stores, and a neutral default for new slots.
        string? accentHex = root.TryGetProperty("accentHex", out var ac) && ac.ValueKind == JsonValueKind.String
            ? ac.GetString()
            : null;
        bool openAndSignIn = root.TryGetProperty("openAndSignIn", out var os) && os.GetBoolean();

        if (string.IsNullOrWhiteSpace(editingId))
        {
            AccountProfile created;
            try
            {
                created = await Task.Run(() => _engine.AddProfile(name, subtitle, accentHex ?? "#6366F1", shareChats));
            }
            catch (MaskedNameException)
            {
                // A privacy-mode mask is never stored as a name (it would become the id and vault folder).
                SetStatus(StatusMessage.NameIsMask());
                await RefreshDashboardAsync();
                return;
            }
            _engine.UsageTracker.SetTierOverride(created.Id, tierOverride);
            if (openAndSignIn)
            {
                await Task.Run(async () => await _engine.SwitchToProfileAsync(created.Id));
                SetStatus(StatusMessage.OpenedForSignIn(created.DisplayName));
            }
            else
            {
                SetStatus(StatusMessage.Created(created.DisplayName));
            }
        }
        else
        {
            var existing = _engine.Config.Profiles.First(p => p.Id == editingId);
            if (PrivacyOn)
            {
                // The sheet only ever shows real values fetched via revealAccount; if dots come back anyway,
                // keep what is stored rather than renaming the account to its mask.
                name = PrivacyMask.KeepOriginalIfMasked(name, existing.DisplayName, PrivacyMask.MaskName(existing.DisplayName));
                subtitle = PrivacyMask.KeepOriginalIfMasked(subtitle, existing.Subtitle, PrivacyMask.MaskSubtitle(existing.Subtitle, _engine.Config.Profiles));
            }
            _engine.UpdateProfile(editingId, name, subtitle, accentHex ?? existing.AccentHex);
            _engine.UsageTracker.SetTierOverride(editingId, tierOverride);
            if (!existing.IsDefaultProfile && _engine.IsSharedChatsEnabled(existing) != shareChats)
            {
                SetStatus(StatusMessage.UpdatingShare(name));
                await RefreshDashboardAsync();
                await Task.Run(async () => await _engine.SetSharedChatsAsync(editingId, shareChats));
            }
            SetStatus(StatusMessage.Updated(name));
        }

        await RefreshDashboardAsync();
    }

    private Task RefreshDashboardAsync() =>
        _isWebViewReady ? _refresh.RunAsync(RefreshPassAsync) : Task.CompletedTask;

    /// <summary>
    /// Builds and posts one state. Settings (incl. privacy) are captured at the start of the pass; returns true
    /// when they changed while it ran, so the coalescer runs one more pass built from the new settings.
    /// </summary>
    private async Task<bool> RefreshPassAsync()
    {
        var profiles = _engine.Config.Profiles.ToList();
        var isBusy = _isBusySwitching;
        var busyId = _busyProfileId;
        var footer = _footer.Read();
        var status = footer.Message;
        var prefs = CurrentPreferences();
        var calibration = new Dictionary<string, double>(_engine.Config.QuotaCalibration ?? new Dictionary<string, double>());
        var runningMap = await Task.Run(() =>
        {
            var map = _engine.GetRunningPidsByProfileId();
            var activeIds = map.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).ToList();
            if (activeIds.Count > 0)
            {
                _engine.UsageTracker.RecordActiveHeartbeat(activeIds);
            }
            return map;
        });

        // Back on the UI thread, with the live switch and the live window state (either may have changed while the
        // running map was read): the poll never waits for agy; it may start one background read (throttled inside)
        // and draws the last good readings. The active account comes from the running map, so it is known here.
        var readQuotaWithAgy = _engine.Config.ReadQuotaWithAgy;
        _officialQuota.Enabled = readQuotaWithAgy;
        var activeId = OfficialQuotaReader.ActiveProfileId(runningMap, _engine.Config.LastActiveProfileId);
        _ = _officialQuota.Tick(profiles, activeId, WindowVisible);   // shown/refresh requests are already registered
        var quotaInputs = new QuotaInputs(calibration, _officialQuota.Current(activeId));

        var result = await Task.Run(() =>
        {
            var usageSnap = _engine.UsageTracker.ComputeSnapshot(profiles, quota: quotaInputs);
            var state = DashboardStateBuilder.Build(new DashboardInputs(
                Profiles: profiles,
                RunningPids: runningMap,
                Usage: usageSnap,
                IsAuthenticated: _engine.IsAuthenticated,
                IsSharedChats: _engine.IsSharedChatsEnabled,
                GetTierOverride: _engine.UsageTracker.GetTierOverride,
                LogoDataUri: _logoDataUri,
                IsBusy: isBusy,
                BusyProfileId: busyId,
                HideDefaultProfile: _engine.Config.HideDefaultProfile,
                Status: status,
                Preferences: prefs,
                ReadQuotaWithAgy: readQuotaWithAgy,
                GetOfficialLink: _officialQuota.StateOf));
            return (state, samples: usageSnap.CalibrationSamples);
        });

        // limits measured from a new official reading become the tier's calibrated limits (saved in the config)
        _engine.ApplyQuotaCalibration(result.samples);

        _trayService?.SetPrivacy(prefs.PrivacyMode);
        _trayService?.UpdateMenu(profiles, runningMap);

        // a newer footer line was written while this pass ran: posting this state would flash the older line back; the
        // writer of the newer line asked for a pass, and the coalescer runs one more (returned true)
        if (_footer.IsStale(footer)) return true;
        var envelope = JsonSerializer.Serialize(new { type = "state", payload = result.state }, CamelCaseJson);
        WebView.CoreWebView2.PostWebMessageAsJson(envelope);
        return !Equals(prefs, CurrentPreferences());
    }

    private async Task ExecuteSwitchToProfileAsync(string profileId)
    {
        if (_isBusySwitching)
            return;

        var profile = _engine.Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile == null)
            return;

        bool wasAuth = _engine.IsAuthenticated(profile);
        _isBusySwitching = true;
        _busyProfileId = profile.Id;
        try
        {
            SetStatus(StatusMessage.Switching(profile.DisplayName));
            await RefreshDashboardAsync();

            await Task.Run(async () => await _engine.SwitchToProfileAsync(profileId));
            _engine.UsageTracker.RecordActiveHeartbeat(new[] { profile.Id });
            _engine.UsageTracker.SaveLedger();
            await Task.Delay(450);

            SetStatus(wasAuth
                ? StatusMessage.Active(profile.DisplayName)
                : StatusMessage.OpenedForSignIn(profile.DisplayName));
        }
        catch (Exception ex)
        {
            SetStatus(StatusMessage.SwitchError(ex.Message));
        }
        finally
        {
            _isBusySwitching = false;
            _busyProfileId = null;
            await RefreshDashboardAsync();
        }
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                _trayService = new TrayIconService(
                    streamInfo.Stream,
                    onShowWindow: RestoreFromTray,
                    onSwitchToProfile: id => Dispatcher.InvokeAsync(async () => await ExecuteSwitchToProfileAsync(id)).Task.Unwrap(),
                    onExitApp: () => Dispatcher.Invoke(ExitApplication));
                _trayService.SetStrings(Strings);
                _trayService.SetPrivacy(PrivacyOn);
                _trayService.SetTheme(_isDarkTheme);
            }
        }
        catch { }
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ExitApplication()
    {
        _pollTimer.Stop();
        _engine.UsageTracker.SaveLedger();
        _trayService?.Dispose();
        _trayService = null;
        Application.Current.Shutdown();
    }
}
