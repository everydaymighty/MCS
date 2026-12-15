using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>A mod on a profile: one of my favorites or curated picks, or a mod in a pack.</summary>
public class ProfileMod
{
    public string Title { get; set; } = "";
    /// <summary>Modrinth project id (or CurseForge mod id when Source is "curseforge").</summary>
    public string? ProjectId { get; set; }
    public string? Icon { get; set; }
    /// <summary>"modrinth", "curseforge" or "file" (a jar Modrinth doesn't know).</summary>
    public string? Source { get; set; }
    /// <summary>The mod's web page (Modrinth or CurseForge only).</summary>
    public string? Url { get; set; }
}

/// <summary>A badge one friend gave another, like "Co-creator".</summary>
public class Badge
{
    public string Label { get; set; } = "";
    /// <summary>One short symbol shown before the label, like a star.</summary>
    public string Icon { get; set; } = Profiles.DefaultIcon;
    /// <summary>The chip's color, #RRGGBB.</summary>
    public string Color { get; set; } = Profiles.DefaultColor;
    /// <summary>Who gave it (their name as the receiver knows them). Empty for badges I gave.</summary>
    public string? From { get; set; }
    /// <summary>The giver's PC (Tailscale name), so a viewer can tell their own badge from others'.</summary>
    public string? FromPc { get; set; }
    public string? Given { get; set; }
}

/// <summary>A pack on a friend's profile (only packs they share with me).</summary>
public class ProfilePack
{
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? McVersion { get; set; }
    public string? Loader { get; set; }
    public string? Version { get; set; }
    /// <summary>They made it with New pack (not a pack from Modrinth or a server pack).</summary>
    public bool Made { get; set; }
    public int ModCount { get; set; }
    public List<ProfileMod> Mods { get; set; } = new();
}

/// <summary>What a friend's PROFILE answer said, kept on disk so the profile still opens while they're offline.</summary>
public class FriendProfile
{
    public string? McName { get; set; }
    public string? AppVersion { get; set; }
    public List<ProfilePack> Packs { get; set; } = new();
    public List<ProfileMod> Favorites { get; set; } = new();
    public List<ProfileMod> Curated { get; set; } = new();
    /// <summary>Badges other friends gave them, as they report them.</summary>
    public List<Badge> Badges { get; set; } = new();
    /// <summary>When we got this answer (ISO time).</summary>
    public string? FetchedAt { get; set; }
}

/// <summary>A preset badge in the Give a badge picker.</summary>
public record BadgePreset(string Label, string Icon, string Color);

/// <summary>
/// Friend profiles (0.9.21). Each MCserver answers PROFILE on the coordination port with the
/// packs it shares with the asker (and their mods), its owner's favorite and curated mods, and
/// the badges friends gave them. Badges are given here and kept by the giver; the giver's
/// PROFILE answer hands the asker the badges given to them, so they show on both sides.
/// </summary>
public static partial class Profiles
{
    public const string DefaultIcon = "★";      // star
    public const string DefaultColor = "#8FA3BF";
    public const int MaxLabel = 24;
    public const int MaxBadgesPerFriend = 12;
    public const int MaxPicks = 50;
    const int MaxModsPerPack = 500;
    const int MaxModsTotal = 1500;
    const int MaxTitle = 80;

    public static readonly IReadOnlyList<BadgePreset> Presets = new[]
    {
        new BadgePreset("Co-creator", "★", "#2F8CFF"),   // star, glowing blue (0.9.27)
        new BadgePreset("Modder", "⚙", "#5AA9E6"),       // gear, blue
        new BadgePreset("Builder", "▣", "#6CCB5F"),      // block, green
        new BadgePreset("Host hero", "♛", "#A78BFA"),    // crown, purple
        new BadgePreset("OG", "✦", "#F08A4B"),           // spark, orange
    };

    /// <summary>
    /// Badges MCserver itself gives, so every copy shows them on that PC's name for everyone (0.9.23).
    /// Keyed by the PC's Tailscale name, like the friends list.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, Badge[]> Official = new Dictionary<string, Badge[]>
    {
        ["logspc"] = new[] { new Badge { Label = "Co-creator", Icon = "★", Color = "#2F8CFF", From = "MCserver" } },
    };

    public static IEnumerable<Badge> OfficialFor(string? pcName) =>
        Official.TryGetValue(Key(pcName), out var l) ? l : Array.Empty<Badge>();

    /// <summary>One of MCserver's own badges (the same one as in <see cref="Official"/>), not one a friend gave.</summary>
    public static bool IsOfficial(Badge? b) => b is not null && Official.Values.Any(l => l.Any(o => ReferenceEquals(o, b)));

    /// <summary>Two labels for the same badge: case, spaces and dashes don't count, and "Creator co" is "Co-creator".</summary>
    public static string Canon(string? label)
    {
        var s = new string((label ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return s == "creatorco" ? "cocreator" : s;
    }

    /// <summary>
    /// The badges shown on a friend's name: MCserver's own, then the ones I gave, then the ones others gave them
    /// (from their profile), each label once.
    /// </summary>
    public static List<(Badge badge, bool mine)> ShownFor(Settings s, string? friendPc, FriendProfile? profile, string? myPc)
    {
        var seen = new HashSet<string>();
        var list = new List<(Badge, bool)>();
        void Add(Badge b, bool mine) { if (seen.Add(Canon(b.Label))) list.Add((b, mine)); }
        foreach (var b in OfficialFor(friendPc)) Add(b, false);
        if (friendPc is not null) foreach (var b in GivenTo(s, friendPc)) Add(b, true);
        var me = Key(myPc);
        foreach (var b in profile?.Badges ?? new())
            if (b.FromPc is null || b.FromPc != me) Add(b, false);
        return list;
    }

    /// <summary>The badges on my own name: MCserver's own, then the ones friends gave me, each label once.</summary>
    public static List<Badge> MineShown(Settings s, string? myPc)
    {
        var seen = new HashSet<string>();
        return OfficialFor(myPc).Concat(AllReceived(s)).Where(b => seen.Add(Canon(b.Label))).ToList();
    }

    /// <summary>The key a friend is kept under: their PC's Tailscale name, which stays when they go offline.</summary>
    public static string Key(string? pcName) => (pcName ?? "").Trim().ToLowerInvariant();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] private static partial Regex ColorRx();

    /// <summary>A badge label as stored: trimmed, single-line, at most 24 characters. Null when nothing is left.</summary>
    public static string? CleanLabel(string? label)
    {
        if (label is null) return null;
        var s = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        s = Regex.Replace(s, @"\s+", " ");
        if (s.Length > MaxLabel) s = s[..MaxLabel].TrimEnd();
        return s.Length == 0 ? null : s;
    }

    static Badge? CleanBadge(Badge? b)
    {
        if (b is null || CleanLabel(b.Label) is not { } label) return null;
        var icon = (b.Icon ?? "").Trim();
        if (icon.Length is 0 or > 2 || icon.Any(char.IsControl)) icon = DefaultIcon;
        return new Badge
        {
            Label = label, Icon = icon,
            Color = b.Color is { } c && ColorRx().IsMatch(c) ? c : DefaultColor,
            From = CleanLabel(b.From), FromPc = b.FromPc is { } p ? Key(p) : null, Given = b.Given,
        };
    }

    // ------------------------------------------------------------------ badges I give

    public static List<Badge> GivenTo(Settings s, string friendPc) =>
        s.FriendBadges.TryGetValue(Key(friendPc), out var l) && l is not null ? l : new List<Badge>();

    /// <summary>Give a friend a badge. Returns why not, or null when it was given (or they already had it).</summary>
    public static string? Give(Settings s, string friendPc, string? label, string? icon = null, string? color = null)
    {
        var key = Key(friendPc);
        if (key.Length == 0) return "That friend has no name to keep it under.";
        if (CleanLabel(label) is not { } clean) return "Type a name for the badge.";
        var preset = Presets.FirstOrDefault(p => Canon(p.Label) == Canon(clean));
        var list = GivenTo(s, key).ToList();
        if (list.Any(b => Canon(b.Label) == Canon(clean))) return null;
        if (list.Count >= MaxBadgesPerFriend) return $"A friend can have up to {MaxBadgesPerFriend} badges from you. Take one off first.";
        list.Add(CleanBadge(new Badge
        {
            Label = preset?.Label ?? clean, Icon = icon ?? preset?.Icon ?? DefaultIcon, Color = color ?? preset?.Color ?? DefaultColor,
            Given = DateTimeOffset.UtcNow.ToString("o"),
        })!);
        s.FriendBadges[key] = list;
        return null;
    }

    public static bool Take(Settings s, string friendPc, string label)
    {
        var key = Key(friendPc);
        if (!s.FriendBadges.TryGetValue(key, out var list) || list is null) return false;
        var n = list.RemoveAll(b => b.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
        if (list.Count == 0) s.FriendBadges.Remove(key);
        return n > 0;
    }

    // ------------------------------------------------------------------ badges friends gave me

    /// <summary>Keep the badges a friend says they gave me. True when something changed.</summary>
    public static bool Receive(Settings s, string giverPc, string giverName, IEnumerable<Badge> badges)
    {
        var key = Key(giverPc);
        if (key.Length == 0) return false;
        var clean = badges.Select(CleanBadge).OfType<Badge>()
            .GroupBy(b => b.Label, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Take(MaxBadgesPerFriend)
            .Select(b => { b.From = CleanLabel(giverName) ?? key; b.FromPc = key; return b; })
            .ToList();
        s.ReceivedBadges.TryGetValue(key, out var had);
        static string Sig(IEnumerable<Badge>? l) => l is null ? "" : string.Join("|", l.Select(b => $"{b.Label}/{b.Icon}/{b.Color}/{b.From}"));
        if (Sig(had) == Sig(clean)) return false;
        if (clean.Count == 0) s.ReceivedBadges.Remove(key); else s.ReceivedBadges[key] = clean;
        return true;
    }

    public static List<Badge> AllReceived(Settings s) => s.ReceivedBadges.Values.Where(l => l is not null).SelectMany(l => l).ToList();

    // ------------------------------------------------------------------ my favorite and curated mods

    public static List<ProfileMod> Favorites(Settings s) => s.FavoriteMods;
    public static List<ProfileMod> Curated(Settings s) => s.CuratedMods;

    static bool Same(ProfileMod a, ProfileMod b) =>
        (a.ProjectId is not null && a.ProjectId == b.ProjectId) || a.Title.Equals(b.Title, StringComparison.OrdinalIgnoreCase);

    /// <summary>Add a mod to one of my lists. Returns why not, or null when it's on the list.</summary>
    public static string? AddPick(List<ProfileMod> list, ProfileMod mod)
    {
        var clean = CleanMod(mod);
        if (clean is null) return "That mod has no name.";
        if (list.Any(m => Same(m, clean))) return null;
        if (list.Count >= MaxPicks) return $"A list holds up to {MaxPicks} mods. Take one off first.";
        list.Add(clean);
        return null;
    }

    public static bool RemovePick(List<ProfileMod> list, ProfileMod mod) => list.RemoveAll(m => Same(m, mod)) > 0;

    public static bool HasPick(List<ProfileMod> list, ProfileMod mod) => list.Any(m => Same(m, mod));

    /// <summary>Only web pages on Modrinth or CurseForge are kept, so a profile can't send anyone elsewhere.</summary>
    public static string? SafePage(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
        var h = u.Host.ToLowerInvariant();
        return h is "modrinth.com" or "www.modrinth.com" or "curseforge.com" or "www.curseforge.com" ? u.ToString() : null;
    }

    /// <summary>Only https pictures from the mod sites' image hosts.</summary>
    public static string? SafeIcon(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
        var h = u.Host.ToLowerInvariant();
        return h == "cdn.modrinth.com" || h.EndsWith(".forgecdn.net") || h == "media.forgecdn.net" ? u.ToString() : null;
    }

    public static ProfileMod? CleanMod(ProfileMod? m)
    {
        if (m is null) return null;
        var title = (m.Title ?? "").Trim();
        title = new string(title.Where(c => !char.IsControl(c)).ToArray());
        if (title.Length == 0) return null;
        if (title.Length > MaxTitle) title = title[..MaxTitle];
        var id = m.ProjectId is { Length: > 0 and <= 40 } p && p.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? p : null;
        var source = m.Source is "modrinth" or "curseforge" or "file" ? m.Source : null;
        return new ProfileMod { Title = title, ProjectId = id, Icon = SafeIcon(m.Icon), Source = source, Url = SafePage(m.Url) ?? PageOf(id, source) };
    }

    /// <summary>The mod's page from its id: Modrinth only (CurseForge pages need the slug).</summary>
    public static string? PageOf(string? projectId, string? source) =>
        projectId is not null && source is null or "modrinth" ? $"https://modrinth.com/mod/{projectId}" : null;

    /// <summary>"sodium-fabric-0.6.0+mc1.21.1.jar" → "Sodium", for mods not described yet.</summary>
    public static string NameFromFile(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var words = new List<string>();
        foreach (var t in Regex.Split(stem, "[-_ +]"))
        {
            if (t.Length == 0) continue;
            if (char.IsDigit(t[0]) || Regex.IsMatch(t, "^(v\\d|mc\\d|fabric$|neoforge$|forge$|quilt$|universal$|all$)", RegexOptions.IgnoreCase)) break;
            words.Add(char.ToUpperInvariant(t[0]) + t[1..]);
        }
        return words.Count > 0 ? string.Join(" ", words) : stem;
    }

    /// <summary>Find a Modrinth mod from its page link or its slug (for curated mods, like ones they made).</summary>
    public static async Task<ProfileMod?> LookUpModrinthAsync(string text)
    {
        var t = text.Trim();
        var m = Regex.Match(t, @"^(?:https?://)?(?:www\.)?modrinth\.com/(?:mod|plugin|datapack|resourcepack|shader|project)/([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase);
        var slug = m.Success ? m.Groups[1].Value : Regex.IsMatch(t, "^[A-Za-z0-9_\\-]{2,64}$") ? t : null;
        if (slug is null) return null;
        try
        {
            var p = await Http.GetJsonAsync($"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(slug)}");
            return CleanMod(new ProfileMod
            {
                Title = (string?)p["title"] ?? slug, ProjectId = (string?)p["id"], Icon = (string?)p["icon_url"], Source = "modrinth",
                Url = $"https://modrinth.com/mod/{(string?)p["slug"] ?? slug}",
            });
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ the wire

    static JsonArray ModsJson(IEnumerable<ProfileMod> mods) => new(mods.Select(m => (JsonNode)new JsonObject
    {
        ["t"] = m.Title, ["p"] = m.ProjectId, ["i"] = m.Icon, ["s"] = m.Source, ["u"] = m.Url,
    }).ToArray());

    static List<ProfileMod> ParseMods(JsonNode? n, int max)
    {
        var list = new List<ProfileMod>();
        if (n is not JsonArray arr) return list;
        foreach (var x in arr)
        {
            if (list.Count >= max) break;
            if (x is not JsonObject o) continue;
            if (CleanMod(new ProfileMod { Title = Str(o["t"]) ?? "", ProjectId = Str(o["p"]), Icon = Str(o["i"]), Source = Str(o["s"]), Url = Str(o["u"]) }) is { } m)
                list.Add(m);
        }
        return list;
    }

    static JsonArray BadgesJson(IEnumerable<Badge> badges) => new(badges.Select(b => (JsonNode)new JsonObject
    {
        ["label"] = b.Label, ["icon"] = b.Icon, ["color"] = b.Color, ["from"] = b.From, ["fromPc"] = b.FromPc,
    }).ToArray());

    public static List<Badge> ParseBadges(JsonNode? n)
    {
        var list = new List<Badge>();
        if (n is not JsonArray arr) return list;
        foreach (var x in arr)
        {
            if (list.Count >= 60) break;
            if (x is JsonObject o && CleanBadge(new Badge { Label = Str(o["label"]) ?? "", Icon = Str(o["icon"]) ?? DefaultIcon, Color = Str(o["color"]) ?? DefaultColor, From = Str(o["from"]), FromPc = Str(o["fromPc"]) }) is { } b)
                list.Add(b);
        }
        return list;
    }

    /// <summary>
    /// My PROFILE answer for one asker: the packs they may see (with their mods), my picks,
    /// the badges friends gave me, and (badgesForYou) the badges I gave the asker.
    /// </summary>
    public static JsonObject BuildAnswer(Settings s, IEnumerable<ProfilePack> sharedPacks, string? askerPc)
    {
        var total = 0;
        var packs = new JsonArray();
        foreach (var p in sharedPacks)
        {
            var mods = p.Mods.Take(Math.Max(0, Math.Min(MaxModsPerPack, MaxModsTotal - total))).ToList();
            total += mods.Count;
            packs.Add(new JsonObject
            {
                ["slug"] = p.Slug, ["title"] = p.Title, ["mcVersion"] = p.McVersion, ["loader"] = p.Loader, ["version"] = p.Version,
                ["made"] = p.Made, ["modCount"] = p.ModCount, ["mods"] = ModsJson(mods),
            });
        }
        var o = new JsonObject
        {
            ["type"] = "PROFILE_RESP",
            ["app"] = "MCserver",
            ["version"] = AppInfo.Version,
            ["mcName"] = s.MinecraftName,
            ["packs"] = packs,
            ["favorites"] = ModsJson(s.FavoriteMods.Take(MaxPicks)),
            ["curated"] = ModsJson(s.CuratedMods.Take(MaxPicks)),
            ["badges"] = BadgesJson(AllReceived(s)),
        };
        if (askerPc is not null) o["badgesForYou"] = BadgesJson(GivenTo(s, askerPc));
        return o;
    }

    /// <summary>Read a PROFILE answer. Null when it isn't one (an older MCserver answers ERROR).</summary>
    public static (FriendProfile profile, List<Badge> forMe)? ParseAnswer(JsonNode? n)
    {
        if (n is not JsonObject o || Str(o["type"]) != "PROFILE_RESP") return null;
        var prof = new FriendProfile
        {
            McName = Str(o["mcName"]) is { Length: > 0 and <= 32 } mc ? mc : null,
            AppVersion = Str(o["version"]) is { Length: <= 20 } v ? v : null,
            Favorites = ParseMods(o["favorites"], MaxPicks),
            Curated = ParseMods(o["curated"], MaxPicks),
            Badges = ParseBadges(o["badges"]),
            FetchedAt = DateTimeOffset.UtcNow.ToString("o"),
        };
        var total = 0;
        if (o["packs"] is JsonArray packs)
            foreach (var x in packs.Take(60))
            {
                if (x is not JsonObject po || Str(po["slug"]) is not { } slug || !SafePath.IsSafeSlug(slug)) continue;
                var mods = ParseMods(po["mods"], Math.Max(0, Math.Min(MaxModsPerPack, MaxModsTotal - total)));
                total += mods.Count;
                int count = 0;
                try { count = (int?)po["modCount"] ?? mods.Count; } catch { count = mods.Count; }
                prof.Packs.Add(new ProfilePack
                {
                    Slug = slug, Title = Short(Str(po["title"])) ?? slug, McVersion = Short(Str(po["mcVersion"])), Loader = Short(Str(po["loader"])),
                    Version = Short(Str(po["version"])), Made = Bool(po["made"]), ModCount = Math.Clamp(count, 0, 100_000), Mods = mods,
                });
            }
        return (prof, ParseBadges(o["badgesForYou"]));
    }

    static string? Short(string? s) => s is null ? null : s.Length > MaxTitle ? s[..MaxTitle] : s;
    static string? Str(JsonNode? n) { try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; } catch { return null; } }
    static bool Bool(JsonNode? n) { try { return n is JsonValue v && v.TryGetValue<bool>(out var b) && b; } catch { return false; } }

    /// <summary>All of a friend's mods across their packs, each once, A to Z.</summary>
    public static List<ProfileMod> AllMods(FriendProfile p) =>
        p.Packs.SelectMany(x => x.Mods)
            .GroupBy(m => m.ProjectId ?? m.Title.ToLowerInvariant())
            .Select(g => g.First())
            .OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList();

    // ------------------------------------------------------------------ friends' profiles on disk

    static string ProfilesDir => Path.Combine(Paths.Data, "friends");

    static string FileFor(string friendPc)
    {
        var safe = new string(Key(friendPc).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('.');
        return Path.Combine(ProfilesDir, (safe.Length == 0 ? "friend" : safe) + ".json");
    }

    public static void SaveFriend(string friendPc, FriendProfile p)
    {
        try
        {
            Directory.CreateDirectory(ProfilesDir);
            File.WriteAllText(FileFor(friendPc), JsonSerializer.Serialize(p, Http.JsonOpts));
        }
        catch { }
    }

    public static FriendProfile? LoadFriend(string friendPc)
    {
        try
        {
            var f = FileFor(friendPc);
            return File.Exists(f) ? JsonSerializer.Deserialize<FriendProfile>(File.ReadAllText(f), Http.JsonOpts) : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// The mods in my packs, with names and pictures, for my PROFILE answer and my own picks.
/// Listing a pack's jars is quick; naming them asks Modrinth once per pack change, in the
/// background, and is kept on disk (profile-mods.json).
/// </summary>
public class PackModNames
{
    public class Entry { public string Key { get; set; } = ""; public List<ProfileMod> Mods { get; set; } = new(); public bool Described { get; set; } }

    readonly Dictionary<string, Entry> _bySlug;
    readonly HashSet<string> _describing = new();
    readonly object _lock = new();
    static string FilePath => Path.Combine(Paths.Data, "profile-mods.json");

    /// <summary>How a pack's mods get named (tests replace it).</summary>
    public Func<InstalledPack, List<ModEntry>, Task> Describe { get; set; } = ModBrowser.DescribeAsync;

    public PackModNames()
    {
        try { _bySlug = File.Exists(FilePath) ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath), Http.JsonOpts) ?? new() : new(); }
        catch { _bySlug = new(); }
    }

    /// <summary>Changes when the pack is updated or a mod is added or removed. Stable across restarts (unlike string.GetHashCode).</summary>
    static string KeyOf(InstalledPack pack, List<ModEntry> mods)
    {
        ulong h = 14695981039346656037UL;
        foreach (var c in string.Join("\n", mods.Select(m => m.Path))) { h ^= c; h *= 1099511628211UL; }
        return $"{pack.Meta?.InstalledAt}|{mods.Count}|{h:x16}";
    }

    static ProfileMod FromEntry(ModEntry m) => Profiles.CleanMod(new ProfileMod
    {
        Title = m.Title == m.FileName ? Profiles.NameFromFile(m.FileName) : m.Title,
        ProjectId = m.Source == "curseforge" ? m.CurseForgeId : m.ProjectId,
        Icon = m.Icon,
        Source = m.Source == "curseforge" ? "curseforge" : m.ProjectId is not null ? "modrinth" : "file",
    }) ?? new ProfileMod { Title = m.FileName, Source = "file" };

    /// <summary>The pack's mods as named so far. Starts naming them in the background when the pack changed.</summary>
    public List<ProfileMod> ModsOf(InstalledPack pack)
    {
        List<ModEntry> mods;
        try { mods = ModBrowser.ListMods(pack); } catch { return new(); }
        var key = KeyOf(pack, mods);
        lock (_lock)
        {
            if (_bySlug.TryGetValue(pack.Slug, out var e) && e.Key == key && e.Described) return e.Mods;
            if (e is null || e.Key != key)
                _bySlug[pack.Slug] = e = new Entry { Key = key, Mods = mods.Select(FromEntry).OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList() };
            if (_describing.Add(pack.Slug)) _ = DescribeAsync(pack, mods, key);
            return e.Mods;
        }
    }

    /// <summary>Name the pack's mods now (waits for Modrinth).</summary>
    public async Task<List<ProfileMod>> ModsOfAsync(InstalledPack pack)
    {
        var first = ModsOf(pack);
        Task? t;
        lock (_lock) t = _running.TryGetValue(pack.Slug, out var r) ? r : null;
        if (t is not null) { try { await t; } catch { } return ModsOf(pack); }
        return first;
    }

    readonly Dictionary<string, Task> _running = new();

    Task DescribeAsync(InstalledPack pack, List<ModEntry> mods, string key)
    {
        var t = Task.Run(async () =>
        {
            try
            {
                try { await Describe(pack, mods); } catch { }
                var named = mods.Select(FromEntry).OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList();
                lock (_lock)
                {
                    if (_bySlug.TryGetValue(pack.Slug, out var e) && e.Key == key) { e.Mods = named; e.Described = true; }
                    Save();
                }
            }
            finally { lock (_lock) { _describing.Remove(pack.Slug); _running.Remove(pack.Slug); } }
        });
        lock (_lock) _running[pack.Slug] = t;
        return t;
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            // Forget packs that are gone.
            var have = Packs.ListInstalled().Select(p => p.Slug).ToHashSet();
            foreach (var gone in _bySlug.Keys.Where(k => !have.Contains(k)).ToList()) _bySlug.Remove(gone);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_bySlug, Http.JsonOpts));
        }
        catch { }
    }
}
