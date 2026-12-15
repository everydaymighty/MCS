using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>A piece of a mod's description: a heading, a paragraph or a list item.</summary>
public enum BodyKind { Heading, Paragraph, Bullet }
public record BodyBlock(BodyKind Kind, string Text)
{
    public bool IsHeading => Kind == BodyKind.Heading;
    public bool IsBullet => Kind == BodyKind.Bullet;
    public bool IsParagraph => Kind == BodyKind.Paragraph;
}

/// <summary>One photo from a mod's gallery (Modrinth's or CurseForge's image hosts only).</summary>
public record ModPhoto(string Url, string? Title, string? Caption);

/// <summary>A link on a mod's details (always https).</summary>
public record ModLink(string Label, string Url);

/// <summary>
/// 0.9.26: what the Mods tab's details window shows for a mod from Modrinth or CurseForge. It reads
/// <see cref="Browse.ProjectAsync"/>'s answer: the description as plain blocks (no images, no HTML, links as their text),
/// the photos, the numbers and the links.
/// </summary>
public static partial class ModDetails
{
    public const int MaxBlocks = 160;
    public const int MaxBlockLength = 1500;

    [GeneratedRegex(@"<\s*/?\s*(p|div|img|a|br|h[1-6]|center|ul|ol|li|details|summary|span|table|tr|td|th|b|i|u|strong|em|font|blockquote|hr|code|pre|iframe|video|picture|source|sup|sub)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();
    [GeneratedRegex(@"\[\s*!\[[^\]]*\]\([^)]*\)\s*\]\([^)]*\)")]
    private static partial Regex LinkedImage();
    [GeneratedRegex(@"!\[[^\]]*\](\([^)]*\)|\[[^\]]*\])")]
    private static partial Regex Image();
    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();
    [GeneratedRegex(@"\[([^\]]+)\]\[[^\]]*\]")]
    private static partial Regex RefLink();
    [GeneratedRegex(@"^\s{0,3}\[[^\]]+\]:\s*\S+")]
    private static partial Regex RefDefinition();
    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex Heading();
    [GeneratedRegex(@"^\s*(?:[-*+•]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex Bullet();
    [GeneratedRegex(@"^\s*([-*_=]\s*){3,}$")]
    private static partial Regex Rule();
    [GeneratedRegex(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$")]
    private static partial Regex TableRule();
    [GeneratedRegex(@"(\*\*|__|~~)(.+?)\1")]
    private static partial Regex Strong();
    [GeneratedRegex(@"(?<![\w*])\*(?!\s)([^*\n]+?)(?<!\s)\*(?![\w*])|(?<![\w_])_(?!\s)([^_\n]+?)(?<!\s)_(?![\w_])")]
    private static partial Regex Emphasis();
    [GeneratedRegex(@"`+([^`]*)`+")]
    private static partial Regex Code();
    [GeneratedRegex(@"(?<![\w:]):[a-z][a-z0-9_+-]{1,30}:(?![\w:])")]
    private static partial Regex Shortcode();

    /// <summary>A mod's description (Modrinth's markdown, or CurseForge's HTML already made plain) as blocks to show.
    /// Images, badges, HTML tags and rules are dropped; links keep only their text; lines of a paragraph are joined.</summary>
    public static List<BodyBlock> Blocks(string? body)
    {
        var list = new List<BodyBlock>();
        if (string.IsNullOrWhiteSpace(body)) return list;
        var text = body.Replace("\r", "");
        if (HtmlTag().IsMatch(text)) text = Browse.HtmlToText(text);

        var para = new List<string>();
        void Flush()
        {
            if (para.Count == 0) return;
            Add(list, BodyKind.Paragraph, string.Join(" ", para));
            para.Clear();
        }

        var inCode = false;
        foreach (var raw in text.Split('\n'))
        {
            if (list.Count >= MaxBlocks) break;
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~")) { Flush(); inCode = !inCode; continue; }
            if (inCode)
            {
                // Code and config snippets read better one line each.
                if (line.Trim().Length > 0) Add(list, BodyKind.Paragraph, line.Trim(), inline: false);
                continue;
            }
            if (line.Trim().Length == 0 || RefDefinition().IsMatch(line)) { Flush(); continue; }
            if (TableRule().IsMatch(line) || Rule().IsMatch(line)) { Flush(); continue; }
            var t = line.TrimStart();
            while (t.StartsWith('>')) t = t[1..].TrimStart();
            if (Heading().Match(t) is { Success: true } h) { Flush(); Add(list, BodyKind.Heading, h.Groups[2].Value); continue; }
            if (Bullet().Match(t) is { Success: true } b) { Flush(); Add(list, BodyKind.Bullet, b.Groups[1].Value); continue; }
            if (t.StartsWith('|') && t.Count(c => c == '|') >= 2)
            {
                Flush();
                var cells = t.Trim('|').Split('|').Select(c => Inline(c)).Where(c => c.Length > 0);
                Add(list, BodyKind.Paragraph, string.Join(" · ", cells), inline: false);
                continue;
            }
            para.Add(t);
        }
        Flush();
        return list;
    }

    static void Add(List<BodyBlock> list, BodyKind kind, string text, bool inline = true)
    {
        if (list.Count >= MaxBlocks) return;
        var s = inline ? Inline(text) : text.Trim();
        if (s.Length == 0 || !s.Any(char.IsLetterOrDigit)) return;
        if (s.Length > MaxBlockLength) s = s[..MaxBlockLength].TrimEnd() + "…";
        list.Add(new BodyBlock(kind, s));
    }

    /// <summary>One line of markdown as plain text: no images, links as their text, no bold or code marks.</summary>
    public static string Inline(string s)
    {
        s = LinkedImage().Replace(s, "");
        s = Image().Replace(s, "");
        // Links inside links' text (badges) are gone now; links keep their text.
        for (var i = 0; i < 3 && Link().IsMatch(s); i++) s = Link().Replace(s, "$1");
        s = RefLink().Replace(s, "$1");
        s = Code().Replace(s, "$1");
        for (var i = 0; i < 2; i++) s = Strong().Replace(s, "$2");
        s = Emphasis().Replace(s, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        s = Shortcode().Replace(s, "");
        s = System.Net.WebUtility.HtmlDecode(s).Replace(' ', ' ');
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    // ------------------------------------------------------------------ the rest of the answer

    /// <summary>The photos from <see cref="Browse.ProjectAsync"/>'s answer (already safe hosts only; checked again here).</summary>
    public static List<ModPhoto> Photos(JsonObject reply)
    {
        var list = new List<ModPhoto>();
        foreach (var g in (reply["gallery"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            if (Browse.SafeImage((string?)g["url"]) is { } url && list.All(p => p.Url != url))
                list.Add(new ModPhoto(url, Clean((string?)g["title"]), Clean((string?)g["description"])));
        return list;
    }

    /// <summary>Photos from a search result (just urls), for while the rest loads.</summary>
    public static List<ModPhoto> Photos(IEnumerable<string> urls) =>
        urls.Select(Browse.SafeImage).OfType<string>().Distinct().Select(u => new ModPhoto(u, null, null)).ToList();

    static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = Regex.Replace(s, @"\s+", " ").Trim();
        return t.Length > 200 ? t[..200].TrimEnd() + "…" : t;
    }

    /// <summary>The links to show, in this order, https only.</summary>
    public static List<ModLink> Links(JsonObject reply, string source)
    {
        var links = reply["links"] as JsonObject;
        var list = new List<ModLink>();
        foreach (var (key, label) in new[]
        {
            ("page", source == "curseforge" ? "CurseForge page" : "Modrinth page"), ("source", "Source code"),
            ("issues", "Report a problem"), ("wiki", "Wiki"), ("discord", "Discord"),
        })
            if (Https((string?)links?[key]) is { } url) list.Add(new ModLink(label, url));
        return list;
    }

    public static string? Https(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(u.UserInfo) ? u.AbsoluteUri : null;

    /// <summary>Facts shown beside the description, as label and value. Missing ones are left out.</summary>
    public static List<(string Label, string Value)> Facts(JsonObject reply, DateTimeOffset now)
    {
        var list = new List<(string, string)>();
        var source = (string?)reply["source"];
        if ((long?)reply["downloads"] is { } d) list.Add(("Downloads", Count(d)));
        if ((long?)reply["follows"] is { } f && f > 0) list.Add((source == "curseforge" ? "Likes" : "Followers", Count(f)));
        if (Ago((string?)reply["updated"], now) is { } u) list.Add(("Updated", u));
        if (Day((string?)reply["published"]) is { } p) list.Add(("Made", p));
        if (Where((string?)reply["clientSide"], (string?)reply["serverSide"]) is { } w) list.Add(("Runs", w));
        var loaders = (reply["loaders"] as JsonArray ?? new JsonArray()).Select(x => x is JsonValue ? (string?)x : null)
            .OfType<string>().Where(l => l is "fabric" or "forge" or "neoforge" or "quilt").Select(Launchers.LoaderName).ToList();
        if (loaders.Count > 0) list.Add(("Loaders", string.Join(", ", loaders)));
        var versions = (reply["gameVersions"] as JsonArray ?? new JsonArray()).Select(x => x is JsonValue ? (string?)x : null).OfType<string>().ToList();
        if (versions.Count > 0) list.Add(("Minecraft", versions.Count > 4 ? $"{versions[0]} to {versions[^1]}" : string.Join(", ", versions)));
        if (reply["license"] is JsonObject lic && ((string?)lic["name"] ?? (string?)lic["id"]) is { Length: > 0 } ln) list.Add(("License", ln));
        return list;
    }

    /// <summary>Whether it has a version for the pack, as a line (null when we don't know).</summary>
    public static string? FitsLine(JsonObject reply, InstalledPack? pack)
    {
        if ((bool?)reply["fits"] is not { } fits || pack?.Meta is not { } meta) return null;
        var what = $"{Launchers.LoaderName(meta.Loader ?? "fabric")} on Minecraft {meta.McVersion}";
        return fits ? $"Has a version for {pack.Title} ({what})." : $"No version for {pack.Title} yet ({what}).";
    }

    public static string Count(long n) =>
        n >= 1_000_000_000 ? (n / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "B"
        : n >= 1_000_000 ? (n / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : n >= 1000 ? (n / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K"
        : n.ToString(CultureInfo.InvariantCulture);

    /// <summary>Where it runs, from Modrinth's client_side and server_side (CurseForge doesn't say: null).</summary>
    public static string? Where(string? client, string? server) => (client, server) switch
    {
        (null, null) => null,
        (_, "unsupported") => "Players' PCs only (kept off the server)",
        ("unsupported", _) => "Server only",
        ("optional", _) => "Server, optional for players",
        (_, "optional") => "Players' PCs, optional on the server",
        ("required", "required") => "Server and players' PCs",
        _ => null,
    };

    static bool TryDate(string? iso, out DateTimeOffset when) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when);

    public static string? Day(string? iso) => TryDate(iso, out var when) ? when.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture) : null;

    public static string? Ago(string? iso, DateTimeOffset now)
    {
        if (!TryDate(iso, out var when)) return null;
        var span = now - when;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours < 1 ? "just now"
            : span.TotalHours < 24 ? Plural((int)span.TotalHours, "hour") + " ago"
            : span.TotalDays < 31 ? Plural((int)span.TotalDays, "day") + " ago"
            : span.TotalDays < 365 ? Plural((int)(span.TotalDays / 30.4), "month") + " ago"
            : Plural((int)(span.TotalDays / 365.25), "year") + " ago";
    }

    static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";
}
