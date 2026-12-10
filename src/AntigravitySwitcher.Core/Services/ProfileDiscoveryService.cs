using System.Text.Json;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public sealed class ProfileDiscoveryService
{
    public static readonly string[] AccentPalette =
    {
        "#38BDF8", // Sky Cyan
        "#10B981", // Emerald
        "#F59E0B", // Amber
        "#EC4899", // Rose
        "#8B5CF6", // Violet
        "#6366F1", // Indigo
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    public SwitcherConfig LoadOrInitialize(
        string configFilePath,
        string profilesRootDir,
        string defaultAntigravityExePath)
    {
        SwitcherConfig config;
        string? originalJson = null;
        if (File.Exists(configFilePath))
        {
            try
            {
                var json = File.ReadAllText(configFilePath);
                originalJson = json;
                config = JsonSerializer.Deserialize<SwitcherConfig>(json, JsonOpts) ?? new SwitcherConfig();
            }
            catch
            {
                config = new SwitcherConfig();
            }
        }
        else
        {
            config = new SwitcherConfig();
        }

        if (string.IsNullOrWhiteSpace(config.ProfilesRootDir))
            config.ProfilesRootDir = profilesRootDir;

        if (string.IsNullOrWhiteSpace(config.AntigravityExePath))
            config.AntigravityExePath = defaultAntigravityExePath;

        config.Language = UiPreferenceValues.NormalizeLanguage(config.Language);
        config.Theme = UiPreferenceValues.NormalizeTheme(config.Theme);

        // Ensure Default profile exists at index 0 unless explicitly hidden by user
        var existingDefault = config.Profiles.FirstOrDefault(p => p.IsDefaultProfile);
        if (existingDefault == null && !config.HideDefaultProfile)
        {
            config.Profiles.Insert(0, AccountProfile.CreateDefault());
        }

        var ignoredPaths = new HashSet<string>(
            config.IgnoredProfilePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(CommandLineParser.NormalizePath),
            StringComparer.OrdinalIgnoreCase);

        // Auto-discover existing directories inside profilesRootDir (e.g. C:\AntigravityProfiles\Acc2)
        if (Directory.Exists(config.ProfilesRootDir))
        {
            var subDirs = Directory.GetDirectories(config.ProfilesRootDir)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);

            foreach (var dir in subDirs)
            {
                var normDir = CommandLineParser.NormalizePath(dir);
                if (ignoredPaths.Contains(normDir))
                    continue;

                var alreadyTracked = config.Profiles.Any(p =>
                    !p.IsDefaultProfile &&
                    string.Equals(CommandLineParser.NormalizePath(p.RootPath), normDir, StringComparison.OrdinalIgnoreCase));

                if (!alreadyTracked)
                {
                    var folderName = Path.GetFileName(normDir);
                    var slug = Slugify(folderName, config.Profiles.Select(p => p.Id));
                    var accent = AccentPalette[(config.Profiles.Count - 1) % AccentPalette.Length];
                    config.Profiles.Add(AccountProfile.CreateIsolated(
                        id: slug,
                        displayName: folderName,
                        subtitle: $"Isolated Vault ({folderName})",
                        accentHex: accent,
                        rootPath: normDir));
                }
            }
        }

        // Write back only when something changed (normalized prefs, filled defaults, inserted default profile,
        // discovered folders, or no/unreadable file), so an untouched config keeps its mtime (AGS-5-CR1 N4).
        if (JsonSerializer.Serialize(config, JsonOpts) != originalJson)
            Save(configFilePath, config);
        return config;
    }

    public void Save(string configFilePath, SwitcherConfig config)
    {
        var dir = Path.GetDirectoryName(configFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(config, JsonOpts);
        File.WriteAllText(configFilePath, json);
    }

    public bool IsProfileAuthenticated(AccountProfile profile, string? defaultUserHomeOverride = null)
    {
        try
        {
            if (File.Exists(profile.GetOAuthMarkerPath(defaultUserHomeOverride)))
                return true;

            if (profile.IsDefaultProfile)
            {
                var home = defaultUserHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var installMarker = Path.Combine(home, ".gemini", "antigravity", "installation_id");
                return File.Exists(installMarker);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static string Slugify(string raw, IEnumerable<string> existingIds)
    {
        var existing = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var baseSlug = new string(chars).Trim('-');
        while (baseSlug.Contains("--", StringComparison.Ordinal))
            baseSlug = baseSlug.Replace("--", "-", StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(baseSlug) || string.Equals(baseSlug, "default", StringComparison.OrdinalIgnoreCase))
            baseSlug = "account";

        var candidate = baseSlug;
        var counter = 2;
        while (existing.Contains(candidate))
        {
            candidate = $"{baseSlug}-{counter++}";
        }
        return candidate;
    }
}
