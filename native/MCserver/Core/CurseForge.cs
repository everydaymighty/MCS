using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>CurseForge is switched off or not set up yet (the praeco.site proxy answered 503).</summary>
public class CurseForgeUnavailableException(string message) : Exception(message);

/// <summary>The mod's author blocks downloads from other apps: it can only be got on the website.</summary>
public class CurseForgeBlockedException(string title, string? url)
    : Exception($"{title}'s author blocks downloads from other apps, so MCserver can't add it. Get it on CurseForge instead.")
{
    public string Title { get; } = title;
    public string? Url { get; } = url;
}

/// <summary>
/// CurseForge as a second mod source. All API calls go through praeco.site's proxy (the API key lives there,
/// never in the app): GET only, the same paths and JSON as api.curseforge.com. Files download straight from
/// CurseForge's CDN. Mods added from here are recorded with their CurseForge mod and file ids.
/// </summary>
public static class CurseForge
{
    public const int GameId = 432, ModsClassId = 6;
    public const string DefaultProxy = "https://praeco.site/api/curseforge";
    /// <summary>Base of the proxy; paths like /v1/mods/search go after it.</summary>
    public static string ProxyBase { get; set; } = DefaultProxy;
    public const string NotSetUp = "CurseForge isn't set up yet.";

    /// <summary>Why CurseForge can't be used right now (the proxy's 503 text), or null when it can (or hasn't been tried).</summary>
    public static string? Unavailable { get; private set; }
    public static bool Available => Unavailable is null;

    /// <summary>Fetch a proxy path (e.g. "/v1/categories?gameId=432") as JSON. Tests swap this for a fake.</summary>
    public static Func<string, Task<JsonNode>> Get { get; set; } = GetFromProxyAsync;

    static async Task<JsonNode> GetFromProxyAsync(string path)
    {
        using var res = await Http.Client.GetAsync(ProxyBase.TrimEnd('/') + path);
        var text = await res.Content.ReadAsStringAsync();
        if ((int)res.StatusCode == 503)
        {
            string? msg = null;
            try { msg = (string?)JsonNode.Parse(text)?["error"]; } catch { }
            throw new CurseForgeUnavailableException(string.IsNullOrWhiteSpace(msg) ? NotSetUp : msg!);
        }
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"CurseForge answered {(int)res.StatusCode}.");
        return JsonNode.Parse(text) ?? throw new HttpRequestException("CurseForge sent nothing back.");
    }

    /// <summary>Call the proxy, keeping track of whether CurseForge is available.</summary>
    static async Task<JsonNode> CallAsync(string path)
    {
        try
        {
            var r = await Get(path);
            Unavailable = null;
            return r;
        }
        catch (CurseForgeUnavailableException e) { Unavailable = e.Message; throw; }
    }

    /// <summary>A GET through the proxy (paths only made from checked ids), keeping track of availability.</summary>
    public static Task<JsonNode> GetAsync(string path) => CallAsync(path);

    /// <summary>For tests: forget the availability state and the cached categories.</summary>
    internal static void Reset() { Unavailable = null; _categories = null; }

    // ------------------------------------------------------------------ mapping

    /// <summary>CurseForge modLoaderType for a loader name: Forge 1, Fabric 4, Quilt 5, NeoForge 6.</summary>
    public static int? LoaderType(string? loader) => loader?.ToLowerInvariant() switch
    {
        "forge" => 1, "fabric" => 4, "quilt" => 5, "neoforge" => 6, _ => null,
    };

    static string? LoaderName(int type) => type switch { 1 => "forge", 4 => "fabric", 5 => "quilt", 6 => "neoforge", _ => null };

    /// <summary>CurseForge sortField for our sort ids. Relevance has none (CurseForge orders by match).
    /// Popularity 2, LastUpdated 3, TotalDownloads 6, ReleasedDate 11; "Most followed" uses total downloads (CurseForge has no follows).</summary>
    public static int? SortField(string sort) => sort switch
    {
        "downloads" => 2, "updated" => 3, "newest" => 11, "follows" => 6, _ => null,
    };

    /// <summary>Which CurseForge categories each chip means, best first (matched by slug or name, letters only).</summary>
    static readonly Dictionary<string, string[]> CategoryWords = new()
    {
        ["optimization"] = new[] { "performance", "optimization" },
        ["utility"] = new[] { "utilityqol", "utility" },
        ["adventure"] = new[] { "adventurerpg", "adventure" },
        ["technology"] = new[] { "technology" },
        ["magic"] = new[] { "magic" },
        ["decoration"] = new[] { "decoration", "cosmetic" },
        ["storage"] = new[] { "storage" },
        ["food"] = new[] { "mcfood", "food" },
        ["worldgen"] = new[] { "worldgen" },
        ["mobs"] = new[] { "mccreatures", "mobs", "creatures" },
        ["equipment"] = new[] { "armorweaponstools", "armortoolsandweapons", "equipment" },
        ["library"] = new[] { "libraryapi", "apiandlibrary", "library" },
        ["transportation"] = new[] { "playertransport", "technologyplayertransport", "transportation" },
        ["game-mechanics"] = new[] { "gamemechanics" },
        ["social"] = new[] { "social" },
        ["management"] = new[] { "management" },
        ["economy"] = new[] { "economy" },
        ["minigame"] = new[] { "minigame", "minigames" },
    };

    static string Letters(string? s) => new((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Chip id → CurseForge category id, from /v1/categories' data. Chips with no match are left out (hidden for CurseForge).</summary>
    public static Dictionary<string, int> MapCategories(JsonArray cfCategories)
    {
        var cats = cfCategories.OfType<JsonObject>()
            .Where(c => (int?)c["id"] is not null && ((int?)c["classId"] is null or ModsClassId || (int?)c["parentCategoryId"] == ModsClassId))
            .Select(c => (id: (int)c["id"]!, slug: Letters((string?)c["slug"]), name: Letters((string?)c["name"])))
            .Where(c => c.id != ModsClassId).ToList();
        var map = new Dictionary<string, int>();
        foreach (var (chip, words) in CategoryWords)
        {
            int? found = null;
            foreach (var w in words)
            {
                found = cats.Where(c => c.slug == w || c.name == w).Select(c => (int?)c.id).FirstOrDefault()
                     ?? cats.Where(c => c.slug.EndsWith(w) || c.name.StartsWith(w)).Select(c => (int?)c.id).FirstOrDefault();
                if (found is not null) break;
            }
            if (found is int id && !map.ContainsValue(id)) map[chip] = id;
        }
        return map;
    }

    static Dictionary<string, int>? _categories;

    /// <summary>Chip id → CurseForge category id (cached once CurseForge answers).</summary>
    public static async Task<Dictionary<string, int>> CategoriesAsync()
    {
        if (_categories is not null) return _categories;
        var data = await CallAsync($"/v1/categories?gameId={GameId}&classId={ModsClassId}");
        return _categories = MapCategories(data["data"]?.AsArray() ?? new JsonArray());
    }

    /// <summary>Search text with only plain characters (the proxy takes nothing else).</summary>
    public static string PlainText(string text)
    {
        var s = Regex.Replace(text ?? "", @"[^\p{L}\p{Nd} _.\-]", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>The search path. Each query name appears once (the proxy refuses repeats): one loader is modLoaderType=N,
    /// several are one modLoaderTypes=[a,b] list. Values are plain (numbers, ids, plain text).</summary>
    public static string SearchPath(IReadOnlyList<int> loaderTypes, string mcVersion, string query, int? categoryId, string sort, int index)
    {
        var q = PlainText(query);
        var loaders = loaderTypes.Distinct().ToList();
        var path = $"/v1/mods/search?gameId={GameId}&classId={ModsClassId}&gameVersion={Uri.EscapeDataString(mcVersion)}"
            + (loaders.Count == 1 ? $"&modLoaderType={loaders[0]}" : loaders.Count > 1 ? "&modLoaderTypes=" + Uri.EscapeDataString("[" + string.Join(",", loaders) + "]") : "")
            + $"&pageSize=30&index={Math.Max(0, index)}";
        if (q.Length > 0) path += "&searchFilter=" + Uri.EscapeDataString(q);
        if (categoryId is int c) path += $"&categoryId={c}";
        if (SortField(sort) is int f) path += $"&sortField={f}&sortOrder=desc";
        return path;
    }

    // ------------------------------------------------------------------ search

    /// <summary>Search CurseForge mods for the pack's loaders (NeoForge packs with Connector also get Fabric ones), in one call.
    /// Returns the hits and whether there are more.</summary>
    public static async Task<(List<ModHit> hits, bool more)> SearchAsync(InstalledPack pack, string query, int offset = 0, string? category = null, string? sort = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var map = await CategoriesAsync();
        var cat = ModBrowser.NormalizeCategory(category);
        int? catId = null;
        if (cat is not null)
        {
            if (!map.TryGetValue(cat, out var id)) return (new(), false);   // CurseForge has nothing like it
            catId = id;
        }
        var s = ModBrowser.ResolveSort(sort, query);
        var loaders = ModBrowser.LoadersFor(pack).Select(LoaderType).OfType<int>().Distinct().ToList();
        var page = await CallAsync(SearchPath(loaders, meta.McVersion, query, catId, s, offset));
        var reverse = map.ToDictionary(kv => kv.Value, kv => kv.Key);
        var hits = new List<ModHit>();
        var data = page["data"]?.AsArray() ?? new JsonArray();
        var more = data.Count >= 30;
        foreach (var h in data.OfType<JsonObject>())
        {
            var hit = ParseHit(h, reverse);
            if (hits.All(x => x.ProjectId != hit.ProjectId)) hits.Add(hit);
        }
        return (hits, more);
    }

    internal static ModHit ParseHit(JsonObject h, IReadOnlyDictionary<int, string> chipOf)
    {
        var loaders = (h["latestFilesIndexes"]?.AsArray() ?? new JsonArray()).OfType<JsonObject>()
            .Select(i => (int?)i["modLoader"] is int t ? LoaderName(t) : null).OfType<string>().Distinct().ToList();
        var cats = new List<string>();
        if ((int?)h["primaryCategoryId"] is int p && chipOf.TryGetValue(p, out var pc)) cats.Add(pc);
        foreach (var c in (h["categories"]?.AsArray() ?? new JsonArray()).OfType<JsonObject>())
            if ((int?)c["id"] is int cid && chipOf.TryGetValue(cid, out var chip) && !cats.Contains(chip)) cats.Add(chip);
        return new ModHit(
            ((long?)h["id"] ?? 0).ToString(), (string?)h["slug"] ?? "", (string?)h["name"] ?? "", (string?)h["summary"] ?? "",
            (long?)h["downloadCount"] ?? 0, SafeHttps((string?)h["logo"]?["thumbnailUrl"]), "required", "required", loaders)
        {
            Categories = cats, Source = "curseforge",
            Blocked = (bool?)h["allowModDistribution"] == false,
            Url = SafeHttps((string?)h["links"]?["websiteUrl"]),
            Gallery = Browse.Gallery((h["screenshots"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(x => (string?)x["url"] ?? (string?)x["thumbnailUrl"])),
            Follows = null,
            Updated = (string?)h["dateModified"],
            Author = (string?)(h["authors"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["name"],
        };
    }

    internal static string? SafeHttps(string? url) => url is not null && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;

    // ------------------------------------------------------------------ files

    static readonly string[] CdnHosts = { "edge.forgecdn.net", "mediafilez.forgecdn.net" };

    /// <summary>Only CurseForge's own file hosts, over https.</summary>
    public static bool IsCdnUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && CdnHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase);

    internal static string? Sha1(JsonNode file) =>
        (file["hashes"]?.AsArray() ?? new JsonArray()).OfType<JsonObject>().Where(x => (int?)x["algo"] == 1).Select(x => (string?)x["value"]).FirstOrDefault();

    /// <summary>The newest file for the pack's Minecraft version, trying the pack's own loader first, releases before betas.</summary>
    static async Task<JsonObject?> PickFileAsync(string modId, List<string> loaders, string mcVersion)
    {
        foreach (var l in loaders)
        {
            if (LoaderType(l) is not int t) continue;
            var data = (await CallAsync($"/v1/mods/{modId}/files?gameVersion={Uri.EscapeDataString(mcVersion)}&modLoaderType={t}&pageSize=50"))["data"]?.AsArray() ?? new JsonArray();
            var files = data.OfType<JsonObject>()
                .Where(f => (f["gameVersions"]?.AsArray() ?? new JsonArray()).Any(v => (string?)v == mcVersion))
                .OrderBy(f => (int?)f["releaseType"] == 1 ? 0 : 1)
                .ThenByDescending(f => (string?)f["fileDate"] ?? "").ToList();
            if (files.Count > 0) return files[0];
        }
        return null;
    }

    /// <summary>Add a CurseForge mod (and the mods it needs) to the pack. Nothing is added if any of them can't be downloaded
    /// (e.g. its author blocks other apps). Returns the titles added.</summary>
    public static async Task<List<string>> AddAsync(InstalledPack pack, string modId, Action<Progress>? onProgress = null, string? who = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        if (!Regex.IsMatch(modId ?? "", @"^\d{1,12}$")) throw new ArgumentException("That isn't a CurseForge mod id.");
        var loaders = ModBrowser.LoadersFor(pack);
        var changes = ModBrowser.ReadChanges(pack.Dir);
        var have = changes.Added.Where(a => a.Source == "curseforge").Select(a => a.ProjectId).ToHashSet();
        // Jars already in the pack (by name and hash), so a dependency added from Modrinth isn't added twice.
        var haveFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var haveHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in ModBrowser.ListMods(pack))
        {
            haveFiles.Add(m.FileName);
            var path = Path.Combine(pack.Dir, m.Path.Replace('/', Path.DirectorySeparatorChar));
            try { if (File.Exists(path)) haveHashes.Add(Http.Sha1Of(path)); } catch { }
        }

        // First work out every file, so a blocked one stops the add before anything is downloaded.
        var plan = new List<(string id, string title, JsonObject file, bool clientOnly)>();
        var queue = new Queue<string>(new[] { modId! });
        var first = true;
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!have.Add(id)) continue;
            var mod = (await CallAsync($"/v1/mods/{id}"))["data"] ?? throw new InvalidOperationException("CurseForge doesn't know that mod.");
            var title = (string?)mod["name"] ?? id;
            var site = SafeHttps((string?)mod["links"]?["websiteUrl"]);
            onProgress?.Invoke(new("mods", $"looking at {title}"));
            var file = await PickFileAsync(id, loaders, meta.McVersion)
                ?? throw new InvalidOperationException($"{title} has no version for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}.");
            var name = (string?)file["fileName"] ?? "";
            if (!first && (haveFiles.Contains(name) || (Sha1(file) is { } h && haveHashes.Contains(h)))) continue;   // a needed mod that's already in
            first = false;
            if ((bool?)mod["allowModDistribution"] == false || !IsCdnUrl((string?)file["downloadUrl"]))
                throw new CurseForgeBlockedException(title, site);
            var versions = (file["gameVersions"]?.AsArray() ?? new JsonArray()).Select(v => (string?)v).ToList();
            plan.Add((id, title, file, versions.Contains("Client") && !versions.Contains("Server")));
            foreach (var d in (file["dependencies"]?.AsArray() ?? new JsonArray()).OfType<JsonObject>())
                if ((int?)d["relationType"] == 3 && (long?)d["modId"] is long dep) queue.Enqueue(dep.ToString());
        }

        var added = new List<string>();
        foreach (var (id, title, file, clientOnly) in plan)
        {
            onProgress?.Invoke(new("mods", $"adding {title}"));
            var name = Path.GetFileName((string)file["fileName"]!);
            var folder = clientOnly ? ModBrowser.ClientModsFolder : "mods";
            var dest = SafePath.SafeJoin(pack.Dir, $"{folder}/{name}");
            await Http.DownloadToAsync((string)file["downloadUrl"]!, dest, null, Sha1(file));
            changes.Added.RemoveAll(a => a.Source == "curseforge" && a.ProjectId == id);
            changes.Added.Add(new ModBrowser.AddedMod($"{folder}/{name}", id, "curseforge", (long?)file["id"], title));
            changes.Removed.RemoveWhere(r => Path.GetFileName(r) == name);
            added.Add(title);
        }
        if (added.Count > 0) changes.LastChange = $"{who ?? "Someone"} added {string.Join(", ", added)} from CurseForge";
        ModBrowser.WriteChanges(pack.Dir, changes);
        if (added.Count > 0) ModBrowser.Touch(pack);
        return added;
    }

    /// <summary>Download CurseForge mods recorded in the pack whose jar is missing (the exact file that was added).
    /// Throws a clear message when one can't be got.</summary>
    public static async Task<int> FetchMissingAsync(InstalledPack pack)
    {
        var got = 0;
        foreach (var a in ModBrowser.ReadChanges(pack.Dir).Added.Where(a => a.Source == "curseforge" && a.FileId is not null))
        {
            var dest = SafePath.SafeJoin(pack.Dir, a.Path);
            if (File.Exists(dest)) continue;
            var title = a.Title ?? Path.GetFileName(a.Path);
            JsonNode file;
            try { file = (await CallAsync($"/v1/mods/{a.ProjectId}/files/{a.FileId}"))["data"] ?? throw new InvalidOperationException("no file"); }
            catch (Exception e) { throw new InvalidOperationException($"Couldn't get {title} from CurseForge ({e.Message}). Ask the friend who added it to share the pack again."); }
            if (!IsCdnUrl((string?)file["downloadUrl"]))
                throw new InvalidOperationException($"Couldn't get {title}: its author blocks downloads from other apps. Ask the friend who added it to share the pack again.");
            await Http.DownloadToAsync((string)file["downloadUrl"]!, dest, null, Sha1(file));
            got++;
        }
        return got;
    }

    /// <summary>Names and icons for mods added from CurseForge that Modrinth didn't know.</summary>
    public static async Task DescribeAsync(List<ModEntry> mods)
    {
        foreach (var m in mods.Where(m => m.Source == "curseforge" && m.CurseForgeId is not null && m.Icon is null))
        {
            try
            {
                var d = (await CallAsync($"/v1/mods/{m.CurseForgeId}"))["data"];
                if (d is null) continue;
                m.Title = (string?)d["name"] ?? m.Title;
                m.Description = (string?)d["summary"] ?? m.Description;
                m.Icon = SafeHttps((string?)d["logo"]?["thumbnailUrl"]);
            }
            catch (CurseForgeUnavailableException) { return; }
            catch { }
        }
    }
}
