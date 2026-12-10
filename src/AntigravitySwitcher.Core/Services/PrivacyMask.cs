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

    // Letters and digits of any script, so an address like 张三@例子.公司 is caught too (AGS-4-CR1 N2).
    private static readonly Regex Email = new(@"[\p{L}\p{M}\p{N}._%+-]+@[\p{L}\p{M}\p{N}-]+(?:\.[\p{L}\p{M}\p{N}-]+)+", RegexOptions.CultureInvariant);

    /// <summary>
    /// <c>alex.sample@example.com</c> → <c>al•••••@e•••.com</c>; any other name → first character + <c>••••</c>.
    /// Dot runs have a fixed length, so the mask does not reveal how long the name is. A name (or local part)
    /// so short that its first character would be most of it shows no character at all (AGS-4-CR1 M5).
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
                int keep = Math.Min(2, localElems.Count - 1);
                return string.Concat(localElems.Take(keep)) + LocalDots + "@"
                    + TextElements(domain)[0] + DomainDots + domain[lastDot..];
            }
        }

        var elems = TextElements(s);
        return elems.Count < 3 ? Dot + NameDots : elems[0] + NameDots;
    }

    /// <summary>
    /// Masks every e-mail address in <paramref name="text"/> and every occurrence of the given names. Best effort,
    /// token-based: literal occurrences of known identity strings are replaced; a rearranged fragment is not.
    /// </summary>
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

    // Exactly the notes the app generates itself: AccountProfile.CreateDefault, ProfileDiscoveryService
    // ("Isolated Vault (folder)") and SwitcherEngine.AddProfile ("Isolated Login • folder"). A typed note that
    // merely starts the same way is free text (AGS-4-CR1 M5). "Vault: …" was only ever display text, never stored.
    private static readonly Regex GeneratedSubtitle = new(@"^(?:Default Windows Profile|Isolated Vault \(.+\)|Isolated Login • .+)$", RegexOptions.CultureInvariant);

    /// <summary>Same rule as the page's isAutoBoilerplateSubtitle.</summary>
    public static bool IsBoilerplateSubtitle(string? subtitle)
    {
        var x = subtitle?.Trim() ?? string.Empty;
        return x.Length == 0 || GeneratedSubtitle.IsMatch(x);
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

    /// <summary>Number of avatar colour stops in ui.html (AV_STOPS).</summary>
    public const int AvatarStops = 5;

    /// <summary>
    /// FNV-1a over the id's code points, identical to the hash ui.html used before ids were aliased, so each
    /// account keeps its avatar colour whether privacy mode is on or off. This full hash is derived from the real
    /// id; the state only ever carries <see cref="AvatarSlot"/> (AGS-4-CR1 N3).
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

    /// <summary>
    /// The colour slot the page needs (0..AvatarStops-1): the same slot ui.html derived from the full hash, so no
    /// colour changes, but the payload no longer carries a 32-bit fingerprint of the e-mail-derived id.
    /// </summary>
    public static uint AvatarSlot(string id) => AvatarSeed(id) % AvatarStops;

    /// <summary>
    /// Tray entries. In privacy mode two accounts can mask identically (two "ne•••••@g•••.com"); later ones then
    /// get " ·2", " ·3" so the entries can still be told apart. Unmasked labels never get a suffix.
    /// </summary>
    public static IReadOnlyList<string> TrayLabels(IReadOnlyList<(string Name, bool Running)> items, HostStrings strings, bool privacy)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var labels = new List<string>(items.Count);
        foreach (var (name, running) in items)
        {
            var shown = privacy ? MaskName(name) : name;
            if (privacy)
            {
                seen[shown] = seen.TryGetValue(shown, out var n) ? n + 1 : 1;
                if (seen[shown] > 1)
                    shown += " ·" + seen[shown].ToString(CultureInfo.InvariantCulture);
            }
            labels.Add((running ? "● " : "○ ") + shown + (running ? strings.TrayRunningSuffix : string.Empty));
        }
        return labels;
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

    // What follows the kept characters in MaskName's e-mail shape: "•••••@" + one domain character + "•••.tld".
    private static readonly Regex MaskedEmailTail = new(@"^•{5}@(?<d>[^•]+?)•{3}\.[^\s•]+$", RegexOptions.CultureInvariant);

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

        // Counted in text elements, so a flag or ZWJ emoji as the kept character is still one character (AGS-4-CR2 nit 3).
        var elems = TextElements(s);
        int kept = 0;
        while (kept < elems.Count && elems[kept] != Dot && !string.IsNullOrWhiteSpace(elems[kept]))
            kept++;
        var tail = string.Concat(elems.Skip(kept));
        if (kept <= 2 && tail == NameDots)
            return true;
        var m = MaskedEmailTail.Match(tail);
        return kept <= 4 && m.Success && TextElements(m.Groups["d"].Value).Count == 1 && !string.IsNullOrWhiteSpace(m.Groups["d"].Value);
    }

    /// <summary>
    /// The edit sheet's on-demand reveal: the real name / note of the one requested account, and only while
    /// privacy mode is on (with it off the page already has the real values and needs no reveal).
    /// The page's alias and its per-request id are echoed back, so a reply to a sheet that was closed (and maybe
    /// reopened for the same account) is recognised as stale and dropped (AGS-4-CR1 M3). No request id, no reply.
    /// </summary>
    public static RevealedAccount? RevealDetail(string? requestedId, string? requestId, IReadOnlyList<AccountProfile> profiles, bool privacyOn)
    {
        if (!privacyOn || requestedId == null || string.IsNullOrEmpty(requestId))
            return null;
        var realId = ResolveId(requestedId, profiles);
        var p = profiles.FirstOrDefault(x => string.Equals(x.Id, realId, StringComparison.OrdinalIgnoreCase));
        return p == null ? null : new RevealedAccount(requestedId, p.DisplayName, p.Subtitle, requestId);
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
            // Parts that also show up on their own in messages (AGS-4-CR1 M5): the e-mail's local part and the
            // vault folder name. Replacement stays token-based (see MaskText): a fragment glued to other text,
            // e.g. a slug with the dots removed, is only caught if it still contains one of these.
            var at = p.DisplayName?.Trim().LastIndexOf('@') ?? -1;
            if (at >= 3)
                yield return (p.DisplayName!.Trim()[..at], MaskName(p.DisplayName![..at]));
            var folder = string.IsNullOrWhiteSpace(p.RootPath) ? string.Empty : Path.GetFileName(p.RootPath.Trim().TrimEnd('\\', '/'));
            if (!p.IsDefaultProfile && folder.Length >= 3)
                yield return (folder, masked);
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
public sealed record RevealedAccount(string Id, string Name, string Subtitle, string RequestId);

/// <summary>Thrown when a new account would be stored under a masked name.</summary>
public sealed class MaskedNameException : ArgumentException
{
    public MaskedNameException() : base("A masked name cannot be used as an account name.") { }
}
