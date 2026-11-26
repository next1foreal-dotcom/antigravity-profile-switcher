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

    public bool IsAuthenticated(AccountProfile profile) => _discovery.IsProfileAuthenticated(profile);

    public bool IsSharedChatsEnabled(AccountProfile profile) => _linker.IsSharedModeEnabled(profile);

    public string? GetDetectedSkinWatcherPath()
    {
        if (!string.IsNullOrWhiteSpace(Config.SkinWatcherPath) && File.Exists(Config.SkinWatcherPath))
            return Config.SkinWatcherPath;

        var defaultWatcher = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy-claude-style",
            "agy-claude-style-watcher.exe");

        return File.Exists(defaultWatcher) ? defaultWatcher : null;
    }

    public bool IsSkinAvailable => !string.IsNullOrWhiteSpace(GetDetectedSkinWatcherPath());

    public bool IsSkinEnabled => IsSkinAvailable && (Config.EnableSkin ?? true);

    public void SetSkinEnabled(bool enabled)
    {
        Config.EnableSkin = enabled;
        _discovery.Save(_configFilePath, Config);
    }

    private string? GetActiveSkinWatcherPath() => IsSkinEnabled ? GetDetectedSkinWatcherPath() : null;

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

    public async Task ResetAndLaunchSignInAsync(string profileId, bool launchAlongside = true, CancellationToken ct = default)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        await StopProfileAsync(profile.Id, ct);
        _linker.ResetProfileLogin(profile);

        if (launchAlongside)
            LaunchOrFocusAlongside(profile.Id);
        else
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

    public AccountProfile PeekNextProfile()
    {
        var runningMap = GetRunningPidsByProfileId();
        var runningIds = new HashSet<string>(runningMap.Keys, StringComparer.OrdinalIgnoreCase);
        var cooldownIds = UsageTracker.GetActiveCooldownProfileIds();
        return ChooseNextProfile(Config.Profiles, runningIds, Config.LastActiveProfileId, cooldownIds);
    }

    public static AccountProfile ChooseNextProfile(
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlySet<string> runningProfileIds,
        string? lastActiveProfileId,
        IReadOnlySet<string>? cooldownProfileIds = null)
    {
        if (profiles.Count == 0)
            throw new InvalidOperationException("No profiles configured.");

        if (profiles.Count == 1)
            return profiles[0];

        int anchorIdx = -1;
        if (!string.IsNullOrWhiteSpace(lastActiveProfileId) && runningProfileIds.Contains(lastActiveProfileId))
        {
            anchorIdx = FindIndex(profiles, lastActiveProfileId);
        }

        if (anchorIdx < 0 && runningProfileIds.Count > 0)
        {
            for (int i = 0; i < profiles.Count; i++)
            {
                if (runningProfileIds.Contains(profiles[i].Id))
                {
                    anchorIdx = i;
                    break;
                }
            }
        }

        if (anchorIdx < 0 && !string.IsNullOrWhiteSpace(lastActiveProfileId))
        {
            anchorIdx = FindIndex(profiles, lastActiveProfileId);
        }

        if (anchorIdx < 0)
            anchorIdx = 0;

        // Prefer next account that is NOT on cooldown
        if (cooldownProfileIds != null && cooldownProfileIds.Count > 0)
        {
            for (int offset = 1; offset <= profiles.Count; offset++)
            {
                var candidate = profiles[(anchorIdx + offset) % profiles.Count];
                if (!cooldownProfileIds.Contains(candidate.Id))
                    return candidate;
            }
        }

        return profiles[(anchorIdx + 1) % profiles.Count];
    }

    public async Task<AccountProfile> SwitchToNextAsync(CancellationToken ct = default)
    {
        var next = PeekNextProfile();
        await SwitchToProfileAsync(next.Id, ct);
        return next;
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
            _processController.LaunchProfile(target, Config.AntigravityExePath, GetActiveSkinWatcherPath());
        }

        Config.LastActiveProfileId = target.Id;
        _discovery.Save(_configFilePath, Config);
    }

    public void LaunchOrFocusAlongside(string profileId)
    {
        var target = Config.Profiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Profile '{profileId}' not found.");

        var running = GetRunningPidsByProfileId();
        if (running.TryGetValue(target.Id, out var pids) && pids.Count > 0)
        {
            _processController.FocusInstance(pids[0]);
        }
        else
        {
            _processController.LaunchProfile(target, Config.AntigravityExePath, GetActiveSkinWatcherPath());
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

    private static int FindIndex(IReadOnlyList<AccountProfile> profiles, string id)
    {
        for (int i = 0; i < profiles.Count; i++)
        {
            if (string.Equals(profiles[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Profile" : cleaned;
    }
}
