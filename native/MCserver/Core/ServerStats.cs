using System.Globalization;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>
/// 0.9.16: the hosted server's TPS (ticks per second, 20 is perfect). Minecraft has no TPS line of its own,
/// so MCserver asks every few seconds with the loader's command and reads the answer out of the log:
/// NeoForge "neoforge tps", Forge "forge tps", vanilla and Fabric 1.20.3+ "tick query".
/// </summary>
public static partial class ServerStats
{
    /// <summary>The console command that prints TPS on this server, or null when there's none (Fabric before 1.20.3).</summary>
    public static string? TpsCommand(string? loader, string? mcVersion)
    {
        var mc = mcVersion ?? "";
        return loader switch
        {
            "neoforge" => ModVersions.Compare(mc, "1.20.2") >= 0 ? "neoforge tps" : "forge tps",
            "forge" => "forge tps",
            _ => ModVersions.Compare(mc, "1.20.3") >= 0 ? "tick query" : null,
        };
    }

    // Forge:    "Overall: Mean tick time: 1.234 ms. Mean TPS: 20.000"
    // NeoForge: "Overall: 20.000 TPS (1.234 ms/tick)"
    // Vanilla:  "Average time per tick: 1.2ms (Target: 50.0ms)"
    [GeneratedRegex(@"Overall:.*?Mean TPS:\s*([0-9]+(?:[.,][0-9]+)?)")] private static partial Regex ForgeRx();
    [GeneratedRegex(@"Overall:\s*([0-9]+(?:[.,][0-9]+)?)\s*TPS")] private static partial Regex NeoRx();
    [GeneratedRegex(@"Average time per tick:\s*([0-9]+(?:[.,][0-9]+)?)\s*ms(?:\s*\(Target:\s*([0-9]+(?:[.,][0-9]+)?)\s*ms\))?")] private static partial Regex TickRx();
    // Every line those commands print, so they can stay out of the console.
    [GeneratedRegex(@"Mean TPS:|\bTPS \(|ms/tick|Target tick rate|Average time per tick|Percentiles: P50|The game is running normally|The game is (?:frozen|sprinting|stepping)", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyRx();

    static double Num(string s) => double.Parse(s.Replace(',', '.'), CultureInfo.InvariantCulture);

    /// <summary>The TPS in a line of the server log, or null when the line isn't a TPS answer.</summary>
    public static double? ParseTps(string line)
    {
        if (ForgeRx().Match(line) is { Success: true } f) return Math.Min(20, Num(f.Groups[1].Value));
        if (NeoRx().Match(line) is { Success: true } n) return Math.Min(20, Num(n.Groups[1].Value));
        if (TickRx().Match(line) is { Success: true } t)
        {
            var ms = Num(t.Groups[1].Value);
            var target = t.Groups[2].Success ? Num(t.Groups[2].Value) : 50;
            var max = target > 0 ? 1000 / target : 20;
            return ms <= 0 ? max : Math.Min(max, 1000 / ms);
        }
        return null;
    }

    /// <summary>Is this line part of a TPS answer (to keep out of the console when MCserver asked)?</summary>
    public static bool IsTpsReply(string line) => ReplyRx().IsMatch(line);
}

/// <summary>The last N numbers, oldest first, for a small graph.</summary>
public sealed class Series
{
    readonly double[] _buf;
    int _start, _count;
    public Series(int size) => _buf = new double[size];
    public int Count => _count;
    public double Last => _count == 0 ? 0 : _buf[(_start + _count - 1) % _buf.Length];
    public void Add(double v)
    {
        if (_count < _buf.Length) _buf[(_start + _count++) % _buf.Length] = v;
        else { _buf[_start] = v; _start = (_start + 1) % _buf.Length; }
    }
    public void Clear() { _start = 0; _count = 0; }
    public double[] ToArray()
    {
        var a = new double[_count];
        for (int i = 0; i < _count; i++) a[i] = _buf[(_start + i) % _buf.Length];
        return a;
    }
}

/// <summary>0.9.16: a short "what's new" for each version, shown once after the app updates.</summary>
public static class WhatsNew
{
    public record Note(string Version, string[] Items);

    public static readonly Note[] Notes =
    {
        new("0.9.30", new[]
        {
            "Your skin in the game: the skin you make with Edit skin now shows on you in Minecraft 1.21.1 packs on NeoForge, Fabric and Quilt, and your friends' skins show on them. Everyone who wants to see them updates MCserver, then starts the pack from it.",
        }),
        new("0.9.29", new[]
        {
            "Mods tab: press a mod in the Modrinth or CurseForge list to open it. You see its photos (big, with arrows and small pictures to pick from), its whole description, downloads, when it was updated, where it runs, which Minecraft versions and loaders it has, whether it fits your pack, and its links. Add it to the pack right there.",
        }),
        new("0.9.28", new[]
        {
            "Night look is cleaner: the window sits on a real dark floor instead of a grey one, so everything is less bright.",
            "Thinner, quieter edges: cards, buttons, search boxes and lists have one thin faint edge, and only show it a little more when you point at them.",
            "Easier on the eyes: text is a soft white, and the blue buttons are a calmer, deeper blue with white text. The day look stays as it was.",
        }),
        new("0.9.27", new[]
        {
            "Co-creator glows blue: LogsPC's Co-creator badge is a bright blue now, with a stronger glow, wherever it shows.",
            "Give a badge: the Co-creator choice is blue too.",
        }),
        new("0.9.26", new[]
        {
            "Packs page: your own packs come first, and the ones we made (New pack, Make a pack, or a friend's) sit at the top of them with a Made by us tag.",
            "Popular on Modrinth: the most downloaded modpacks now show under your packs, ready to Get, leaving out the ones you already have.",
            "Updates, Bring mods and Ready to host? are small buttons on each pack in the Packs tab now, and on the Mods tab they share one slim row instead of two big cards.",
        }),
        new("0.9.25", new[]
        {
            "Badges stand out: every badge is filled with its own color, with a lighter edge and a soft glow, and the text is bigger and bold.",
            "Co-creator shines: MCserver's own badges, like LogsPC's Co-creator, are gold with a brighter glow.",
            "Bigger on your card and profiles: the badges beside your name, on a friend's profile and in Give a badge are larger too.",
        }),
        new("0.9.23", new[]
        {
            "LogsPC is Co-creator: MCserver gives LogsPC a gold Co-creator badge that everyone sees, in the friends list, on his profile and next to his own name.",
            "Badges next to names: every badge a friend has shows beside their name in the friends list, and yours show beside your name on your card.",
            "Your name is no longer covered: the Profile and Name buttons sit under your name now.",
        }),
        new("0.9.22", new[]
        {
            "Launchers: Make a pack beside a launcher's modpack (like All the Mods 10 in Prism) turns the whole thing into an MCserver pack in one go: same Minecraft and loader, every mod that works, its settings, scripts, resource packs and shaders.",
            "Import a pack (Launchers tab, and Packs → From file): pick any modpack file and MCserver works out what it is. Modrinth .mrpack, server packs, and now CurseForge modpack .zip files too (from the CurseForge app or Prism's Export). Files whose makers only allow downloads on CurseForge's site are found on your PC when you already have them, and anything still missing is listed for you.",
        }),
        new("0.9.21", new[]
        {
            "Friend profiles: press a friend on the right to see their profile. It shows the packs they made, their other packs, every mod in them (with a search box), their favorite mods and the mods they curate. Only packs they share with you show up, and the profile still opens while they're offline.",
            "Badges: give a friend a badge from their profile, like Co-creator, or make up your own. Press the x on a badge to take it off. They see it on their own profile too.",
            "Your profile: press Profile under your name to pick your favorite mods and the mods you curate, like ones you made (tick them, or paste a Modrinth link), and to see the badges friends gave you.",
        }),
        new("0.9.20", new[]
        {
            "Day look: the main buttons are blue again, with dark text you can read, instead of white text on pale green. The \"who's hosting\" bar is light blue to match, and buttons you can't press yet are easier to read too.",
        }),
        new("0.9.19", new[]
        {
            "Bring mods: a search box over the list. Type part of a mod's name or file name to find it among hundreds. Mods you ticked stay ticked when the search hides them, and still come over.",
            "Bring mods: each mod shows its picture beside its name, from the mod itself or from Modrinth.",
        }),
        new("0.9.18", new[]
        {
            "Bring mods from another pack: in the Mods tab, pick one of your packs or a launcher's modpack (Prism, CurseForge…), tick the mods you want and copy them over. Each mod is checked first (Minecraft version, loader, what it needs, players-only), and what they need is added from Modrinth.",
            "New pack from it: turn a launcher's modpack, like ATM10, into an MCserver pack you can host.",
            "Ready to host?: finds mods that need a mod the pack doesn't have, and players-only mods that would crash the server. Fix it sorts both. Everything can be undone.",
        }),
        new("0.9.17", new[]
        {
            "Mod search is forgiving: results come up as you type, and close spellings (\"sodum\", \"jouneymap\", \"jei\") still find the mod.",
        }),
        new("0.9.16", new[]
        {
            "Mod updates: the Mods tab checks Modrinth for newer versions of your pack's mods. Update one or all in a click. Only versions for your Minecraft version and loader are offered, and anything that would clash with another mod is held back.",
            "Every update is saved first, so Undo puts the old mods back.",
            "Automatic world backups every 30 minutes while you host (turn it off in a pack's History). Restore any backup in one click.",
            "Console: small live graphs of the server's RAM, CPU and TPS while you host.",
            "This window, after each update.",
        }),
        new("0.9.15", new[] { "Tidier download box, garbled text fixed, and MCserver opens again by itself after an update." }),
        new("0.9.14", new[] { "Cleaner side panels: no outlines, smooth edges and a soft fog." }),
        new("0.9.13", new[] { "Side panels tilt in 3D and fold away. Click a mod to see what it is." }),
    };

    /// <summary>
    /// The notes to show now: versions after lastSeen up to current. With no lastSeen, an existing user
    /// (they've seen the welcome) gets this version's note; a brand-new one gets nothing.
    /// </summary>
    public static List<Note> ToShow(string? lastSeen, string current, bool existingUser)
    {
        if (lastSeen is null) return existingUser ? Notes.Where(n => n.Version == current).ToList() : new();
        return Notes.Where(n => AppCore.IsNewer(n.Version, lastSeen) && !AppCore.IsNewer(n.Version, current)).ToList();
    }
}
