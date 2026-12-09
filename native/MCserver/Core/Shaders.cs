using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>A shader pack in a pack's shaderpacks folder.</summary>
public record ShaderEntry(string File)
{
    public string Title { get; set; } = File;
    public string? Icon { get; set; }
    public string? ProjectId { get; set; }
    public string? Description { get; set; }
}

/// <summary>
/// 0.9.9: shader packs, kept in the pack (pack folder\shaderpacks\*.zip) like mods, so every friend gets them
/// with the pack and they're put into each linked launcher instance's shaderpacks folder. The server never
/// loads them. Adding the first one also adds a shader loader (Iris, or Oculus on Forge), which pulls Sodium in.
/// </summary>
public static partial class Shaders
{
    const string Api = "https://api.modrinth.com/v2";
    public const string Folder = "shaderpacks";
    /// <summary>Which Modrinth project each shader file came from (in the pack, so it travels with it).</summary>
    public const string ListFile = "mcserver-shaders.json";
    /// <summary>In a launcher's game folder: the shader files MCserver put there, so ones taken out of the pack go too.</summary>
    public const string PlacedFile = "mcserver-shaders-placed.json";
    public const string IrisId = "YL57xq9U";
    public const string OculusId = "GchcoXML";

    public record Known(string ProjectId, string? Title);

    // ------------------------------------------------------------------ which shader loader the pack has

    [GeneratedRegex(@"^(iris|oculus|optifine|optifabric|optiforge)([-_+ .]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LoaderJar();

    /// <summary>"iris", "oculus" or "optifine" from mod file names (and project ids), or null.</summary>
    public static string? LoaderFrom(IEnumerable<string> fileNames, IEnumerable<string?>? projectIds = null)
    {
        var ids = projectIds?.OfType<string>().ToHashSet() ?? new HashSet<string>();
        var found = fileNames.Select(n => LoaderJar().Match(n)).Where(m => m.Success).Select(m => m.Groups[1].Value.ToLowerInvariant()).ToList();
        if (found.Contains("iris") || ids.Contains(IrisId)) return "iris";
        if (found.Contains("oculus") || ids.Contains(OculusId)) return "oculus";
        if (found.Any(f => f.StartsWith("opti"))) return "optifine";
        return null;
    }

    public static string? LoaderIn(InstalledPack pack)
    {
        try
        {
            var mods = ModBrowser.ListMods(pack);
            return LoaderFrom(mods.Select(m => m.FileName), ModBrowser.ReadChanges(pack.Dir).Added.Select(a => (string?)a.ProjectId));
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ what's in the pack

    public static string DirOf(InstalledPack pack) => Path.Combine(pack.Dir, Folder);

    public static List<ShaderEntry> List(InstalledPack pack)
    {
        var dir = DirOf(pack);
        if (!Directory.Exists(dir)) return new();
        var known = ReadList(pack.Dir);
        return Directory.EnumerateFiles(dir, "*.zip").Select(f =>
        {
            var e = new ShaderEntry(Path.GetFileName(f));
            if (known.TryGetValue(e.File, out var k)) { e.ProjectId = k.ProjectId; e.Title = k.Title ?? e.Title; }
            else e.Title = NameOf(e.File);
            return e;
        }).OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A shader file's name to show when Modrinth doesn't know it.</summary>
    public static string NameOf(string file) => Path.GetFileNameWithoutExtension(file).Replace('_', ' ');

    public static Dictionary<string, Known> ReadList(string packDir)
    {
        try
        {
            var path = Path.Combine(packDir, ListFile);
            if (File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, Known>>(File.ReadAllText(path), Http.JsonOpts) ?? new();
        }
        catch { }
        return new();
    }

    static void WriteList(string packDir, Dictionary<string, Known> list) =>
        File.WriteAllText(Path.Combine(packDir, ListFile), JsonSerializer.Serialize(list, Http.JsonOpts));

    /// <summary>Names, icons and descriptions from Modrinth, by file hash (and the recorded project ids).</summary>
    public static async Task DescribeAsync(InstalledPack pack, List<ShaderEntry> shaders)
    {
        var byHash = new Dictionary<string, ShaderEntry>();
        foreach (var s in shaders)
            try { byHash[Http.Sha1Of(Path.Combine(DirOf(pack), s.File))] = s; } catch { }
        if (byHash.Count > 0)
        {
            var body = new JsonObject { ["hashes"] = new JsonArray(byHash.Keys.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()), ["algorithm"] = "sha1" };
            using var res = await Http.Client.PostAsync($"{Api}/version_files", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            if (res.IsSuccessStatusCode)
                foreach (var (hash, v) in JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject())
                    if (byHash.TryGetValue(hash, out var s)) s.ProjectId = (string?)v?["project_id"] ?? s.ProjectId;
        }
        var ids = shaders.Select(s => s.ProjectId).OfType<string>().Distinct().Take(100).ToList();
        if (ids.Count == 0) return;
        var chunk = new JsonArray(ids.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        foreach (var p in (await Http.GetJsonAsync($"{Api}/projects?ids={Uri.EscapeDataString(chunk.ToJsonString())}")).AsArray())
            foreach (var s in shaders.Where(s => s.ProjectId == (string?)p!["id"]))
            {
                s.Title = (string?)p!["title"] ?? s.Title;
                s.Description = (string?)p["description"];
                s.Icon = Browse.SafeImage((string?)p["icon_url"]);
            }
    }

    // ------------------------------------------------------------------ add / remove

    public static bool IsShaderFile(string? file) =>
        file is { Length: > 4 and <= 200 } && file == Path.GetFileName(file) && file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !file.StartsWith('.');

    /// <summary>Make sure the pack has a shader loader: Iris (Oculus on Forge), added like a mod. Returns the titles added.</summary>
    public static async Task<List<string>> EnsureLoaderAsync(InstalledPack pack, Action<Progress>? onProgress, string? who)
    {
        if (LoaderIn(pack) is not null) return new();
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var order = meta.Loader == "forge" ? new[] { OculusId, IrisId } : new[] { IrisId, OculusId };
        Exception? first = null;
        foreach (var id in order)
        {
            try
            {
                onProgress?.Invoke(new("shaders", id == IrisId ? "adding Iris (it runs shader packs)" : "adding Oculus (it runs shader packs)"));
                var added = await ModBrowser.AddAsync(pack, id, onProgress, who);
                if (LoaderIn(pack) is not null) return added;
            }
            catch (Exception e) { first ??= e; }
        }
        throw new InvalidOperationException($"Shader packs need Iris, and Iris has no version for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}."
            + (first is null ? "" : $" ({first.Message})"));
    }

    /// <summary>Add a Modrinth shader pack's newest file for the pack's Minecraft version. Returns its title and the mods added for it.</summary>
    public static async Task<(string title, List<string> loaderAdded)> AddAsync(InstalledPack pack, string projectId, Action<Progress>? onProgress = null, string? who = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        if (!Browse.IsProjectId(projectId, "modrinth")) throw new ArgumentException("That isn't a Modrinth project id.");
        var project = await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(projectId)}");
        var id = (string?)project["id"] ?? projectId;
        var title = (string?)project["title"] ?? id;
        if ((string?)project["project_type"] != "shader") throw new InvalidOperationException($"{title} isn't a shader pack.");

        var loaderAdded = await EnsureLoaderAsync(pack, onProgress, who);
        var shaderLoader = Browse.ShaderSearchLoader(LoaderIn(pack));
        onProgress?.Invoke(new("shaders", $"adding {title}"));
        var loaders = Uri.EscapeDataString(new JsonArray(JsonValue.Create(shaderLoader)).ToJsonString());
        var versions = (await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(id)}/version?loaders={loaders}" +
            $"&game_versions={Uri.EscapeDataString(new JsonArray(JsonValue.Create(meta.McVersion)).ToJsonString())}")).AsArray();
        // Shader packs rarely break between versions; if none is marked for this one, take the newest.
        if (versions.Count == 0) versions = (await Http.GetJsonAsync($"{Api}/project/{Uri.EscapeDataString(id)}/version?loaders={loaders}")).AsArray();
        var version = versions.FirstOrDefault() ?? throw new InvalidOperationException($"{title} has no version for {(shaderLoader == "optifine" ? "OptiFine" : "Iris")}.");
        var files = version!["files"]!.AsArray();
        var file = files.FirstOrDefault(f => (bool?)f!["primary"] == true) ?? files.FirstOrDefault()
            ?? throw new InvalidOperationException($"{title} has no file to download.");
        var name = Path.GetFileName((string?)file!["filename"] ?? "");
        var url = (string?)file["url"];
        if (!IsShaderFile(name)) throw new InvalidOperationException($"{title}'s file isn't a shader pack (.zip).");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{title}'s file isn't on Modrinth.");

        var dir = DirOf(pack);
        Directory.CreateDirectory(dir);
        await Http.DownloadToAsync(u.AbsoluteUri, SafePath.SafeJoin(pack.Dir, $"{Folder}/{name}"), null, (string?)file["hashes"]?["sha1"]);

        // An older file of the same shader pack goes.
        var list = ReadList(pack.Dir);
        foreach (var (old, k) in list.Where(kv => kv.Value.ProjectId == id && kv.Key != name).ToList())
        {
            try { var p = SafePath.SafeJoin(pack.Dir, $"{Folder}/{old}"); if (File.Exists(p)) File.Delete(p); } catch { }
            list.Remove(old);
        }
        list[name] = new Known(id, title);
        WriteList(pack.Dir, list);

        var changes = ModBrowser.ReadChanges(pack.Dir);
        changes.LastChange = $"{who ?? "Someone"} added {title}" + (loaderAdded.Count > 0 ? $" (with {string.Join(", ", loaderAdded)})" : "");
        ModBrowser.WriteChanges(pack.Dir, changes);
        ModBrowser.Touch(pack);
        return (title, loaderAdded);
    }

    public static string Remove(InstalledPack pack, string file, string? who = null)
    {
        if (!IsShaderFile(file)) throw new ArgumentException("That isn't a shader pack file.");
        var path = SafePath.SafeJoin(pack.Dir, $"{Folder}/{file}");
        if (!File.Exists(path)) throw new FileNotFoundException("That shader pack isn't in the pack.");
        var list = ReadList(pack.Dir);
        var title = list.TryGetValue(file, out var k) && k.Title is not null ? k.Title : NameOf(file);
        File.Delete(path);
        if (list.Remove(file)) WriteList(pack.Dir, list);
        var changes = ModBrowser.ReadChanges(pack.Dir);
        changes.LastChange = $"{who ?? "Someone"} removed {title}";
        ModBrowser.WriteChanges(pack.Dir, changes);
        ModBrowser.Touch(pack);
        return title;
    }

    // ------------------------------------------------------------------ into a launcher instance

    /// <summary>Put the pack's shader packs into a game folder's shaderpacks, and take out the ones MCserver put
    /// there before that the pack no longer has. The player's own shader packs are left alone.</summary>
    public static void SyncInto(InstalledPack pack, string gameDir)
    {
        var src = DirOf(pack);
        var dest = Path.Combine(gameDir, Folder);
        var placedPath = Path.Combine(gameDir, PlacedFile);
        List<string> before = new();
        try { if (File.Exists(placedPath)) before = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(placedPath)) ?? new(); } catch { }
        var now = Directory.Exists(src) ? Directory.EnumerateFiles(src, "*.zip").Select(Path.GetFileName).OfType<string>().Where(IsShaderFile).ToList() : new();
        foreach (var gone in before.Where(IsShaderFile).Except(now, StringComparer.OrdinalIgnoreCase))
            try { var p = Path.Combine(dest, gone); if (File.Exists(p)) File.Delete(p); } catch { }
        if (now.Count > 0)
        {
            Directory.CreateDirectory(dest);
            foreach (var n in now)
            {
                var from = Path.Combine(src, n);
                var to = Path.Combine(dest, n);
                if (!File.Exists(to) || new FileInfo(to).Length != new FileInfo(from).Length) File.Copy(from, to, true);
            }
        }
        if (now.Count > 0 || before.Count > 0) File.WriteAllText(placedPath, JsonSerializer.Serialize(now));
    }
}
