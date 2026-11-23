using System.Diagnostics;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

public sealed class SharedWorkspaceLinker
{
    private static readonly string[] SharedGeminiFolders =
    {
        "antigravity",
        "config",
        "skills",
    };

    private readonly string _primaryUserHome;

    public SharedWorkspaceLinker(string? primaryUserHomeOverride = null)
    {
        _primaryUserHome = string.IsNullOrWhiteSpace(primaryUserHomeOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : primaryUserHomeOverride;
    }

    public bool IsSharedModeEnabled(AccountProfile profile)
    {
        if (profile.IsDefaultProfile)
            return true;

        if (string.IsNullOrWhiteSpace(profile.RootPath))
            return false;

        var antigravityDir = Path.Combine(profile.RootPath, ".gemini", "antigravity");
        return IsJunctionOrReparsePoint(antigravityDir);
    }

    public void EnableSharedMode(AccountProfile profile)
    {
        if (profile.IsDefaultProfile || string.IsNullOrWhiteSpace(profile.RootPath))
            return;

        var profileGemini = Path.Combine(profile.RootPath, ".gemini");
        var primaryGemini = Path.Combine(_primaryUserHome, ".gemini");
        Directory.CreateDirectory(profileGemini);
        Directory.CreateDirectory(primaryGemini);

        foreach (var folder in SharedGeminiFolders)
        {
            var targetDir = Path.Combine(primaryGemini, folder);
            var linkDir = Path.Combine(profileGemini, folder);
            Directory.CreateDirectory(targetDir);

            if (Directory.Exists(linkDir))
            {
                if (IsJunctionOrReparsePoint(linkDir))
                {
                    RemoveJunctionOnly(linkDir);
                }
                else
                {
                    if (string.Equals(folder, "antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        RescueStandaloneConversations(linkDir, targetDir);
                    }

                    // Move old standalone directory aside safely so nothing is lost
                    var backupDir = Path.Combine(profileGemini, $"_isolated_backup_{folder}_{DateTime.Now:yyyyMMddHHmmss}");
                    Directory.Move(linkDir, backupDir);
                }
            }

            CreateDirectoryJunction(linkDir, targetDir);
        }
    }

    public void DisableSharedMode(AccountProfile profile)
    {
        if (profile.IsDefaultProfile || string.IsNullOrWhiteSpace(profile.RootPath))
            return;

        var profileGemini = Path.Combine(profile.RootPath, ".gemini");
        if (!Directory.Exists(profileGemini))
            return;

        foreach (var folder in SharedGeminiFolders)
        {
            var linkDir = Path.Combine(profileGemini, folder);
            if (IsJunctionOrReparsePoint(linkDir))
            {
                RemoveJunctionOnly(linkDir);
                Directory.CreateDirectory(linkDir);
            }
        }
    }

    public void ResetProfileLogin(AccountProfile profile)
    {
        if (profile.IsDefaultProfile)
            throw new InvalidOperationException("Use Antigravity settings to sign out of the primary Windows profile.");

        var tokenPath = profile.GetOAuthMarkerPath();
        if (File.Exists(tokenPath))
            File.Delete(tokenPath);

        if (!string.IsNullOrWhiteSpace(profile.UserDataDir) && Directory.Exists(profile.UserDataDir))
        {
            DeleteDirectoryForce(profile.UserDataDir);
            Directory.CreateDirectory(profile.UserDataDir);
        }
    }

    public static void UnlinkAllJunctionsUnder(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return;

        if (IsJunctionOrReparsePoint(rootDir))
        {
            RemoveJunctionOnly(rootDir);
            return;
        }

        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(rootDir);
        }
        catch
        {
            return;
        }

        foreach (var subDir in subDirs)
        {
            if (IsJunctionOrReparsePoint(subDir))
            {
                RemoveJunctionOnly(subDir);
            }
            else
            {
                UnlinkAllJunctionsUnder(subDir);
            }
        }
    }

    public static void DeleteDirectoryForce(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return;

        UnlinkAllJunctionsUnder(rootDir);
        ClearReadOnlyAttributesRecursive(rootDir);

        Exception? lastEx = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (!Directory.Exists(rootDir))
                    return;

                Directory.Delete(rootDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                lastEx = ex;
                ClearReadOnlyAttributesRecursive(rootDir);
                Thread.Sleep(200);
            }
        }

        if (Directory.Exists(rootDir) && lastEx != null)
            throw lastEx;
    }

    private static void ClearReadOnlyAttributesRecursive(string rootDir)
    {
        if (!Directory.Exists(rootDir) || IsJunctionOrReparsePoint(rootDir))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                catch { }
            }

            foreach (var sub in Directory.EnumerateDirectories(rootDir))
            {
                if (!IsJunctionOrReparsePoint(sub))
                    ClearReadOnlyAttributesRecursive(sub);
            }

            var dirAttrs = File.GetAttributes(rootDir);
            if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(rootDir, dirAttrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    public static bool IsJunctionOrReparsePoint(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void RescueStandaloneConversations(string sourceAntigravityDir, string targetAntigravityDir)
    {
        var srcConv = Path.Combine(sourceAntigravityDir, "conversations");
        var dstConv = Path.Combine(targetAntigravityDir, "conversations");
        if (Directory.Exists(srcConv))
        {
            Directory.CreateDirectory(dstConv);
            foreach (var file in Directory.GetFiles(srcConv))
            {
                var destFile = Path.Combine(dstConv, Path.GetFileName(file));
                if (!File.Exists(destFile))
                {
                    File.Copy(file, destFile, overwrite: false);
                }
            }
        }

        var srcBrain = Path.Combine(sourceAntigravityDir, "brain");
        var dstBrain = Path.Combine(targetAntigravityDir, "brain");
        if (Directory.Exists(srcBrain))
        {
            Directory.CreateDirectory(dstBrain);
            foreach (var convFolder in Directory.GetDirectories(srcBrain))
            {
                var destFolder = Path.Combine(dstBrain, Path.GetFileName(convFolder));
                if (!Directory.Exists(destFolder))
                {
                    CopyDirectoryRecursive(convFolder, destFolder);
                }
            }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: false);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(targetDir, Path.GetFileName(sub)));
        }
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink.");

        proc.WaitForExit(5000);
        if (proc.ExitCode != 0 || !IsJunctionOrReparsePoint(linkPath))
        {
            var err = proc.StandardError.ReadToEnd();
            throw new IOException($"Failed to create shared directory link '{linkPath}': {err}");
        }
    }

    private static void RemoveJunctionOnly(string linkPath)
    {
        // Note: `rmdir` WITHOUT `/s` on an NTFS Junction removes ONLY the reparse point pointer
        // and NEVER touches any file inside the target directory.
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c rmdir \"{linkPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        proc?.WaitForExit(5000);
    }
}
