using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using AntigravitySwitcher.App.Interop;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;

namespace AntigravitySwitcher.App.Services;

public sealed class WindowsProcessController : IProcessController
{
    private readonly ConcurrentDictionary<string, int> _skinWatcherPids = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<RunningInstanceInfo> GetRunningMainInstances()
    {
        var results = new List<RunningInstanceInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'Antigravity.exe'");
            using var collection = searcher.Get();

            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    if (item["ProcessId"] is null)
                        continue;

                    int pid = Convert.ToInt32(item["ProcessId"]);
                    string cmd = item["CommandLine"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(cmd) && !CommandLineParser.IsChildProcess(cmd))
                    {
                        var userDataDir = CommandLineParser.ExtractUserDataDir(cmd);
                        results.Add(new RunningInstanceInfo(pid, userDataDir, cmd));
                    }
                }
            }
        }
        catch
        {
            // Ignore transient WMI errors
        }

        return results;
    }

    public async Task CloseInstanceAsync(int rootProcessId, CancellationToken ct = default)
    {
        try
        {
            var windows = DwmInterop.FindTopLevelWindowsForProcess(rootProcessId);
            foreach (var hwnd in windows)
            {
                DwmInterop.PostMessage(hwnd, DwmInterop.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

            using var proc = Process.GetProcessById(rootProcessId);
            if (windows.Count == 0)
            {
                try { proc.CloseMainWindow(); } catch { }
            }

            // Give Electron up to 1.8 seconds to flush Local Storage cleanly
            for (int i = 0; i < 18; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                    break;
                await Task.Delay(100, ct);
            }
        }
        catch (ArgumentException)
        {
            // Already exited
        }
        catch (InvalidOperationException)
        {
            // Already exited
        }

        // Ensure entire root process tree (including child language_server.exe) is terminated
        await Task.Run(() =>
        {
            try
            {
                using var kill = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = $"/PID {rootProcessId} /T /F",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                kill?.WaitForExit(3000);
            }
            catch
            {
            }
        }, ct);
    }

    public async Task CloseOrphanSidecarsForProfileAsync(AccountProfile profile, CancellationToken ct = default)
    {
        StopTrackedSkinWatcher(profile.Id);

        if (profile.IsDefaultProfile || string.IsNullOrWhiteSpace(profile.RootPath))
            return;

        var normBackslash = CommandLineParser.NormalizePath(profile.RootPath);
        var normSlash = normBackslash.Replace('\\', '/');
        var escapedSlash = normSlash.Replace(" ", "%20", StringComparison.Ordinal);
        string? fileUri = null;
        try { fileUri = new Uri(normBackslash).AbsoluteUri; } catch { }

        int selfPid = Environment.ProcessId;

        await Task.Run(() =>
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'Antigravity.exe' OR Name = 'cmd.exe' OR Name = 'node.exe' OR Name = 'chrome_crashpad_handler.exe' OR Name LIKE 'language_server%'");
                using var collection = searcher.Get();

                foreach (ManagementBaseObject item in collection)
                {
                    using (item)
                    {
                        if (item["ProcessId"] is null)
                            continue;

                        int pid = Convert.ToInt32(item["ProcessId"]);
                        if (pid == selfPid)
                            continue;

                        string cmd = item["CommandLine"]?.ToString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(cmd))
                            continue;

                        bool matches =
                            cmd.Contains(normBackslash, StringComparison.OrdinalIgnoreCase) ||
                            cmd.Contains(normSlash, StringComparison.OrdinalIgnoreCase) ||
                            cmd.Contains(escapedSlash, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(fileUri) && cmd.Contains(fileUri, StringComparison.OrdinalIgnoreCase));

                        if (matches)
                        {
                            try
                            {
                                using var kill = Process.Start(new ProcessStartInfo
                                {
                                    FileName = "taskkill.exe",
                                    Arguments = $"/PID {pid} /T /F",
                                    CreateNoWindow = true,
                                    UseShellExecute = false,
                                    RedirectStandardOutput = true,
                                    RedirectStandardError = true,
                                });
                                kill?.WaitForExit(2000);
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }, ct);
    }

    public void LaunchProfile(AccountProfile profile, string antigravityExePath)
        => LaunchProfile(profile, antigravityExePath, skinWatcherExePath: null);

    public void LaunchProfile(AccountProfile profile, string antigravityExePath, string? skinWatcherExePath)
    {
        if (!File.Exists(antigravityExePath))
            throw new FileNotFoundException($"Antigravity executable not found at: {antigravityExePath}");

        bool useSkin = !string.IsNullOrWhiteSpace(skinWatcherExePath) && File.Exists(skinWatcherExePath);
        var spec = LaunchSpecBuilder.Build(profile, antigravityExePath, enableRemoteDebugging: useSkin);
        foreach (var dir in spec.DirectoriesToEnsure)
        {
            Directory.CreateDirectory(dir);
        }

        string? devToolsPortFile = null;
        if (useSkin)
        {
            StopTrackedSkinWatcher(profile.Id);
            devToolsPortFile = GetDevToolsActivePortPath(profile);
            try
            {
                if (File.Exists(devToolsPortFile))
                    File.Delete(devToolsPortFile);
            }
            catch
            {
                // Ignore if locked by another process
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = spec.ExePath,
            Arguments = spec.Arguments,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(spec.ExePath) ?? Environment.CurrentDirectory,
        };

        if (spec.ClearSshConnection)
        {
            psi.Environment.Remove("SSH_CONNECTION");
        }

        foreach (var kvp in spec.EnvironmentOverrides)
        {
            psi.Environment[kvp.Key] = kvp.Value;
        }

        Process.Start(psi);

        if (useSkin && !string.IsNullOrWhiteSpace(devToolsPortFile))
        {
            var watcherPath = skinWatcherExePath!;
            var profileId = profile.Id;
            var portFile = devToolsPortFile;
            _ = Task.Run(() => AttachSkinWatcherAsync(profileId, watcherPath, portFile));
        }
    }

    private static string GetDevToolsActivePortPath(AccountProfile profile)
    {
        if (profile.IsDefaultProfile || string.IsNullOrWhiteSpace(profile.UserDataDir))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Antigravity",
                "DevToolsActivePort");
        }

        return Path.Combine(profile.UserDataDir, "DevToolsActivePort");
    }

    private async Task AttachSkinWatcherAsync(string profileId, string watcherExePath, string devToolsPortFile)
    {
        try
        {
            int? port = null;
            for (int i = 0; i < 60; i++)
            {
                if (File.Exists(devToolsPortFile))
                {
                    try
                    {
                        var firstLine = File.ReadLines(devToolsPortFile).FirstOrDefault()?.Trim();
                        if (int.TryParse(firstLine, out int parsedPort) && parsedPort > 0)
                        {
                            port = parsedPort;
                            break;
                        }
                    }
                    catch
                    {
                        // File may still be written by Electron
                    }
                }
                await Task.Delay(250);
            }

            if (!port.HasValue)
                return;

            var sourceSkinDir = Path.GetDirectoryName(watcherExePath) ?? Environment.CurrentDirectory;
            var profileSkinDir = PreparePerProfileSkinDir(profileId, sourceSkinDir);
            var watcherPsi = new ProcessStartInfo
            {
                FileName = watcherExePath,
                Arguments = $"--watch --exit-on-host-close --dir \"{profileSkinDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = profileSkinDir,
            };
            watcherPsi.Environment["AG_CDP_PORT"] = port.Value.ToString();

            var watcherProc = Process.Start(watcherPsi);
            if (watcherProc != null)
            {
                _skinWatcherPids[profileId] = watcherProc.Id;
            }
        }
        catch
        {
            // Skin attachment is best-effort and must never crash profile launch
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static string PreparePerProfileSkinDir(string profileId, string sourceSkinDir)
    {
        var safeId = new string(profileId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(safeId))
            safeId = "profile";

        var runtimeDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravitySwitcher",
            "SkinRuntime",
            safeId);

        Directory.CreateDirectory(runtimeDir);

        // Clean stale lock/log files so this profile's watcher starts cleanly with its own mutex
        foreach (var runtimeFile in new[] { ".watch.pid", "watch.log" })
        {
            try
            {
                var p = Path.Combine(runtimeDir, runtimeFile);
                if (File.Exists(p))
                    File.Delete(p);
            }
            catch { }
        }

        // Hardlink (or copy fallback) all plugin assets + config.json so each profile has an isolated
        // watcher mutex & .watch.pid while staying live-synced with the user's style.css & config.json.
        foreach (var srcFile in Directory.GetFiles(sourceSkinDir))
        {
            var ext = Path.GetExtension(srcFile);
            if (!ext.Equals(".js", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".css", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dstFile = Path.Combine(runtimeDir, Path.GetFileName(srcFile));
            try
            {
                if (File.Exists(dstFile))
                    File.Delete(dstFile);

                if (!CreateHardLink(dstFile, srcFile, IntPtr.Zero))
                {
                    File.Copy(srcFile, dstFile, overwrite: true);
                }
            }
            catch
            {
                try { File.Copy(srcFile, dstFile, overwrite: true); } catch { }
            }
        }

        return runtimeDir;
    }

    private void StopTrackedSkinWatcher(string profileId)
    {
        if (_skinWatcherPids.TryRemove(profileId, out int pid))
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }

    public bool FocusInstance(int rootProcessId)
    {
        try
        {
            var windows = DwmInterop.FindTopLevelWindowsForProcess(rootProcessId);
            if (windows.Count > 0)
            {
                var hwnd = windows[0];
                if (DwmInterop.IsIconic(hwnd))
                    DwmInterop.ShowWindow(hwnd, DwmInterop.SW_RESTORE);
                return DwmInterop.SetForegroundWindow(hwnd);
            }

            using var proc = Process.GetProcessById(rootProcessId);
            if (proc.MainWindowHandle != IntPtr.Zero)
            {
                if (DwmInterop.IsIconic(proc.MainWindowHandle))
                    DwmInterop.ShowWindow(proc.MainWindowHandle, DwmInterop.SW_RESTORE);
                return DwmInterop.SetForegroundWindow(proc.MainWindowHandle);
            }
        }
        catch
        {
        }
        return false;
    }
}
