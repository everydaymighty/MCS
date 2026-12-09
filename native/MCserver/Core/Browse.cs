using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>A modpack found on Modrinth (FM's pack browser).</summary>
public record PackHit(string Id, string Slug, string Title, string Description, long Downloads, long Follows, string? Icon,
    string? McVersion, string? Loader, List<string> Categories, List<string> Gallery);

/// <summary>A shader pack (or any other project) found on Modrinth.</summary>
public record ProjectHit(string Id, string Slug, string Title, string Description, long Downloads, long Follows, string? Icon,
    List<string> Categories, List<string> Gallery, string? Updated, string? Author);

/// <summary>
/// 0.9.9: browsing for FM's Minecraft tab. Popular modpacks (and search), shader packs for a pack, and one
/// project's details for the side panel (Modrinth or CurseForge). Images only ever come from Modrinth's or
/// CurseForge's own image hosts; anything else is dropped.
/// </summary>
public static partial class Browse
{
    const string Api = "https://api.modrinth.com/v2";
    public const int PageSize = 20;
    public const int GalleryMax = 6;
    public const int BodyMax = 60000;

    // ------------------------------------------------------------------ images

    static readonly string[] ImageHosts = { "cdn.modrinth.com", "media.forgecdn.net" };

    /// <summary>The url when it's an https image on Modrinth's or CurseForge's image host, else null.</summary>
    public static string? SafeImage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo)
        && ImageHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase) ? u.AbsoluteUri : null;

    /// <summary>Up to six safe image urls, featured first, no repeats.</summary>
    public static List<string> Gallery(IEnumerable<string?> urls, string? featured = null)
    {
        var list = new List<string>();
        foreach (var u in (featured is null ? urls : urls.Prepend(featured)))
            if (SafeImage(u) is { } s && !list.Contains(s)) { list.Add(s); if (list.Count == GalleryMax) break; }
        return list;
    }

    /// <summary>A Modrinth search hit's gallery: "featured_gallery" first, then "gallery".</summary>
    public static List<string> HitGallery(JsonNode h) =>
        Gallery((h["gallery"] as JsonArray ?? new JsonArray()).Select(x => x is JsonValue ? (string?)x : null), h["featured_gallery"] is JsonValue f ? (string?)f : null);

    // ------------------------------------------------------------------ versions and loaders

    [GeneratedRegex(@"^\d+(\.\d+)+$")]
    private static partial Regex ReleaseVersion();

    static int[] Parts(string v) => v.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();

    /// <summary>Compares release versions part by part (1.21.10 is newer than 1.21.2, 26.1 newer than 1.21.11).</summary>
    public static int CompareVersions(string a, string b)
    {
        var x = Parts(a); var y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>Releases only (no snapshots or release candidates), oldest first.</summary>
    public static List<string> Releases(IEnumerable<string?> versions) =>
        versions.OfType<string>().Where(v => ReleaseVersion().IsMatch(v)).Distinct().OrderBy(v => v, Comparer<string>.Create(CompareVersions)).ToList();

    /// <summary>The newest game version in the list (a release if there is one).</summary>
    public static string? NewestVersion(IEnumerable<string?> versions)
    {
        var all = versions.OfType<string>().ToList();
        return Releases(all).LastOrDefault() ?? all.LastOrDefault();
    }

    static readonly string[] Loaders = { "fabric", "neoforge", "forge", "quilt" };
    static readonly HashSet<string> NotCategories = new() { "fabric", "forge", "neoforge", "quilt", "liteloader", "modloader", "rift", "minecraft", "datapack", "iris", "optifine", "canvas", "vanilla", "cursed" };

    /// <summary>The pack's loader from its categories (fabric, neoforge, forge or quilt), or null.</summary>
    public static string? LoaderOf(IEnumerable<string?> categories)
    {
        var cats = categories.OfType<string>().ToList();
        return Loaders.FirstOrDefault(cats.Contains);
    }

    /// <summary>Categories without loaders and shader loaders.</summary>
    public static List<string> PlainCategories(IEnumerable<string?> categories) =>
        categories.OfType<string>().Where(c => !NotCategories.Contains(c)).Distinct().ToList();

    static List<string> Strings(JsonNode? arr) => (arr as JsonArray ?? new JsonArray()).Select(x => x is JsonValue ? (string?)x : null).OfType<string>().ToList();

    // ------------------------------------------------------------------ categories (tags)

    static readonly Dictionary<string, List<ModCategory>> _tags = new();
    static readonly SemaphoreSlim _tagLock = new(1, 1);

    /// <summary>Modrinth's categories for a project type ("modpack", "shader"), from /tag/category, cached once it answers.
    /// Modpacks: the "categories" header only. Shaders: "categories" and "features" (shadows, bloom…).</summary>
    public static async Task<List<ModCategory>> CategoriesAsync(string projectType)
    {
        if (_tags.TryGetValue(projectType, out var hit)) return hit;
        await _tagLock.WaitAsync();
        try
        {
            if (_tags.TryGetValue(projectType, out hit)) return hit;
            var tags = (await Http.GetJsonAsync($"{Api}/tag/category")).AsArray();
            foreach (var t in new[] { "modpack", "shader" }) _tags[t] = CategoriesFromTags(tags, t);
            return _tags.GetValueOrDefault(projectType) ?? new();
        }
        catch { return new(); }
        finally { _tagLock.Release(); }
    }

    public static List<ModCategory> CategoriesFromTags(JsonArray tags, string projectType)
    {
        var headers = projectType == "shader" ? new[] { "categories", "features" } : new[] { "categories" };
        return tags.OfType<JsonObject>()
            .Where(t => (string?)t["project_type"] == projectType && headers.Contains((string?)t["header"]) && (string?)t["name"] is { Length: > 0 } n && !NotCategories.Contains(n))
            .Select(t => (header: Array.IndexOf(headers, (string?)t["header"]), name: (string)t["name"]!))
            .DistinctBy(t => t.name)
            .OrderBy(t => t.header).ThenBy(t => t.name, StringComparer.Ordinal)
            .Select(t => new ModCategory(t.name, Nice(t.name))).ToList();
    }

    static string Nice(string id) => id switch
    {
        "kitchen-sink" => "Kitchen sink", "pbr" => "PBR", "colored-lighting" => "Colored lighting", "path-tracing" => "Path tracing",
        "semi-realistic" => "Semi-realistic", "vanilla-like" => "Vanilla-like",
        _ => ModBrowser.NiceName(id),
    };

    /// <summary>A category id that looks right (and is one Modrinth knows, when its list is loaded); null for none. False when it's bad.</summary>
    public static bool CheckCategory(string? id, IReadOnlyList<ModCategory> known, out string? category)
    {
        category = null;
        if (string.IsNullOrWhiteSpace(id)) return true;
        id = id.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(id, "^[a-z0-9-]{1,40}$")) return false;
        if (known.Count > 0 && known.All(c => c.Id != id)) return false;
        category = id;
        return true;
    }

    // ------------------------------------------------------------------ search urls

    public static string SearchUrl(JsonArray facets, string query, string? sort, int offset, int limit = PageSize) =>
        $"{Api}/search?query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(facets.ToJsonString())}"
        + $"&limit={limit}&offset={Math.Max(0, offset)}&index={ModBrowser.ResolveSort(sort, query)}";

    public static JsonArray PackFacets(string? category)
    {
        var f = new JsonArray { new JsonArray("project_type:modpack") };
        if (category is not null) f.Add(new JsonArray("categories:" + category));
        return f;
    }

    /// <summary>Shader facets: shader packs for this Minecraft version and shader loader (iris or optifine), in a category if any.</summary>
    public static JsonArray ShaderFacets(string? mcVersion, string shaderLoader, string? category)
    {
        var f = new JsonArray { new JsonArray("project_type:shader") };
        if (!string.IsNullOrEmpty(mcVersion)) f.Add(new JsonArray("versions:" + mcVersion));
        f.Add(new JsonArray("categories:" + shaderLoader));
        if (category is not null) f.Add(new JsonArray("categories:" + category));
        return f;
    }

    /// <summary>Shader packs run through Iris (Oculus is Iris for Forge) or OptiFine; search Iris ones unless only OptiFine is there.</summary>
    public static string ShaderSearchLoader(string? packShaderLoader) => packShaderLoader == "optifine" ? "optifine" : "iris";

    static bool More(JsonNode data, int offset, int count) =>
        (int?)data["total_hits"] is int total ? offset + count < total : count >= PageSize;

    // ------------------------------------------------------------------ modpacks

    public static async Task<(List<PackHit> hits, bool more)> SearchPacksAsync(string query, int offset, string? sort, string? category)
    {
        var data = await Http.GetJsonAsync(SearchUrl(PackFacets(category), query, sort, offset));
        var hits = (data["hits"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(ParsePackHit).ToList();
        return (hits, More(data, offset, hits.Count));
    }

    internal static PackHit ParsePackHit(JsonObject h)
    {
        var cats = Strings(h["categories"]);
        var shown = Strings(h["display_categories"]);
        return new PackHit((string?)h["project_id"] ?? "", (string?)h["slug"] ?? "", (string?)h["title"] ?? "", (string?)h["description"] ?? "",
            (long?)h["downloads"] ?? 0, (long?)h["follows"] ?? 0, SafeImage((string?)h["icon_url"]),
            NewestVersion(Strings(h["versions"])), LoaderOf(cats), PlainCategories(shown.Count > 0 ? shown : cats), HitGallery(h));
    }

    // ------------------------------------------------------------------ shader packs

    public static async Task<(List<ProjectHit> hits, bool more)> SearchShadersAsync(string? mcVersion, string shaderLoader, string query, int offset, string? sort, string? category)
    {
        var data = await Http.GetJsonAsync(SearchUrl(ShaderFacets(mcVersion, shaderLoader, category), query, sort, offset));
        var hits = (data["hits"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(ParseProjectHit).ToList();
        return (hits, More(data, offset, hits.Count));
    }

    internal static ProjectHit ParseProjectHit(JsonObject h)
    {
        var cats = Strings(h["display_categories"]);
        if (cats.Count == 0) cats = Strings(h["categories"]);
        return new ProjectHit((string?)h["project_id"] ?? "", (string?)h["slug"] ?? "", (string?)h["title"] ?? "", (string?)h["description"] ?? "",
            (long?)h["downloads"] ?? 0, (long?)h["follows"] ?? 0, SafeImage((string?)h["icon_url"]), PlainCategories(cats), HitGallery(h),
            (string?)h["date_modified"], (string?)h["author"]);
    }

    // ------------------------------------------------------------------ one project's details

    static readonly Dictionary<string, (DateTimeOffset at, JsonObject reply)> _projects = new();
    public static readonly TimeSpan ProjectCacheFor = TimeSpan.FromMinutes(10);

    public static bool IsProjectId(string? id, string source) =>
        id is { Length: > 0 and <= 64 } && (source == "curseforge" ? Regex.IsMatch(id, @"^\d{1,12}$") : Regex.IsMatch(id, "^[A-Za-z0-9_.-]+$"));

    /// <summary>One project's details for FM's side panel. With a pack, also whether it has a version that fits it.</summary>
    public static async Task<JsonObject> ProjectAsync(string id, string source, InstalledPack? pack)
    {
        var key = $"{source}|{id}|{pack?.Slug}|{pack?.Meta?.McVersion}|{pack?.Meta?.Loader}";
        lock (_projects)
            if (_projects.TryGetValue(key, out var c) && DateTimeOffset.UtcNow - c.at < ProjectCacheFor) return (JsonObject)c.reply.DeepClone();
        var reply = source == "curseforge" ? await CurseForgeProjectAsync(id, pack) : await ModrinthProjectAsync(id, pack);
        lock (_projects)
        {
            if (_projects.Count > 300) _projects.Clear();
            _projects[key] = (DateTimeOffset.UtcNow, reply);
        }
        return (JsonObject)reply.DeepClone();
    }

    static string? Https(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" ? u.AbsoluteUri : null;

    static string Cap(string s) => s.Length > BodyMax ? s[..BodyMax] : s;

    static async Task<JsonObject> ModrinthProjectAsync(string id, InstalledPack? pack)
    {
        var p = await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(id)}");
        var pid = (string?)p["id"] ?? id;
        var type = (string?)p["project_type"] ?? "mod";
        var reply = ParseModrinthProject(p.AsObject());

        string? author = null;
        try
        {
            if ((string?)p["organization"] is { Length: > 0 } org)
                author = (string?)(await Http.GetJsonAsync($"{Api}/organization/{Uri.EscapeDataString(org)}"))["name"];
            if (author is null)
            {
                var members = (await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(pid)}/members")).AsArray().OfType<JsonObject>().ToList();
                var owner = members.FirstOrDefault(m => (bool?)m["is_owner"] == true) ?? members.FirstOrDefault(m => (string?)m["role"] == "Owner") ?? members.FirstOrDefault();
                author = (string?)owner?["user"]?["username"];
            }
        }
        catch { }
        reply["author"] = author;

        if (pack?.Meta is { McVersion: { } mc } meta)
        {
            bool? fits = null;
            try
            {
                var loaders = type switch
                {
                    "shader" => new List<string> { ShaderSearchLoader(Shaders.LoaderIn(pack)) },
                    "resourcepack" => new List<string> { "minecraft" },
                    "mod" => ModBrowser.LoadersFor(pack),
                    _ => new List<string> { meta.Loader ?? "fabric" },
                };
                var url = $"{Api}/project/{Uri.EscapeDataString(pid)}/version?game_versions={Uri.EscapeDataString(new JsonArray(JsonValue.Create(mc)).ToJsonString())}"
                    + $"&loaders={Uri.EscapeDataString(new JsonArray(loaders.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()).ToJsonString())}";
                fits = (await Http.GetJsonAsync(url)).AsArray().Count > 0;
            }
            catch { }
            reply["fits"] = fits;
        }
        return reply;
    }

    internal static JsonObject ParseModrinthProject(JsonObject p)
    {
        var slug = (string?)p["slug"] ?? "";
        var type = (string?)p["project_type"] ?? "mod";
        var gallery = (p["gallery"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .OrderByDescending(g => (bool?)g["featured"] == true).ThenBy(g => (long?)g["ordering"] ?? 0)
            .Select(g => (url: SafeImage((string?)g["raw_url"]) ?? SafeImage((string?)g["url"]), g))
            .Where(x => x.url is not null).DistinctBy(x => x.url).Take(GalleryMax)
            .Select(x => (JsonNode)new JsonObject { ["url"] = x.url, ["title"] = (string?)x.g["title"], ["description"] = (string?)x.g["description"] }).ToArray();
        var license = p["license"] as JsonObject;
        var cats = Strings(p["categories"]).Concat(Strings(p["additional_categories"]));
        return new JsonObject
        {
            ["ok"] = true,
            ["source"] = "modrinth",
            ["id"] = (string?)p["id"],
            ["slug"] = slug,
            ["projectType"] = type,
            ["title"] = (string?)p["title"],
            ["description"] = (string?)p["description"],
            ["body"] = Cap((string?)p["body"] ?? ""),
            ["icon"] = SafeImage((string?)p["icon_url"]),
            ["gallery"] = new JsonArray(gallery),
            ["downloads"] = (long?)p["downloads"] ?? 0,
            ["follows"] = (long?)p["followers"] ?? 0,
            ["categories"] = new JsonArray(PlainCategories(cats).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["loaders"] = new JsonArray(Strings(p["loaders"]).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["license"] = license is null ? null : new JsonObject
            {
                ["id"] = (string?)license["id"], ["name"] = (string?)license["name"] is { Length: > 0 } ln ? ln : (string?)license["id"], ["url"] = Https((string?)license["url"]),
            },
            ["updated"] = (string?)p["updated"],
            ["published"] = (string?)p["published"],
            ["author"] = null,
            ["links"] = new JsonObject
            {
                ["page"] = slug.Length > 0 ? $"https://modrinth.com/{type}/{Uri.EscapeDataString(slug)}" : null,
                ["source"] = Https((string?)p["source_url"]),
                ["issues"] = Https((string?)p["issues_url"]),
                ["wiki"] = Https((string?)p["wiki_url"]),
                ["discord"] = Https((string?)p["discord_url"]),
            },
            ["clientSide"] = (string?)p["client_side"],
            ["serverSide"] = (string?)p["server_side"],
            ["gameVersions"] = new JsonArray(Releases(Strings(p["game_versions"])).TakeLast(8).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
        };
    }

    /// <summary>CurseForge's class ids: mods 6, modpacks 4471, resource packs 12, shaders 6552.</summary>
    static string CurseForgeType(int? classId) => classId switch { 4471 => "modpack", 12 => "resourcepack", 6552 => "shader", _ => "mod" };

    static async Task<JsonObject> CurseForgeProjectAsync(string id, InstalledPack? pack)
    {
        var d = (await CurseForge.GetAsync($"/v1/mods/{id}"))["data"] as JsonObject ?? throw new InvalidOperationException("CurseForge doesn't know that project.");
        string? html = null;
        try { html = (string?)(await CurseForge.GetAsync($"/v1/mods/{id}/description"))["data"]; } catch { }
        var reply = ParseCurseForgeProject(d, html);
        if (pack?.Meta is { McVersion: { } mc } meta)
        {
            var types = ModBrowser.LoadersFor(pack).Select(CurseForge.LoaderType).OfType<int>().ToHashSet();
            var files = (d["latestFilesIndexes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            reply["fits"] = files.Any(f => (string?)f["gameVersion"] == mc && ((int?)f["modLoader"] is not int t || t == 0 || types.Contains(t)));
        }
        return reply;
    }

    internal static JsonObject ParseCurseForgeProject(JsonObject d, string? html)
    {
        var shots = (d["screenshots"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(s => (url: SafeImage((string?)s["url"]) ?? SafeImage((string?)s["thumbnailUrl"]), s))
            .Where(x => x.url is not null).DistinctBy(x => x.url).Take(GalleryMax)
            .Select(x => (JsonNode)new JsonObject { ["url"] = x.url, ["title"] = (string?)x.s["title"], ["description"] = (string?)x.s["description"] }).ToArray();
        var links = d["links"] as JsonObject;
        var versions = (d["latestFilesIndexes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(f => (string?)f["gameVersion"]);
        var summary = (string?)d["summary"] ?? "";
        var body = html is { Length: > 0 } ? HtmlToText(html) : summary;
        return new JsonObject
        {
            ["ok"] = true,
            ["source"] = "curseforge",
            ["id"] = ((long?)d["id"] ?? 0).ToString(),
            ["slug"] = (string?)d["slug"],
            ["projectType"] = CurseForgeType((int?)d["classId"]),
            ["title"] = (string?)d["name"],
            ["description"] = summary,
            ["body"] = Cap(body),
            ["icon"] = SafeImage((string?)d["logo"]?["thumbnailUrl"]),
            ["gallery"] = new JsonArray(shots),
            ["downloads"] = (long?)d["downloadCount"] ?? 0,
            ["follows"] = (long?)d["thumbsUpCount"],
            ["categories"] = new JsonArray((d["categories"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(c => (string?)c["name"]).OfType<string>().Distinct().Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["license"] = null,
            ["updated"] = (string?)d["dateModified"],
            ["published"] = (string?)d["dateReleased"] ?? (string?)d["dateCreated"],
            ["author"] = (string?)(d["authors"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["name"],
            ["links"] = new JsonObject
            {
                ["page"] = Https((string?)links?["websiteUrl"]),
                ["source"] = Https((string?)links?["sourceUrl"]),
                ["issues"] = Https((string?)links?["issuesUrl"]),
                ["wiki"] = Https((string?)links?["wikiUrl"]),
                ["discord"] = null,
            },
            ["clientSide"] = null,
            ["serverSide"] = null,
            ["gameVersions"] = new JsonArray(Releases(versions).TakeLast(8).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
        };
    }

    // ------------------------------------------------------------------ CurseForge's HTML to plain text

    [GeneratedRegex(@"<(script|style|iframe|noscript)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Blocks();
    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comments();
    [GeneratedRegex(@"<h([1-6])\b[^>]*>(.*?)</h\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Headings();
    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Links();
    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItem();
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex Br();
    [GeneratedRegex(@"</?(p|div|ul|ol|table|tr|blockquote|section|article|hr|pre|center)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();
    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex AnyTag();

    static string Inline(string html) => Regex.Replace(WebUtility.HtmlDecode(AnyTag().Replace(html, "")), @"\s+", " ").Trim();

    /// <summary>CurseForge's HTML description as plain markdown-ish text: paragraphs, headings as #, list items as -,
    /// links as [text](url) (http/https only). Every other tag is dropped.</summary>
    public static string HtmlToText(string html)
    {
        var s = Comments().Replace(html ?? "", "");
        s = Blocks().Replace(s, "");
        s = Headings().Replace(s, m => $"\n\n{new string('#', int.Parse(m.Groups[1].Value))} {Inline(m.Groups[2].Value)}\n\n");
        s = Links().Replace(s, m =>
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).Trim();
            var text = Inline(m.Groups[4].Value);
            var ok = Uri.TryCreate(href, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http");
            if (!ok) return text;
            var url = u!.AbsoluteUri.Replace(")", "%29").Replace(" ", "%20");
            return text.Length == 0 ? "" : $"[{text.Replace("[", "(").Replace("]", ")")}]({url})";
        });
        s = ListItem().Replace(s, "\n- ");
        s = Br().Replace(s, "\n");
        s = BlockTags().Replace(s, "\n\n");
        s = AnyTag().Replace(s, "");
        s = WebUtility.HtmlDecode(s).Replace(' ', ' ').Replace("\r", "");
        var lines = s.Split('\n').Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim());
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var l in lines)
        {
            if (l.Length == 0 || l == "-") { blank++; continue; }
            if (sb.Length > 0) sb.Append(blank > 0 && !(l.StartsWith("- ") && PrevIsItem(sb)) ? "\n\n" : "\n");
            sb.Append(l);
            blank = 0;
        }
        return sb.ToString();
    }

    static bool PrevIsItem(StringBuilder sb)
    {
        var text = sb.ToString();
        var last = text.LastIndexOf('\n');
        return text[(last + 1)..].StartsWith("- ");
    }
}
