using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public static partial class CommandLineParser
{
    private static readonly Regex QuotedUserDataRegex = new(
        @"--user-data-dir\s*=\s*""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnquotedUserDataRegex = new(
        @"--user-data-dir\s*=\s*([^\s""]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsChildProcess(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;

        return commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("--import=", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("sidecar_sdk", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("sidecars/", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("sidecars\\", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains(".cjs", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains(".mjs", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ExtractUserDataDir(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var mQuoted = QuotedUserDataRegex.Match(commandLine);
        if (mQuoted.Success)
            return NormalizePath(mQuoted.Groups[1].Value);

        var mUnquoted = UnquotedUserDataRegex.Match(commandLine);
        if (mUnquoted.Success)
            return NormalizePath(mUnquoted.Groups[1].Value);

        return null;
    }

    public static string MatchProfileId(string? commandLine, IEnumerable<AccountProfile> profiles)
    {
        var extracted = ExtractUserDataDir(commandLine);
        var profileList = profiles.ToList();

        if (string.IsNullOrWhiteSpace(extracted))
        {
            return profileList.FirstOrDefault(p => p.IsDefaultProfile)?.Id ?? "default";
        }

        var normalizedExtracted = NormalizePath(extracted);
        foreach (var profile in profileList.Where(p => !p.IsDefaultProfile))
        {
            if (string.Equals(NormalizePath(profile.UserDataDir), normalizedExtracted, StringComparison.OrdinalIgnoreCase))
            {
                return profile.Id;
            }
        }

        return $"untracked:{normalizedExtracted}";
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var trimmed = path.Trim().Trim('"');
        while (trimmed.Length > 3 && (trimmed.EndsWith('\\') || trimmed.EndsWith('/')))
        {
            trimmed = trimmed[..^1];
        }
        return trimmed.Replace('/', '\\');
    }
}
