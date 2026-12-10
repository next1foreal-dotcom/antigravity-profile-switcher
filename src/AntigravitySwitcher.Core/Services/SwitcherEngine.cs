using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public sealed class SwitcherEngine
{
    private readonly string _configFilePath;
    private readonly ProfileDiscoveryService _discovery;
    private readonly IProcessController _processController;
    private readonly SharedWorkspaceLinker _linker;
    public AccountUsageTracker UsageTracker { get; }

    public SwitcherConfig Config { get; private set; }

    public SwitcherEngine(
        string configFilePath,
        string profilesRootDir,
        string defaultAntigravityExePath,
        IProcessController processController,
        SharedWorkspaceLinker? linker = null,
        AccountUsageTracker? usageTracker = null)
    {
        _configFilePath = configFilePath;
        _discovery = new ProfileDiscoveryService();
        _processController = processController;
        _linker = linker ?? new SharedWorkspaceLinker();
        var ledgerPath = Path.Combine(Path.GetDirectoryName(configFilePath) ?? Path.GetTempPath(), "usage-ledger.json");
        UsageTracker = usageTracker ?? new AccountUsageTracker(ledgerPath);
        Config = _discovery.LoadOrInitialize(configFilePath, profilesRootDir, defaultAntigravityExePath);
    }

    public void ReloadProfilesFromDisk()
    {
        Config = _discovery.LoadOrInitialize(_configFilePath, Config.ProfilesRootDir, Config.AntigravityExePath);
    }

    /// <summary>Persists the UI language / theme choice; unknown values fall back to "system".</summary>
    /// <summary>Stores the UI language/theme choice. Returns false (and does not touch the file) when nothing changed.</summary>
    public bool SetUiPreferences(string? language, string? theme)
    {
        var lang = UiPreferenceValues.NormalizeLanguage(language);
        var look = UiPreferenceValues.NormalizeTheme(theme);
        if (lang == Config.Language && look == Config.Theme)
            return false;

        Config.Language = lang;
        Config.Theme = look;
        _discovery.Save(_configFilePath, Config);
        return true;
    }

    /// <summary>Stores the privacy-mode switch. Returns false (and does not touch the file) when nothing changed.</summary>
    public bool SetPrivacyMode(bool enabled)
    {
        if (Config.PrivacyMode == enabled)
            return false;

        Config.PrivacyMode = enabled;
        _discovery.Save(_configFilePath, Config);
        return true;
    }

    public bool IsAuthenticated(AccountProfile profile) => _discovery.IsProfileAuthenticated(profile);

    public bool IsSharedChatsEnabled(AccountProfile profile) => _linker.IsSharedModeEnabled(profile);

    public async Task SetSharedChatsAsync(string profileId, bool enabled, CancellationToken ct = default)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        if (profile.IsDefaultProfile)
            return;

        // Ensure profile processes & sidecars are stopped before modifying directory junctions
        await StopProfileAsync(profile.Id, ct);

        if (enabled)
            _linker.EnableSharedMode(profile);
        else
            _linker.DisableSharedMode(profile);
    }

    public async Task ResetAndLaunchSignInAsync(string profileId, CancellationToken ct = default)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        await StopProfileAsync(profile.Id, ct);
        _linker.ResetProfileLogin(profile);

        await SwitchToProfileAsync(profile.Id, ct);
    }

    public IReadOnlyDictionary<string, List<int>> GetRunningPidsByProfileId()
    {
        var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var instances = _processController.GetRunningMainInstances();
        foreach (var inst in instances)
        {
            var pid = inst.ProcessId;
            var profileId = CommandLineParser.MatchProfileId(inst.CommandLine, Config.Profiles);
            if (!map.TryGetValue(profileId, out var list))
            {
                list = new List<int>();
                map[profileId] = list;
            }
            list.Add(pid);
        }
        return map;
    }

    public async Task SwitchToProfileAsync(string targetProfileId, CancellationToken ct = default)
    {
        var target = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, targetProfileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{targetProfileId}' not found.");

        var instances = _processController.GetRunningMainInstances();
        var toClose = new List<int>();
        var targetAlreadyRunningPids = new List<int>();

        foreach (var inst in instances)
        {
            var ownerId = CommandLineParser.MatchProfileId(inst.CommandLine, Config.Profiles);
            if (string.Equals(ownerId, target.Id, StringComparison.OrdinalIgnoreCase))
                targetAlreadyRunningPids.Add(inst.ProcessId);
            else
                toClose.Add(inst.ProcessId);
        }

        // Close all other running Antigravity instances first
        foreach (var pid in toClose)
        {
            await _processController.CloseInstanceAsync(pid, ct);
        }

        foreach (var other in Config.Profiles.Where(p => !p.IsDefaultProfile && !string.Equals(p.Id, target.Id, StringComparison.OrdinalIgnoreCase)))
        {
            await _processController.CloseOrphanSidecarsForProfileAsync(other, ct);
        }

        if (targetAlreadyRunningPids.Count > 0)
        {
            _processController.FocusInstance(targetAlreadyRunningPids[0]);
        }
        else
        {
            _processController.LaunchProfile(target, Config.AntigravityExePath);
        }

        Config.LastActiveProfileId = target.Id;
        _discovery.Save(_configFilePath, Config);
    }

    public async Task StopProfileAsync(string profileId, CancellationToken ct = default)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

        var running = GetRunningPidsByProfileId();
        if (running.TryGetValue(profileId, out var pids))
        {
            foreach (var pid in pids)
            {
                await _processController.CloseInstanceAsync(pid, ct);
            }
        }

        if (profile != null && !profile.IsDefaultProfile)
        {
            await _processController.CloseOrphanSidecarsForProfileAsync(profile, ct);
        }
    }

    public AccountProfile AddProfile(string displayName, string subtitle, string accentHex, bool shareChatsAndSkills = true)
    {
        var cleanName = displayName.Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
            throw new ArgumentException("Account name is required.");
        // The name becomes the id and the vault folder; a privacy-mode mask must never be stored as one.
        if (PrivacyMask.IsMaskLike(cleanName))
            throw new MaskedNameException();

        var id = ProfileDiscoveryService.Slugify(cleanName, Config.Profiles.Select(p => p.Id));
        var safeFolder = SanitizeFolderName(cleanName);
        var rootPath = Path.Combine(Config.ProfilesRootDir, safeFolder);
        int suffix = 2;
        while (Directory.Exists(rootPath) || Config.Profiles.Any(p =>
                   string.Equals(CommandLineParser.NormalizePath(p.RootPath), CommandLineParser.NormalizePath(rootPath), StringComparison.OrdinalIgnoreCase)))
        {
            rootPath = Path.Combine(Config.ProfilesRootDir, $"{safeFolder}_{suffix++}");
        }

        var spec = LaunchSpecBuilder.Build(
            AccountProfile.CreateIsolated(id, cleanName, subtitle.Trim(), accentHex, rootPath),
            Config.AntigravityExePath);

        foreach (var dir in spec.DirectoriesToEnsure)
        {
            Directory.CreateDirectory(dir);
        }

        var profile = AccountProfile.CreateIsolated(
            id,
            cleanName,
            string.IsNullOrWhiteSpace(subtitle) ? $"Isolated Login • {Path.GetFileName(rootPath)}" : subtitle.Trim(),
            string.IsNullOrWhiteSpace(accentHex) ? "#38BDF8" : accentHex,
            rootPath);

        if (shareChatsAndSkills)
        {
            _linker.EnableSharedMode(profile);
        }

        Config.Profiles.Add(profile);
        var normNewPath = CommandLineParser.NormalizePath(rootPath);
        Config.IgnoredProfilePaths.RemoveAll(x =>
            string.Equals(CommandLineParser.NormalizePath(x), normNewPath, StringComparison.OrdinalIgnoreCase));
        _discovery.Save(_configFilePath, Config);
        return profile;
    }

    public AccountProfile RestoreDefaultProfile()
    {
        Config.HideDefaultProfile = false;
        var existing = Config.Profiles.FirstOrDefault(p => p.IsDefaultProfile);
        if (existing == null)
        {
            existing = AccountProfile.CreateDefault();
            Config.Profiles.Insert(0, existing);
        }

        _discovery.Save(_configFilePath, Config);
        return existing;
    }

    public void UpdateProfile(string profileId, string displayName, string subtitle, string accentHex)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        if (!string.IsNullOrWhiteSpace(displayName))
            profile.DisplayName = displayName.Trim();

        profile.Subtitle = subtitle?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(accentHex))
            profile.AccentHex = accentHex;

        _discovery.Save(_configFilePath, Config);
    }

    /// <summary>Stores the "Read quota with official agy" switch. Returns false (file untouched) when nothing changed.</summary>
    public bool SetReadQuotaWithAgy(bool enabled)
    {
        if (Config.ReadQuotaWithAgy == enabled)
            return false;
        Config.ReadQuotaWithAgy = enabled;
        _discovery.Save(_configFilePath, Config);
        return true;
    }

    /// <summary>
    /// Folds limits measured from an official reading into the stored moving averages (see QuotaCalibration.Update)
    /// and saves once, after the loop, only if a stored value changed. Returns whether anything changed.
    /// </summary>
    public bool ApplyQuotaCalibration(IReadOnlyList<CalibrationSample>? samples)
    {
        if (samples == null || samples.Count == 0)
            return false;
        Config.QuotaCalibration ??= new Dictionary<string, double>(StringComparer.Ordinal);
        bool changed = false;
        foreach (var s in samples)
        {
            if (!double.IsFinite(s.Limit) || s.Limit <= 0)
                continue;
            double? prev = Config.QuotaCalibration.TryGetValue(s.Key, out var v) ? v : null;
            var next = Math.Round(QuotaCalibration.Update(prev, s.Limit));
            if (prev == next)
                continue;
            Config.QuotaCalibration[s.Key] = next;
            changed = true;
        }
        if (changed)
            _discovery.Save(_configFilePath, Config);
        return changed;
    }

    public void RemoveProfile(string profileId, bool deleteDiskDirectory = false)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        if (profile.IsDefaultProfile)
        {
            // Never delete C:\Users\<user> from disk; simply hide the primary profile slot from the switcher.
            Config.HideDefaultProfile = true;
            Config.Profiles.Remove(profile);
            if (string.Equals(Config.LastActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
                Config.LastActiveProfileId = Config.Profiles.FirstOrDefault()?.Id;

            _discovery.Save(_configFilePath, Config);
            return;
        }

        var normRoot = string.IsNullOrWhiteSpace(profile.RootPath)
            ? string.Empty
            : CommandLineParser.NormalizePath(profile.RootPath);

        if (deleteDiskDirectory && !string.IsNullOrWhiteSpace(normRoot))
        {
            if (Directory.Exists(normRoot))
            {
                SharedWorkspaceLinker.DeleteDirectoryForce(normRoot);
            }

            Config.IgnoredProfilePaths.RemoveAll(x =>
                string.Equals(CommandLineParser.NormalizePath(x), normRoot, StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(normRoot))
        {
            if (!Config.IgnoredProfilePaths.Any(x =>
                    string.Equals(CommandLineParser.NormalizePath(x), normRoot, StringComparison.OrdinalIgnoreCase)))
            {
                Config.IgnoredProfilePaths.Add(normRoot);
            }
        }

        Config.Profiles.Remove(profile);
        if (string.Equals(Config.LastActiveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
            Config.LastActiveProfileId = Config.Profiles.FirstOrDefault()?.Id;

        _discovery.Save(_configFilePath, Config);
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Profile" : cleaned;
    }
}
