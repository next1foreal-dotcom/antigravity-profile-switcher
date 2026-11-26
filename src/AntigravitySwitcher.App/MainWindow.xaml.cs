using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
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
    private readonly bool _isSelfScreenshotMode;
    private readonly TaskCompletionSource _uiReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TrayIconService? _trayService;
    private string _logoDataUri = string.Empty;
    private bool _isWebViewReady;
    private bool _isBusySwitching;
    private bool _isPolling;

    private string _switchTitle = "Switch account";
    private string _switchSubtitle = string.Empty;
    private string _footerText = "Shared chat history active";
    private string _footerColor = "#F5F5F7";

    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public MainWindow(bool isSelfScreenshotMode = false)
    {
        _isSelfScreenshotMode = isSelfScreenshotMode;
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

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2000),
        };
        _pollTimer.Tick += async (_, _) => await RefreshDashboardAsync();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        DwmInterop.ApplyWindows11DarkRoundedFrame(hwnd);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadLogoDataUri();
        if (!_isSelfScreenshotMode)
        {
            InitializeTrayIcon();
        }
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
        var cacheDir = _isSelfScreenshotMode
            ? Path.Combine(Path.GetTempPath(), "AgSwitcher_Wv2Preview_" + Environment.ProcessId)
            : Path.Combine(localAppData, "AntigravitySwitcher", "WebView2Cache");

        Directory.CreateDirectory(cacheDir);
        var env = await CoreWebView2Environment.CreateAsync(null, cacheDir);
        await WebView.EnsureCoreWebView2Async(env);

        WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        WebView.CoreWebView2.Settings.IsZoomControlEnabled = false;
        WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .First(n => n.EndsWith("Assets.ui.html", StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(resName)!;
        using var reader = new StreamReader(stream);
        var html = await reader.ReadToEndAsync();
        WebView.NavigateToString(html);
    }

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
                    _isWebViewReady = true;
                    await RefreshDashboardAsync();
                    _pollTimer.Start();
                    _uiReadyTcs.TrySetResult();
                    break;

                case "dragWindow":
                    var hwnd = new WindowInteropHelper(this).Handle;
                    DwmInterop.BeginNativeWindowDrag(hwnd);
                    break;

                case "minimize":
                    WindowState = WindowState.Minimized;
                    break;

                case "hideToTray":
                    Hide();
                    _trayService?.ShowBalloon("Antigravity Switcher", "Running in System Tray. Right-click anytime to switch accounts.");
                    break;

                case "close":
                    ExitApplication();
                    break;

                case "refresh":
                    _engine.ReloadProfilesFromDisk();
                    SetFooter("Refreshed accounts & live token telemetry ✓", "#38BDF8");
                    await RefreshDashboardAsync();
                    break;

                case "toggleSkin":
                    if (_engine.IsSkinAvailable)
                    {
                        bool nextSkinState = !_engine.IsSkinEnabled;
                        _engine.SetSkinEnabled(nextSkinState);
                        SetFooter(
                            nextSkinState
                                ? "AGY Claude Style skin enabled — newly launched windows will open with skin ✓"
                                : "Skin disabled — newly launched windows will open in vanilla mode",
                            nextSkinState ? "#32D74B" : "#94A3B8");
                        await RefreshDashboardAsync();
                    }
                    break;

                case "switchNext":
                    await ExecuteSwitchNextAsync();
                    break;

                case "switchProfile":
                    if (root.TryGetProperty("id", out var swId) && swId.GetString() is string targetId)
                        await ExecuteSwitchToProfileAsync(targetId);
                    break;

                case "alongsideProfile":
                    if (root.TryGetProperty("id", out var alId) && alId.GetString() is string alongId)
                        await ExecuteAlongsideAsync(alongId);
                    break;

                case "toggleCooldown":
                    if (root.TryGetProperty("id", out var cdId) && cdId.GetString() is string cooldownId)
                    {
                        _engine.UsageTracker.ToggleCooldown5h(cooldownId);
                        var isNowCd = _engine.UsageTracker.GetActiveCooldownProfileIds().Contains(cooldownId);
                        var pName = _engine.Config.Profiles.FirstOrDefault(p => p.Id == cooldownId)?.DisplayName ?? cooldownId;
                        SetFooter(
                            isNowCd
                                ? $"Marked '{pName}' as Quota Limit Hit (5h cooldown — auto-skipped during Switch)"
                                : $"Cleared cooldown for '{pName}' — back in active rotation ✓",
                            isNowCd ? "#F59E0B" : "#10B981");
                        await RefreshDashboardAsync();
                    }
                    break;

                case "stopProfile":
                    if (root.TryGetProperty("id", out var stId) && stId.GetString() is string stopId)
                    {
                        var pName = _engine.Config.Profiles.FirstOrDefault(p => p.Id == stopId)?.DisplayName ?? stopId;
                        SetFooter($"Closing {pName}...", "#F59E0B");
                        await RefreshDashboardAsync();
                        await Task.Run(async () => await _engine.StopProfileAsync(stopId));
                        SetFooter($"Closed {pName}.", "#94A3B8");
                        await RefreshDashboardAsync();
                    }
                    break;

                case "saveAccount":
                    await HandleSaveAccountAsync(root);
                    break;

                case "reloginProfile":
                    if (root.TryGetProperty("id", out var rlId) && rlId.GetString() is string relogId)
                    {
                        SetFooter("Resetting slot token & opening fresh Google Sign-In...", "#F59E0B");
                        await RefreshDashboardAsync();
                        await Task.Run(async () => await _engine.ResetAndLaunchSignInAsync(relogId, launchAlongside: true));
                        SetFooter("Opened fresh window — sign in with your new Google account in browser!", "#10B981");
                        await RefreshDashboardAsync();
                    }
                    break;

                case "deleteProfile":
                    if (root.TryGetProperty("id", out var delId) && delId.GetString() is string deleteId)
                    {
                        bool delDisk = root.TryGetProperty("deleteDisk", out var dd) && dd.GetBoolean();
                        var targetProfile = _engine.Config.Profiles.FirstOrDefault(p =>
                            string.Equals(p.Id, deleteId, StringComparison.OrdinalIgnoreCase));

                        SetFooter(delDisk ? "Stopping processes & deleting folder..." : "Removing account from list...", "#F59E0B");
                        await RefreshDashboardAsync();

                        await Task.Run(async () =>
                        {
                            if (targetProfile == null || !targetProfile.IsDefaultProfile)
                            {
                                await _engine.StopProfileAsync(deleteId);
                            }
                            _engine.RemoveProfile(deleteId, delDisk);
                        });

                        SetFooter(
                            targetProfile?.IsDefaultProfile == true
                                ? "Hid primary Windows profile from list (files kept)."
                                : (delDisk ? "Removed account and deleted local login folder." : "Removed account from list (shared chats remain safe)."),
                            "#94A3B8");
                        await RefreshDashboardAsync();
                    }
                    break;

                case "restoreDefault":
                    await Task.Run(() => _engine.RestoreDefaultProfile());
                    SetFooter("Restored primary Windows profile.", "#10B981");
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
            SetFooter($"Action error: {ex.Message}", "#FB7185");
            await RefreshDashboardAsync();
        }
    }

    private async Task HandleSaveAccountAsync(JsonElement root)
    {
        string? editingId = root.TryGetProperty("editingId", out var ed) && ed.ValueKind == JsonValueKind.String
            ? ed.GetString()
            : null;
        string name = root.GetProperty("name").GetString()?.Trim() ?? string.Empty;
        string subtitle = root.TryGetProperty("subtitle", out var sb) ? (sb.GetString()?.Trim() ?? string.Empty) : string.Empty;
        string tierOverride = root.TryGetProperty("tierOverride", out var tr) ? (tr.GetString()?.Trim() ?? string.Empty) : string.Empty;
        bool shareChats = !root.TryGetProperty("shareChats", out var sc) || sc.GetBoolean();
        string accentHex = root.TryGetProperty("accentHex", out var ac) ? (ac.GetString() ?? "#38BDF8") : "#38BDF8";
        bool openAndSignIn = root.TryGetProperty("openAndSignIn", out var os) && os.GetBoolean();

        if (string.IsNullOrWhiteSpace(editingId))
        {
            var created = await Task.Run(() => _engine.AddProfile(name, subtitle, accentHex, shareChats));
            _engine.UsageTracker.SetTierOverride(created.Id, tierOverride);
            if (openAndSignIn)
            {
                await Task.Run(() => _engine.LaunchOrFocusAlongside(created.Id));
                SetFooter($"Opened '{created.DisplayName}'! Click Sign In inside the new Antigravity window to connect Gmail.", "#F59E0B");
            }
            else
            {
                SetFooter($"Created account slot '{created.DisplayName}' ✓", "#10B981");
            }
        }
        else
        {
            _engine.UpdateProfile(editingId, name, subtitle, accentHex);
            _engine.UsageTracker.SetTierOverride(editingId, tierOverride);
            var existing = _engine.Config.Profiles.First(p => p.Id == editingId);
            if (!existing.IsDefaultProfile && _engine.IsSharedChatsEnabled(existing) != shareChats)
            {
                SetFooter($"Updating Shared Chats link for '{name}'...", "#38BDF8");
                await RefreshDashboardAsync();
                await Task.Run(async () => await _engine.SetSharedChatsAsync(editingId, shareChats));
            }
            SetFooter($"Saved settings for '{name}' ✓", "#38BDF8");
        }

        await RefreshDashboardAsync();
    }

    private async Task RefreshDashboardAsync()
    {
        if (!_isWebViewReady || _isPolling)
            return;

        _isPolling = true;
        try
        {
            var profiles = _engine.Config.Profiles.ToList();
            var payload = await Task.Run(() =>
            {
                var runningMap = _engine.GetRunningPidsByProfileId();
                var activeIds = runningMap.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).ToList();
                if (activeIds.Count > 0)
                {
                    _engine.UsageTracker.RecordActiveHeartbeat(activeIds);
                }

                var usageSnap = _engine.UsageTracker.ComputeSnapshot(profiles);
                var cooldownIds = _engine.UsageTracker.GetActiveCooldownProfileIds();
                var runningSet = new HashSet<string>(activeIds, StringComparer.OrdinalIgnoreCase);
                AccountProfile? nextProfile = profiles.Count > 0
                    ? SwitcherEngine.ChooseNextProfile(profiles, runningSet, _engine.Config.LastActiveProfileId, cooldownIds)
                    : null;

                int runningCount = profiles.Count(p => runningMap.TryGetValue(p.Id, out var pids) && pids.Count > 0);
                var activeNames = profiles
                    .Where(p => runningMap.TryGetValue(p.Id, out var pids) && pids.Count > 0)
                    .Select(p => p.DisplayName)
                    .ToList();

                var accountDtos = profiles.Select(p =>
                {
                    runningMap.TryGetValue(p.Id, out var pids);
                    bool isRunning = pids != null && pids.Count > 0;
                    bool isAuth = _engine.IsAuthenticated(p);
                    bool isShared = _engine.IsSharedChatsEnabled(p);
                    var metrics = usageSnap.ByProfileId[p.Id];

                    var baseSub = string.IsNullOrWhiteSpace(p.Subtitle)
                        ? (p.IsDefaultProfile ? "Default Windows Profile" : $"Vault: {Path.GetFileName(p.RootPath)}")
                        : p.Subtitle;

                    var subLine = isRunning
                        ? $"{baseSub}  •  PID {string.Join(", ", pids!)}"
                        : baseSub;

                    string resetLabel = FormatResetSpan(metrics.ResetIn);

                    return new
                    {
                        id = p.Id,
                        displayName = p.DisplayName,
                        rawSubtitle = p.Subtitle,
                        subtitleLine = subLine,
                        initials = p.Initials,
                        accentHex = p.AccentHex,
                        rootPath = p.RootPath,
                        isDefaultProfile = p.IsDefaultProfile,
                        isRunning,
                        isSoleActive = isRunning && runningCount == 1,
                        isAuthenticated = isAuth,
                        isSharedChats = isShared,
                        tierBadge = metrics.TierBadge,
                        tierOverride = _engine.UsageTracker.GetTierOverride(p.Id) ?? string.Empty,
                        turns5h = metrics.Turns5h,
                        steps5h = metrics.Steps5h,
                        tokens5h = metrics.Tokens5h,
                        tokens24h = metrics.Tokens24h,
                        loadPercent5h = metrics.LoadPercent5h,
                        isOnCooldown = metrics.IsOnCooldown,
                        resetLabel,
                    };
                }).ToList();

                string swTitle = _isBusySwitching ? _switchTitle : "Switch to Next Ready Account";
                string nextName = nextProfile?.DisplayName ?? "none";
                string nextInitials = nextProfile?.Initials ?? "--";
                string swSub = _isBusySwitching
                    ? _switchSubtitle
                    : (nextProfile == null
                        ? "Add an account to start switching"
                        : (activeNames.Count > 0
                            ? $"Closes active session & continues chats in  →  {nextName}"
                            : $"Launches  →  {nextName}"));

                return new
                {
                    runningMap,
                    nextProfile,
                    dto = new
                    {
                        logoDataUri = _logoDataUri,
                        activeNames,
                        isBusy = _isBusySwitching,
                        hideDefaultProfile = _engine.Config.HideDefaultProfile,
                        skinAvailable = _engine.IsSkinAvailable,
                        skinEnabled = _engine.IsSkinEnabled,
                        nextAccountName = nextName,
                        switchTitle = swTitle,
                        switchSubtitle = swSub,
                        nextBadge = $"{nextInitials} →",
                        activeContextTokens = usageSnap.ActiveContextTokens,
                        contextBudgetPercent = usageSnap.ActiveContextBudgetPercent,
                        activeCacheHitPercent = usageSnap.ActiveCacheHitPercent,
                        totalTokens24h = usageSnap.TotalTokens24h,
                        totalTurns24h = usageSnap.TotalTurns24h,
                        footerText = _footerText,
                        footerColor = _footerColor,
                        accounts = accountDtos,
                    }
                };
            });

            _trayService?.UpdateMenu(profiles, payload.runningMap, payload.nextProfile?.DisplayName ?? "None");

            var envelope = JsonSerializer.Serialize(new { type = "state", payload = payload.dto }, CamelCaseJson);
            WebView.CoreWebView2.PostWebMessageAsJson(envelope);
        }
        finally
        {
            _isPolling = false;
        }
    }

    private async Task ExecuteSwitchNextAsync()
    {
        if (_isBusySwitching)
            return;

        _isBusySwitching = true;
        try
        {
            var nextPreview = await Task.Run(() => _engine.PeekNextProfile());
            _switchTitle = $"Switching to {nextPreview.DisplayName}...";
            _switchSubtitle = "Closing current Antigravity session safely...";
            SetFooter($"Closing current session & switching to {nextPreview.DisplayName}...", "#38BDF8");
            await RefreshDashboardAsync();

            var target = await Task.Run(async () => await _engine.SwitchToNextAsync());
            _engine.UsageTracker.RecordActiveHeartbeat(new[] { target.Id });
            _engine.UsageTracker.SaveLedger();
            await Task.Delay(450);

            SetFooter($"Active account switched to {target.DisplayName} ✓", "#10B981");
            _trayService?.ShowBalloon("Antigravity Switched", $"Now running: {target.DisplayName}");
        }
        catch (Exception ex)
        {
            SetFooter($"Switch failed: {ex.Message}", "#FB7185");
        }
        finally
        {
            _isBusySwitching = false;
            await RefreshDashboardAsync();
        }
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
        try
        {
            _switchTitle = $"Switching to {profile.DisplayName}...";
            _switchSubtitle = "Closing other sessions & launching selected account...";
            SetFooter($"Switching to {profile.DisplayName}...", "#38BDF8");
            await RefreshDashboardAsync();

            await Task.Run(async () => await _engine.SwitchToProfileAsync(profileId));
            _engine.UsageTracker.RecordActiveHeartbeat(new[] { profile.Id });
            _engine.UsageTracker.SaveLedger();
            await Task.Delay(450);

            SetFooter(
                wasAuth
                    ? $"Active account: {profile.DisplayName} ✓"
                    : $"Opened '{profile.DisplayName}' — click Sign In inside Antigravity to connect your Gmail!",
                wasAuth ? "#10B981" : "#F59E0B");
        }
        catch (Exception ex)
        {
            SetFooter($"Error: {ex.Message}", "#FB7185");
        }
        finally
        {
            _isBusySwitching = false;
            await RefreshDashboardAsync();
        }
    }

    private async Task ExecuteAlongsideAsync(string profileId)
    {
        var profile = _engine.Config.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null)
            return;

        bool wasAuth = _engine.IsAuthenticated(profile);
        await Task.Run(() => _engine.LaunchOrFocusAlongside(profileId));
        _engine.UsageTracker.RecordActiveHeartbeat(new[] { profile.Id });
        _engine.UsageTracker.SaveLedger();

        SetFooter(
            wasAuth
                ? $"Opened / focused {profile.DisplayName} alongside active sessions ✓"
                : $"Opened '{profile.DisplayName}' alongside! Complete Google Sign-In in the new window.",
            wasAuth ? "#38BDF8" : "#F59E0B");
        await Task.Delay(400);
        await RefreshDashboardAsync();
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
                    onSwitchNext: () => Dispatcher.InvokeAsync(async () => await ExecuteSwitchNextAsync()).Task.Unwrap(),
                    onSwitchToProfile: id => Dispatcher.InvokeAsync(async () => await ExecuteSwitchToProfileAsync(id)).Task.Unwrap(),
                    onExitApp: () => Dispatcher.Invoke(ExitApplication));
            }
        }
        catch { }
    }

    public async Task CaptureWebViewScreenshotAsync(string outputPath, bool openAddModal)
    {
        await _uiReadyTcs.Task;
        await Task.Delay(650);

        if (openAddModal)
        {
            WebView.CoreWebView2.PostWebMessageAsJson("{\"type\":\"openAddModal\"}");
            await Task.Delay(400);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using var fs = File.Create(outputPath);
        await WebView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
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

    public void CloseForSelfTest() => ExitApplication();

    private void ExitApplication()
    {
        _pollTimer.Stop();
        _engine.UsageTracker.SaveLedger();
        _trayService?.Dispose();
        _trayService = null;
        Application.Current.Shutdown();
    }

    private void SetFooter(string text, string hexColor)
    {
        _footerText = text;
        _footerColor = hexColor;
    }

    private static string FormatResetSpan(TimeSpan? span)
    {
        if (!span.HasValue || span.Value <= TimeSpan.Zero)
            return string.Empty;

        var s = span.Value;
        if (s.TotalHours >= 1)
            return $"{(int)s.TotalHours}h {s.Minutes}m";
        return $"{Math.Max(1, s.Minutes)}m";
    }
}
