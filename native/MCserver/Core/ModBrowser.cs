using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>A mod that's in a pack.</summary>
public record ModEntry(string Path, string FileName, string? Sha1, bool ClientOnly, bool InPackList)
{
    public string? ProjectId { get; set; }
    public string Title { get; set; } = FileName;
    public string? Description { get; set; }
    public string? Icon { get; set; }
}

/// <summary>A mod found on Modrinth.</summary>
public record ModHit(string ProjectId, string Slug, string Title, string Description, long Downloads, string? Icon, string ClientSide, string ServerSide, List<string> Loaders);

/// <summary>
/// Browse Modrinth's mods and add or remove them from a shared pack. Changes bump the pack's
/// revision, so friends pull the new copy and linked launcher instances get refreshed.
/// Client-only mods (minimaps, shaders loaders…) live in client-mods/ so the server never loads them.
/// </summary>
public static class ModBrowser
{
    const string Api = "https://api.modrinth.com/v2";
    public const string ClientModsFolder = "client-mods";
    public const string ChangesFile = "mcserver-mods.json";

    // ------------------------------------------------------------------ which loaders fit

    /// <summary>Loaders whose mods run in this pack. NeoForge with Sinytra Connector also runs Fabric mods.</summary>
    public static List<string> LoadersFor(InstalledPack pack)
    {
        var loader = pack.Meta?.Loader ?? "fabric";
        var list = new List<string> { loader };
        if (loader == "quilt") list.Add("fabric");
        if (loader == "neoforge" && HasConnector(pack)) list.Add("fabric");
        return list;
    }

    public static bool HasConnector(InstalledPack pack)
    {
        var mods = System.IO.Path.Combine(pack.Dir, "mods");
        return Directory.Exists(mods) && Directory.EnumerateFiles(mods, "*.jar").Any(f => Regex.IsMatch(System.IO.Path.GetFileName(f), @"^connector-[\d.]", RegexOptions.IgnoreCase));
    }

    // ------------------------------------------------------------------ search

    /// <summary>Search Modrinth mods that work with the pack. An empty query lists the most downloaded.</summary>
    public static async Task<List<ModHit>> SearchAsync(InstalledPack pack, string query, int offset = 0)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var loaders = LoadersFor(pack);
        var facets = new JsonArray
        {
            new JsonArray("project_type:mod"),
            new JsonArray(loaders.Select(l => (JsonNode)JsonValue.Create("categories:" + l)!).ToArray()),
            new JsonArray("versions:" + meta.McVersion),
        };
        var url = $"{Api}/search?query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(facets.ToJsonString())}&limit=30&offset={offset}"
                + (string.IsNullOrWhiteSpace(query) ? "&index=downloads" : "");
        var data = await Http.GetJsonAsync(url);
        return data["hits"]!.AsArray().Select(h => new ModHit(
            (string)h!["project_id"]!, (string?)h["slug"] ?? "", (string?)h["title"] ?? "", (string?)h["description"] ?? "",
            (long?)h["downloads"] ?? 0, (string?)h["icon_url"], (string?)h["client_side"] ?? "required", (string?)h["server_side"] ?? "required",
            h["categories"]?.AsArray().Select(c => (string)c!).Where(c => c is "fabric" or "forge" or "neoforge" or "quilt").ToList() ?? new())).ToList();
    }

    // ------------------------------------------------------------------ what's in the pack

    public static List<ModEntry> ListMods(InstalledPack pack)
    {
        var list = new List<ModEntry>();
        var changes = ReadChanges(pack.Dir);
        foreach (var (folder, clientOnly) in new[] { ("mods", false), (ClientModsFolder, true) })
        {
            var dir = System.IO.Path.Combine(pack.Dir, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.jar"))
                list.Add(new ModEntry($"{folder}/{System.IO.Path.GetFileName(f)}", System.IO.Path.GetFileName(f), null, clientOnly, false));
        }
        // Client-only files from the pack's .mrpack never reach the server folder; list them too.
        foreach (var f in MrpackFiles(pack.Dir))
        {
            var path = (string)f["path"]!;
            if ((string?)f["env"]?["server"] != "unsupported" || changes.Removed.Contains(path)) continue;
            if (list.Any(m => m.Path == path)) continue;
            list.Add(new ModEntry(path, System.IO.Path.GetFileName(path), (string?)f["hashes"]?["sha1"], true, true));
        }
        return list.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Fill in names, icons and descriptions from Modrinth (by file hash).</summary>
    public static async Task DescribeAsync(InstalledPack pack, List<ModEntry> mods)
    {
        var byHash = new Dictionary<string, ModEntry>();
        foreach (var m in mods)
        {
            var sha = m.Sha1 ?? TryHash(System.IO.Path.Combine(pack.Dir, m.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (sha is not null) byHash[sha] = m;
        }
        if (byHash.Count == 0) return;
        var body = new JsonObject { ["hashes"] = new JsonArray(byHash.Keys.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()), ["algorithm"] = "sha1" };
        using var res = await Http.Client.PostAsync($"{Api}/version_files", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        if (!res.IsSuccessStatusCode) return;
        var versions = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
        foreach (var (hash, v) in versions)
            if (byHash.TryGetValue(hash, out var m)) m.ProjectId = (string?)v?["project_id"];

        var ids = mods.Select(m => m.ProjectId).OfType<string>().Distinct().ToList();
        for (int i = 0; i < ids.Count; i += 100)
        {
            var chunk = new JsonArray(ids.Skip(i).Take(100).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            var projects = (await Http.GetJsonAsync($"{Api}/projects?ids={Uri.EscapeDataString(chunk.ToJsonString())}")).AsArray();
            foreach (var p in projects)
                foreach (var m in mods.Where(m => m.ProjectId == (string?)p!["id"]))
                {
                    m.Title = (string?)p!["title"] ?? m.Title;
                    m.Description = (string?)p["description"];
                    m.Icon = (string?)p["icon_url"];
                }
        }
    }

    static string? TryHash(string file) { try { return Http.Sha1Of(file); } catch { return null; } }

    // ------------------------------------------------------------------ add / remove

    /// <summary>Add a mod (and the mods it needs) to the pack. Returns the titles added.</summary>
    public static async Task<List<string>> AddAsync(InstalledPack pack, string projectId, Action<Progress>? onProgress = null, string? who = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var loaders = LoadersFor(pack);
        var have = ListMods(pack);
        await DescribeAsync(pack, have);
        var haveIds = have.Select(m => m.ProjectId).OfType<string>().ToHashSet();
        var added = new List<string>();
        var queue = new Queue<string>(new[] { projectId });
        var changes = ReadChanges(pack.Dir);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (haveIds.Contains(id)) continue;
            haveIds.Add(id);
            var project = await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(id)}");
            // A slug may have been passed; skip it if its real id is already in the pack.
            if ((string?)project["id"] is { } realId && realId != id) { if (haveIds.Contains(realId)) continue; haveIds.Add(realId); id = realId; }
            var title = (string?)project["title"] ?? id;
            onProgress?.Invoke(new("mods", $"adding {title}"));
            var versions = (await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(id)}/version" +
                $"?loaders={Uri.EscapeDataString(new JsonArray(loaders.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()).ToJsonString())}" +
                $"&game_versions={Uri.EscapeDataString(new JsonArray(JsonValue.Create(meta.McVersion)).ToJsonString())}")).AsArray();
            // Prefer a build for the pack's own loader over one that runs through a compatibility layer.
            var version = versions.FirstOrDefault(v => v!["loaders"]!.AsArray().Any(l => (string?)l == loaders[0])) ?? versions.FirstOrDefault()
                ?? throw new InvalidOperationException($"{title} has no version for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}.");
            var files = version!["files"]!.AsArray();
            var file = files.FirstOrDefault(f => (bool?)f!["primary"] == true) ?? files.FirstOrDefault()
                ?? throw new InvalidOperationException($"{title} has no file to download.");
            var name = (string)file!["filename"]!;
            var clientOnly = (string?)project["server_side"] == "unsupported";
            var folder = clientOnly ? ClientModsFolder : "mods";
            var dest = SafePath.SafeJoin(pack.Dir, $"{folder}/{name}");
            await Http.DownloadToAsync((string)file["url"]!, dest, null, (string?)file["hashes"]?["sha1"]);
            changes.Added.RemoveAll(a => a.ProjectId == id);
            changes.Added.Add(new AddedMod($"{folder}/{name}", id));
            changes.Removed.RemoveWhere(r => System.IO.Path.GetFileName(r) == name);
            added.Add(title);
            foreach (var d in version["dependencies"]?.AsArray() ?? new JsonArray())
                if ((string?)d!["dependency_type"] == "required" && (string?)d["project_id"] is { } dep) queue.Enqueue(dep);
        }
        if (added.Count > 0) changes.LastChange = $"{who ?? "Someone"} added {string.Join(", ", added)}";
        WriteChanges(pack.Dir, changes);
        Touch(pack);
        return added;
    }

    public static void Remove(InstalledPack pack, ModEntry mod, string? who = null)
    {
        var changes = ReadChanges(pack.Dir);
        var file = SafePath.SafeJoin(pack.Dir, mod.Path);
        if (File.Exists(file)) File.Delete(file);
        changes.Added.RemoveAll(a => a.Path == mod.Path);
        // Also skip it when installing from the pack's .mrpack list.
        foreach (var f in MrpackFiles(pack.Dir))
            if (System.IO.Path.GetFileName((string)f["path"]!) == mod.FileName) changes.Removed.Add((string)f["path"]!);
        changes.LastChange = $"{who ?? "Someone"} removed {mod.Title}";
        WriteChanges(pack.Dir, changes);
        Touch(pack);
    }

    /// <summary>Give the pack a new revision so friends and linked instances pick up the change.</summary>
    static void Touch(InstalledPack pack)
    {
        if (pack.Meta is null) return;
        pack.Meta.InstalledAt = DateTime.UtcNow.ToString("o");
        Packs.WriteMeta(pack.Dir, pack.Meta);
    }

    // ------------------------------------------------------------------ bookkeeping

    public record AddedMod(string Path, string ProjectId);

    public class Changes
    {
        public List<AddedMod> Added { get; set; } = new();
        public HashSet<string> Removed { get; set; } = new();
        /// <summary>Who changed the pack last and how, e.g. "Steve added Sodium". Shown to everyone.</summary>
        public string? LastChange { get; set; }
    }

    public static Changes ReadChanges(string packDir)
    {
        try
        {
            var path = System.IO.Path.Combine(packDir, ChangesFile);
            if (File.Exists(path)) return JsonSerializer.Deserialize<Changes>(File.ReadAllText(path), Http.JsonOpts) ?? new();
        }
        catch { }
        return new();
    }

    internal static void WriteChanges(string packDir, Changes c) =>
        File.WriteAllText(System.IO.Path.Combine(packDir, ChangesFile), JsonSerializer.Serialize(c, Http.JsonOpts));

    static IEnumerable<JsonNode> MrpackFiles(string packDir)
    {
        var mrpack = System.IO.Path.Combine(packDir, ClientPack.MrpackName);
        if (!File.Exists(mrpack)) return Enumerable.Empty<JsonNode>();
        try
        {
            using var zip = ZipFile.OpenRead(mrpack);
            using var s = zip.GetEntry("modrinth.index.json")!.Open();
            return (JsonNode.Parse(s)!["files"]?.AsArray() ?? new JsonArray()).OfType<JsonNode>().ToList();
        }
        catch { return Enumerable.Empty<JsonNode>(); }
    }
}
