using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// Privacy mode ("hide accounts"): the one place that turns account identities into masked text for
/// anything the app shows (page state, tray, dialogs). The host masks before it sends, so the page never
/// holds an e-mail, a vault path or an e-mail-derived id while privacy mode is on.
/// </summary>
public static class PrivacyMask
{
    public const string Dot = "•";
    private const string LocalDots = "•••••";
    private const string DomainDots = "•••";
    private const string NameDots = "••••";

    /// <summary>Avatar initials in privacy mode: no letters, the colour still tells accounts apart.</summary>
    public const string Initials = "••";

    private static readonly Regex Email = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+", RegexOptions.CultureInvariant);

    /// <summary>
    /// <c>duxiaoming@gmail.com</c> → <c>du•••••@g•••.com</c>; any other name → first character + <c>••••</c>.
    /// Dot runs have a fixed length, so the mask does not reveal how long the name is.
    /// </summary>
    public static string MaskName(string? raw)
    {
        var s = raw?.Trim() ?? string.Empty;
        if (s.Length == 0)
            return string.Empty;

        int at = s.LastIndexOf('@');
        if (at > 0 && at < s.Length - 1)
        {
            var local = s[..at];
            var domain = s[(at + 1)..];
            int lastDot = domain.LastIndexOf('.');
            if (lastDot > 0 && lastDot < domain.Length - 1)
            {
                // Keep two characters of the local part, but never the whole of a one- or two-character one.
                var localElems = TextElements(local);
                int keep = Math.Max(1, Math.Min(2, localElems.Count - 1));
                return string.Concat(localElems.Take(keep)) + LocalDots + "@"
                    + TextElements(domain)[0] + DomainDots + domain[lastDot..];
            }
        }

        return TextElements(s)[0] + NameDots;
    }

    /// <summary>Masks every e-mail address in <paramref name="text"/> and every occurrence of the given names.</summary>
    public static string MaskText(string? text, IEnumerable<string?> knownNames) =>
        MaskText(text, knownNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => (n!.Trim(), MaskName(n))));

    /// <summary>
    /// Masks free text (status details, error messages) against the listed accounts: their vault paths,
    /// e-mail-derived ids, names and notes, then any e-mail address left over.
    /// </summary>
    public static string MaskText(string? text, IReadOnlyList<AccountProfile> profiles) =>
        MaskText(text, Replacements(profiles));

    /// <summary>
    /// The note under an account. Generated boilerplate ("Isolated Vault (…)") keeps its wording with the
    /// identity inside masked; a note the user typed is free text and is masked as a whole.
    /// </summary>
    public static string MaskSubtitle(string? subtitle, IReadOnlyList<AccountProfile> profiles)
    {
        var s = subtitle?.Trim() ?? string.Empty;
        if (s.Length == 0)
            return string.Empty;
        return IsBoilerplateSubtitle(s) ? MaskText(s, profiles) : MaskName(s);
    }

    /// <summary>Same rule as the page's isAutoBoilerplateSubtitle.</summary>
    public static bool IsBoilerplateSubtitle(string? subtitle)
    {
        var x = subtitle?.Trim() ?? string.Empty;
        return x.Length == 0 || x == "Default Windows Profile" || x.StartsWith("Isolated Vault", StringComparison.Ordinal)
            || x.StartsWith("Isolated Login", StringComparison.Ordinal) || x.StartsWith("Vault:", StringComparison.Ordinal);
    }

    /// <summary>Opaque, stable stand-in for a profile id (ids are slugs of the e-mail): "p-" + 12 hex digits.</summary>
    public static string AliasId(string id)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes((id ?? string.Empty).ToLowerInvariant()));
        return "p-" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    /// <summary>Maps an alias the page sent back to the real profile id; real ids and unknown values pass through.</summary>
    public static string? ResolveId(string? id, IEnumerable<AccountProfile> profiles)
    {
        if (id == null || !id.StartsWith("p-", StringComparison.Ordinal))
            return id;
        return profiles.FirstOrDefault(p => AliasId(p.Id) == id)?.Id ?? id;
    }

    /// <summary>
    /// FNV-1a over the id's code points, identical to the hash ui.html used before ids were aliased, so each
    /// account keeps its avatar colour whether privacy mode is on or off.
    /// </summary>
    public static uint AvatarSeed(string id)
    {
        uint h = 2166136261;
        foreach (var rune in (id ?? string.Empty).EnumerateRunes())
        {
            h ^= (uint)rune.Value;
            h = unchecked(h * 16777619);
        }
        return h;
    }

    /// <summary>Text of one account entry in the tray menu.</summary>
    public static string TrayLabel(string name, bool running, HostStrings strings, bool privacy) =>
        (running ? "● " : "○ ") + (privacy ? MaskName(name) : name) + (running ? strings.TrayRunningSuffix : string.Empty);

    /// <summary>
    /// Guard for saving from the edit sheet in privacy mode: if the submitted value is exactly the masked
    /// form of what is stored, the page never had the real value, so keep the stored one instead of saving dots.
    /// </summary>
    public static string KeepOriginalIfMasked(string submitted, string original, string maskedForm) =>
        maskedForm.Length > 0 && string.Equals(submitted.Trim(), maskedForm, StringComparison.Ordinal) ? original : submitted;

    // Shapes MaskName produces: "du•••••@g•••.com" and "W••••".
    private static readonly Regex MaskedEmailShape = new(@"^[^\s•]{1,4}•{5}@[^\s•]{1,2}•{3}\.[^\s•]+$", RegexOptions.CultureInvariant);
    private static readonly Regex MaskedNameShape = new(@"^[^\s•]{1,2}•{4}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// True for text that is a mask rather than a name: only dots (and spaces), or exactly what
    /// <see cref="MaskName"/> produces. Such text must never become an account's stored name.
    /// </summary>
    public static bool IsMaskLike(string? name)
    {
        var s = name?.Trim() ?? string.Empty;
        if (s.Length == 0)
            return false;
        if (s.All(c => c == '•' || char.IsWhiteSpace(c)))
            return true;
        return MaskedEmailShape.IsMatch(s) || MaskedNameShape.IsMatch(s);
    }

    /// <summary>
    /// The edit sheet's on-demand reveal: the real name / note of the one requested account, and only while
    /// privacy mode is on (with it off the page already has the real values and needs no reveal).
    /// The page's alias is echoed back so it can match the reply to the sheet that asked.
    /// </summary>
    public static RevealedAccount? RevealDetail(string? requestedId, IReadOnlyList<AccountProfile> profiles, bool privacyOn)
    {
        if (!privacyOn || requestedId == null)
            return null;
        var realId = ResolveId(requestedId, profiles);
        var p = profiles.FirstOrDefault(x => string.Equals(x.Id, realId, StringComparison.OrdinalIgnoreCase));
        return p == null ? null : new RevealedAccount(requestedId, p.DisplayName, p.Subtitle);
    }

    private static IEnumerable<(string Secret, string Replacement)> Replacements(IReadOnlyList<AccountProfile> profiles)
    {
        foreach (var p in profiles)
        {
            var masked = MaskName(p.DisplayName);
            if (!string.IsNullOrWhiteSpace(p.RootPath))
                yield return (p.RootPath.Trim().TrimEnd('\\', '/'), masked);
            // "default" is a common word and not an identity; isolated ids are slugs of the e-mail or folder name.
            if (!p.IsDefaultProfile && p.Id.Length >= 3)
                yield return (p.Id, masked);
            if (!string.IsNullOrWhiteSpace(p.DisplayName))
                yield return (p.DisplayName.Trim(), masked);
            if (!IsBoilerplateSubtitle(p.Subtitle))
                yield return (p.Subtitle.Trim(), MaskName(p.Subtitle));
        }
    }

    private static string MaskText(string? text, IEnumerable<(string Secret, string Replacement)> replacements)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var s = text;
        // Longest first, so a vault path is replaced before the name inside it.
        foreach (var (secret, replacement) in replacements.Where(r => r.Secret.Length >= 3).OrderByDescending(r => r.Secret.Length))
            s = s.Replace(secret, replacement, StringComparison.OrdinalIgnoreCase);
        return Email.Replace(s, m => MaskName(m.Value));
    }

    private static List<string> TextElements(string s)
    {
        var list = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
            list.Add((string)e.Current);
        return list;
    }
}

/// <summary>The one account whose real name / note the edit sheet may see in privacy mode.</summary>
public sealed record RevealedAccount(string Id, string Name, string Subtitle);

/// <summary>Thrown when a new account would be stored under a masked name.</summary>
public sealed class MaskedNameException : ArgumentException
{
    public MaskedNameException() : base("A masked name cannot be used as an account name.") { }
}
