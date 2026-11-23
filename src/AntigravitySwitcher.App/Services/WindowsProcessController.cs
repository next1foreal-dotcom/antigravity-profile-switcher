using System.Diagnostics;
using System.IO;
using System.Management;
using AntigravitySwitcher.App.Interop;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;

namespace AntigravitySwitcher.App.Services;

public sealed class WindowsProcessController : IProcessController
{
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
    {
        if (!File.Exists(antigravityExePath))
            throw new FileNotFoundException($"Antigravity executable not found at: {antigravityExePath}");

        var spec = LaunchSpecBuilder.Build(profile, antigravityExePath);
        foreach (var dir in spec.DirectoriesToEnsure)
        {
            Directory.CreateDirectory(dir);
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
