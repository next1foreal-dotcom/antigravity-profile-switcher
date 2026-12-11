using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AntigravitySwitcher.Core.Services;

// The ONLY place in the app that starts the official agy CLI, and the only process the usage code may start.
// Three fixed argument sets, nothing else: no string-argument API exists, so no caller can pass other arguments.
//   login --status, usage --json : hidden, output captured, 30 s timeout (AgyProcessRunner.RunAsync)
//   login --no-browser           : visible console, nothing captured, never typed into (AgyProcessRunner.RunConnectConsoleAsync),
//                                  reached only from the user's "Connect official quota" click (OfficialQuotaReader.Connect).
// Every start runs agy inside one account's profile folder: HOME and USERPROFILE = that folder, file sign-in forced,
// auto-update off. The global sign-in is never used.
// Guarded by UiContractTests.UsageComesFromLocalLogsOnly_... and UiContractTests.AgyIsOnlyEverStartedWith...
// (every string literal in this file is on an allowlist there).

/// <summary>The two hidden agy commands the app may run. The sign-in has its own entry point (see <see cref="AgyCommands.ConnectArguments"/>).</summary>
public enum AgyCommand { LoginStatus, UsageJson }

public static class AgyCommands
{
    /// <summary>Minimum agy version with <c>usage --json</c>.</summary>
    public static readonly Version MinimumVersion = new(1, 5, 22);

    /// <summary>Hard timeout for one hidden launch. The visible sign-in has none: the user closes it.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public const string AutoUpdateEnvName = "AGY_CLI_DISABLE_AUTO_UPDATE";
    public const string AutoUpdateEnvValue = "true";
    /// <summary>Makes agy keep its sign-in in a file under HOME instead of the global Windows sign-in.</summary>
    public const string FileSignInEnvName = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";
    public const string FileSignInEnvValue = "true";
    public const string HomeEnvName = "HOME";
    public const string UserProfileEnvName = "USERPROFILE";
    public const string ExeName = "agy.exe";

    /// <summary>Fixed argument sets of the hidden commands. Anything that is not one of the two enum values is refused.</summary>
    public static IReadOnlyList<string> Arguments(AgyCommand command) => command switch
    {
        AgyCommand.LoginStatus => new[] { "login", "--status" },
        AgyCommand.UsageJson => new[] { "usage", "--json" },
        _ => throw new ArgumentOutOfRangeException(nameof(command), "agy may only run login --status or usage --json hidden."),
    };

    /// <summary>The third and last argument set: the sign-in, only in a visible console the user started with a click.</summary>
    public static IReadOnlyList<string> ConnectArguments() => new[] { "login", "--no-browser" };
}

/// <summary>Exit code and captured output of one hidden agy launch; TimedOut means it was killed after 30 s.</summary>
public sealed record AgyRunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Seam for tests: they pass a fake, so no test ever starts the real agy.</summary>
public interface IAgyRunner
{
    /// <summary>One hidden command, run inside <paramref name="profileHome"/>.</summary>
    Task<AgyRunResult> RunAsync(string agyExePath, AgyCommand command, string profileHome, CancellationToken ct = default);

    /// <summary>
    /// The visible <c>login --no-browser</c> console for <paramref name="profileHome"/>. The returned task completes when the
    /// console exits (the user closes it); its output is never read and nothing is typed into it. No timeout, no kill.
    /// The console is started before this returns: a start that fails throws here, not later in the task.
    /// </summary>
    Task RunConnectConsoleAsync(string agyExePath, string profileHome);
}

public sealed class AgyProcessRunner : IAgyRunner
{
    private readonly TimeSpan _timeout;

    public AgyProcessRunner(TimeSpan? timeout = null) => _timeout = timeout ?? AgyCommands.Timeout;

    /// <summary>
    /// The start info for one hidden launch: an absolute path to a file named agy.exe, one of the two fixed argument sets,
    /// the profile environment, no window, no shell, output captured. Throws for anything else (nothing is started).
    /// </summary>
    public static ProcessStartInfo BuildStartInfo(string agyExePath, AgyCommand command, string profileHome) =>
        Create(agyExePath, AgyCommands.Arguments(command), profileHome, visible: false);   // Arguments throws for an unknown command

    /// <summary>
    /// The start info for the sign-in: <c>login --no-browser</c> in its own visible console (no shell, no redirection), with
    /// the same profile environment. Only <see cref="RunConnectConsoleAsync"/> uses it.
    /// </summary>
    public static ProcessStartInfo BuildConnectStartInfo(string agyExePath, string profileHome) =>
        Create(agyExePath, AgyCommands.ConnectArguments(), profileHome, visible: true);

    private static ProcessStartInfo Create(string agyExePath, IReadOnlyList<string> args, string profileHome, bool visible)
    {
        if (string.IsNullOrWhiteSpace(agyExePath) || !Path.IsPathFullyQualified(agyExePath)
            || !string.Equals(Path.GetFileName(agyExePath), AgyCommands.ExeName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("agy must be started by its absolute path to agy.exe.", nameof(agyExePath));
        if (string.IsNullOrWhiteSpace(profileHome) || !Path.IsPathFullyQualified(profileHome))
            throw new ArgumentException("agy must run inside an account's profile folder (an absolute path).", nameof(profileHome));

        var psi = new ProcessStartInfo(agyExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = !visible,
            RedirectStandardOutput = !visible,
            RedirectStandardError = !visible,
            RedirectStandardInput = !visible,
            WorkingDirectory = Path.GetDirectoryName(agyExePath)!,
        };
        if (!visible)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
        }
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        psi.Environment[AgyCommands.HomeEnvName] = profileHome;
        psi.Environment[AgyCommands.UserProfileEnvName] = profileHome;
        psi.Environment[AgyCommands.FileSignInEnvName] = AgyCommands.FileSignInEnvValue;
        psi.Environment[AgyCommands.AutoUpdateEnvName] = AgyCommands.AutoUpdateEnvValue;
        return psi;
    }

    /// <summary>The one process start in this file; both entry points below go through it.</summary>
    private static Process Launch(ProcessStartInfo psi)
    {
        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            return proc;
        }
        catch
        {
            proc.Dispose();
            throw;
        }
    }

    public async Task<AgyRunResult> RunAsync(string agyExePath, AgyCommand command, string profileHome, CancellationToken ct = default)
    {
        using var proc = Launch(BuildStartInfo(agyExePath, command, profileHome));
        try { proc.StandardInput.Close(); } catch { /* the CLI never reads input; closing it avoids a prompt hanging */ }
        // Both pipes are drained concurrently so a full stderr buffer cannot block the child.
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return new AgyRunResult(-1, string.Empty, string.Empty, TimedOut: true);
        }
        return new AgyRunResult(proc.ExitCode, await SafeAsync(stdout), await SafeAsync(stderr), TimedOut: false);
    }

    public Task RunConnectConsoleAsync(string agyExePath, string profileHome)
    {
        // visible console: the user pastes the code there; the app only notices that it exited.
        // The start happens here, synchronously: a console that cannot be started throws to the caller.
        var proc = Launch(BuildConnectStartInfo(agyExePath, profileHome));
        return WaitThenDisposeAsync(proc);
    }

    private static async Task WaitThenDisposeAsync(Process proc)
    {
        using (proc) await proc.WaitForExitAsync().ConfigureAwait(false);
    }

    private static async Task<string> SafeAsync(Task<string> t)
    {
        try { return await t.ConfigureAwait(false); } catch { return string.Empty; }
    }
}

/// <summary>Finds agy without running it: agy.exe on PATH, else %LOCALAPPDATA%\agy\bin\agy.exe. Always an absolute path.</summary>
public static class AgyLocator
{
    public static string? Find(string? pathVariable, string? localAppData, Func<string, bool> fileExists)
    {
        foreach (var dir in (pathVariable ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate;
            try
            {
                var d = dir.Trim('"');
                if (!Path.IsPathFullyQualified(d)) continue;   // a relative PATH entry would resolve against our cwd
                candidate = Path.Combine(d, AgyCommands.ExeName);
            }
            catch { continue; }
            if (fileExists(candidate)) return candidate;
        }
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var fallback = Path.Combine(localAppData, "agy", "bin", AgyCommands.ExeName);
            if (Path.IsPathFullyQualified(fallback) && fileExists(fallback)) return fallback;
        }
        return null;
    }

    public static string? FindOnThisMachine() =>
        Find(Environment.GetEnvironmentVariable("PATH"), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), File.Exists);
}

/// <summary>
/// The agy version, read from the file without running it (neither allowed command reports a version).
/// First the PE version resource; agy ships without one, so then the newest "## x.y.z" heading of the changelog
/// embedded in the binary, which is a lower bound (the running version is that heading or newer). Cached by path,
/// length and write time. Null = unknown, and the caller then does nothing.
/// </summary>
public static class AgyVersionProbe
{
    private static readonly object Gate = new();
    private static (string Path, long Length, DateTime Mtime, Version? Version)? _cache;

    public static Version? Probe(string agyExePath)
    {
        try
        {
            var fi = new FileInfo(agyExePath);
            if (!fi.Exists) return null;
            lock (Gate)
            {
                if (_cache is { } c && c.Path == fi.FullName && c.Length == fi.Length && c.Mtime == fi.LastWriteTimeUtc)
                    return c.Version;
            }
            var v = FromVersionResource(fi.FullName) ?? NewestChangelogHeading(fi.FullName);
            lock (Gate) _cache = (fi.FullName, fi.Length, fi.LastWriteTimeUtc, v);
            return v;
        }
        catch { return null; }
    }

    private static Version? FromVersionResource(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return TryParse(info.ProductVersion) ?? TryParse(info.FileVersion);
    }

    public static Version? TryParse(string? text)
    {
        var m = Regex.Match(text ?? string.Empty, @"(\d+)\.(\d+)\.(\d+)");
        return m.Success
            && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
            && int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            && int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var c)
            ? new Version(a, b, c) : null;
    }

    /// <summary>Streams the file (it is ~300 MB) and returns the highest "## x.y.z" heading, or null.</summary>
    public static Version? NewestChangelogHeading(string path)
    {
        Version? best = null;
        const int Overlap = 32;
        var buf = new byte[1 << 20];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        int carry = 0;
        while (true)
        {
            int read = fs.Read(buf, carry, buf.Length - carry);
            int len = carry + read;
            if (len == 0) break;
            int scanTo = read == 0 ? len : len - Overlap;
            for (int i = 0; i + 3 < len && i < scanTo; i++)
            {
                if (buf[i] != (byte)'#' || buf[i + 1] != (byte)'#' || buf[i + 2] != (byte)' ') continue;
                var v = ParseVersionAt(buf, i + 3, len);
                if (v != null && (best == null || v > best)) best = v;
            }
            if (read == 0) break;
            carry = Math.Min(Overlap, len);
            Buffer.BlockCopy(buf, len - carry, buf, 0, carry);
        }
        return best;
    }

    private static Version? ParseVersionAt(byte[] b, int i, int len)
    {
        var parts = new int[3];
        for (int p = 0; p < 3; p++)
        {
            int start = i, n = 0;
            while (i < len && i - start < 4 && b[i] >= (byte)'0' && b[i] <= (byte)'9') { n = n * 10 + (b[i] - '0'); i++; }
            if (i == start) return null;
            parts[p] = n;
            if (p < 2)
            {
                if (i >= len || b[i] != (byte)'.') return null;
                i++;
            }
        }
        if (i < len && b[i] >= (byte)'0' && b[i] <= (byte)'9') return null;
        return new Version(parts[0], parts[1], parts[2]);
    }
}

/// <summary>One official bucket: how much is left, when it resets, and whether it is switched off.</summary>
public sealed record OfficialBucket(QuotaGroup Group, QuotaWindow Window, double RemainingFraction, DateTime? ResetUtc, bool Disabled);

/// <summary>A parsed <c>agy usage --json</c> reading.</summary>
public sealed record OfficialQuotaReading(DateTime ReadAtUtc, IReadOnlyList<OfficialBucket> Buckets)
{
    public OfficialBucket? Find(QuotaGroup g, QuotaWindow w) => Buckets.FirstOrDefault(b => b.Group == g && b.Window == w);
}

/// <summary>Parsers for the two outputs. They never log or keep the text they are given.</summary>
public static class AgyOutput
{
    private static readonly Regex SignedIn = new(@"Signed in as\s+(?<e>[^\s()<>""']+@[^\s()<>""']+?)\.?(?:\s|\(|$)", RegexOptions.CultureInvariant);

    /// <summary>The e-mail from "Signed in as someone@example.com (Google OAuth).", or null.</summary>
    public static string? ParseLoginEmail(string? output)
    {
        var m = SignedIn.Match(output ?? string.Empty);
        if (!m.Success) return null;
        var e = m.Groups["e"].Value.Trim().TrimEnd('.');
        return e.Contains('@') && !e.StartsWith('@') && !e.EndsWith('@') ? e : null;
    }

    /// <summary>Resets at or before this are placeholders (agy reports 1970-01-01 for an unused bucket).</summary>
    private static readonly DateTime NoResetBefore = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Maps <c>groups[].buckets[]</c> (ids gemini-5h, gemini-weekly, 3p-5h, 3p-weekly) to buckets. Null when the payload
    /// is not a successful usage reading or holds none of the four. Unknown bucket ids are ignored.
    /// </summary>
    public static OfficialQuotaReading? ParseUsage(string? json, DateTime readAtUtc)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
                && !string.Equals(st.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!root.TryGetProperty("command", out var cmd) || cmd.ValueKind != JsonValueKind.Object
                || !cmd.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                return null;

            var buckets = new List<OfficialBucket>();
            foreach (var g in groups.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("buckets", out var bs) || bs.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var b in bs.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                        continue;
                    (QuotaGroup, QuotaWindow)? which = idEl.GetString() switch
                    {
                        "gemini-5h" => (QuotaGroup.Gemini, QuotaWindow.FiveHour),
                        "gemini-weekly" => (QuotaGroup.Gemini, QuotaWindow.Weekly),
                        "3p-5h" => (QuotaGroup.ClaudeGpt, QuotaWindow.FiveHour),
                        "3p-weekly" => (QuotaGroup.ClaudeGpt, QuotaWindow.Weekly),
                        _ => null,
                    };
                    if (which is not { } w || buckets.Any(x => x.Group == w.Item1 && x.Window == w.Item2)) continue;

                    bool disabled = b.TryGetProperty("disabled", out var dis) && dis.ValueKind == JsonValueKind.True;
                    double remaining = 1;
                    if (b.TryGetProperty("remaining_fraction", out var rf))
                    {
                        if (rf.ValueKind != JsonValueKind.Number || !rf.TryGetDouble(out remaining) || !double.IsFinite(remaining))
                            continue;   // unexpected shape for this bucket: leave it to the estimate
                    }
                    else if (!disabled) continue;
                    remaining = Math.Clamp(remaining, 0, 1);

                    DateTime? reset = null;
                    if (b.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(rt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var r)
                        && r > NoResetBefore)
                        reset = DateTime.SpecifyKind(r, DateTimeKind.Utc);

                    buckets.Add(new OfficialBucket(w.Item1, w.Item2, remaining, reset, disabled));
                }
            }
            return buckets.Count == 0 ? null : new OfficialQuotaReading(readAtUtc, buckets);
        }
        catch (JsonException) { return null; }
    }
}
