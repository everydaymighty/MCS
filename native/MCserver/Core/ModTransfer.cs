using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>Where mods can come from: another MCserver pack or a launcher's instance (Prism, CurseForge, …).</summary>
public record ModSource(string Kind, string Name, string Detail, string GameDir, string? McVersion, string? Loader, string? LoaderVersion, string? PackSlug = null)
{
    public string Label => $"{Name}  ·  {Detail}";
    public string ModsDir => Path.Combine(GameDir, "mods");
    public string ConfigDir => Path.Combine(GameDir, "config");
}

/// <summary>What a mod's jar says about itself.</summary>
public record JarFacts(List<string> Ids, string? Version, List<string> Loaders, string? McRange, string Side, List<string> Needs, string? Name)
{
    /// <summary>Mod ids of the libraries bundled inside the jar (jar-in-jar): they count as there.</summary>
    public List<string> Bundled { get; init; } = new();
    /// <summary>0.9.19: the mod's own picture inside the jar (fabric.mod.json "icon", mods.toml "logoFile"), or null.</summary>
    public string? Icon { get; init; }
}

/// <summary>One mod of the source, checked against the pack it would go into.</summary>
public record TransferMod(string FilePath, string FileName, string Title, JarFacts Facts, string Status, string Note, bool CanCopy, bool ClientOnly,
    ModVersionInfo? Known, ModVersionInfo? Replacement)
{
    /// <summary>ok, inpack, swap (Modrinth's build for this pack instead), players, wrong, unknown.</summary>
    public bool Good => Status is "ok" or "swap" or "players";
}

/// <summary>Something the pack needs before it can be hosted.</summary>
public record HostingIssue(string Kind, string Mod, string? File, string? NeedsId, string Text);

/// <summary>
/// 0.9.18: bring mods over from another pack or a launcher's instance (or start a new pack from one),
/// checking each against the pack: Minecraft version, loader, what it needs, players-only. And a hosting
/// check: missing needed mods, and players-only mods in the server's mods folder.
/// </summary>
public static partial class ModTransfer
{
    /// <summary>Mod ids that are the game or a loader, never something to add.</summary>
    static readonly HashSet<string> Platform = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft", "java", "fabricloader", "fabric", "fabric-api", "fabric_api", "neoforge", "forge", "quilt_loader", "quilted_fabric_api", "mixinextras", "connector",
    };

    static bool IsPlatform(string id) => Platform.Contains(id) || id.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase) || id.StartsWith("fabric_", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ sources

    /// <summary>Every other pack and every launcher instance with a mods folder.</summary>
    public static List<ModSource> Sources(string? exceptSlug)
    {
        var list = new List<ModSource>();
        foreach (var p in Packs.ListInstalled().Where(p => p.Slug != exceptSlug && p.Meta is not null))
            list.Add(new ModSource("pack", p.Title, $"MCserver pack · {Launchers.LoaderName(p.Meta!.Loader)} {p.Meta.McVersion}", p.Dir, p.Meta.McVersion, p.Meta.Loader, p.Meta.LoaderVersion, p.Slug));
        try
        {
            foreach (var l in Launchers.Detect())
                foreach (var i in l.Instances.Where(i => Directory.Exists(Path.Combine(i.GameDir, "mods"))))
                    list.Add(new ModSource("instance", i.Name, $"{l.Name} · {(i.Loader is null ? "" : Launchers.LoaderName(i.Loader) + " ")}{i.McVersion}".TrimEnd(' ', '·'),
                        i.GameDir, i.McVersion, i.Loader?.ToLowerInvariant(), i.LoaderVersion));
        }
        catch { }
        return list;
    }

    // ------------------------------------------------------------------ reading jars

    public static JarFacts ReadFacts(string jarPath)
    {
        var ids = new List<string>(); var loaders = new List<string>(); var needs = new List<string>(); var bundled = new List<string>();
        string? version = null, mc = null, name = null, icon = null; var side = "both";
        try
        {
            using var z = ZipFile.OpenRead(jarPath);
            string? Exists(string? entry) => CleanEntry(entry) is { } ce && z.GetEntry(ce) is not null ? ce : null;
            if (z.GetEntry("fabric.mod.json") is { } fe)
            {
                using var s = fe.Open();
                var j = JsonNode.Parse(s, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                loaders.Add("fabric");
                if ((string?)j?["id"] is { } id) ids.Add(id);
                version = (string?)j?["version"]; name = (string?)j?["name"];
                icon ??= Exists(FabricIcon(j?["icon"]));
                foreach (var p in j?["provides"]?.AsArray() ?? new JsonArray()) if ((string?)p is { } pid) ids.Add(pid);
                if ((string?)j?["environment"] is "client") side = "client";
                else if ((string?)j?["environment"] is "server") side = "server";
                if (j?["depends"] is JsonObject deps)
                    foreach (var (k, v) in deps)
                    {
                        if (k.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                            mc = v is JsonArray a ? string.Join(" || ", a.Select(x => (string?)x)) : (string?)v;
                        else needs.Add(k);
                    }
            }
            if (z.GetEntry("quilt.mod.json") is not null && !loaders.Contains("fabric")) loaders.Add("quilt");
            foreach (var (entry, loader) in new[] { ("META-INF/neoforge.mods.toml", "neoforge"), ("META-INF/mods.toml", "forge") })
            {
                if (z.GetEntry(entry) is not { } te) continue;
                using var r = new StreamReader(te.Open());
                var tomlText = r.ReadToEnd();
                var t = ParseToml(tomlText);
                icon ??= Exists(TomlLogo(tomlText));
                loaders.Add(loader);
                ids.AddRange(t.ids); version ??= t.version; name ??= t.name; mc ??= t.mc; needs.AddRange(t.needs);
                if (t.clientOnly) side = "client";
            }
            // Bundled libraries (Fabric's META-INF/jars, NeoForge's META-INF/jarjar), one level deep.
            foreach (var e in z.Entries.Where(en => Regex.IsMatch(en.FullName, @"^META-INF/(jars|jarjar)/[^/]+\.jar$", RegexOptions.IgnoreCase) && en.Length < 64 * 1024 * 1024).Take(100))
            {
                try
                {
                    using var ms = new MemoryStream();
                    using (var es = e.Open()) es.CopyTo(ms);
                    ms.Position = 0;
                    using var inner = new ZipArchive(ms, ZipArchiveMode.Read);
                    if (inner.GetEntry("fabric.mod.json") is { } ife)
                    {
                        using var s2 = ife.Open();
                        var j = JsonNode.Parse(s2, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                        if ((string?)j?["id"] is { } bid) bundled.Add(bid);
                        foreach (var p in j?["provides"]?.AsArray() ?? new JsonArray()) if ((string?)p is { } pid) bundled.Add(pid);
                    }
                    foreach (var name2 in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
                        if (inner.GetEntry(name2) is { } ite) { using var r2 = new StreamReader(ite.Open()); bundled.AddRange(ParseToml(r2.ReadToEnd()).ids); }
                }
                catch { }
            }
        }
        catch { }
        var all = ids.Concat(bundled).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new JarFacts(ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), version, loaders.Distinct().ToList(), mc, side,
            needs.Where(n => !IsPlatform(n) && !all.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), name) { Bundled = bundled.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), Icon = icon };
    }

    // ------------------------------------------------------------------ pictures (0.9.19)

    /// <summary>Pictures bigger than this are left out (a mod's logo is a few KB).</summary>
    public const int MaxIconBytes = 512 * 1024;

    /// <summary>fabric.mod.json's "icon": a path, or sizes to paths ({"16": …, "128": …}). Takes the one nearest 64 px.</summary>
    internal static string? FabricIcon(JsonNode? icon)
    {
        try
        {
            if (icon is JsonValue v && v.TryGetValue<string>(out var path)) return path;
            if (icon is JsonObject o)
                return o.Select(kv => (size: int.TryParse(kv.Key, out var n) ? n : 0, path: (string?)kv.Value))
                    .Where(x => x.path is not null)
                    .OrderBy(x => x.size >= 32 ? 0 : 1).ThenBy(x => Math.Abs(x.size - 64))
                    .Select(x => x.path).FirstOrDefault();
        }
        catch { }
        return null;
    }

    /// <summary>A mods.toml's logoFile="…" (top level or in [[mods]]).</summary>
    internal static string? TomlLogo(string toml)
    {
        var m = Regex.Match(toml, @"(?m)^\s*logoFile\s*=\s*[""']([^""']+)[""']");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>A picture's place in the jar: no leading "/" or "./", no "..", and only png, jpg, gif or bmp.</summary>
    internal static string? CleanEntry(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./")) p = p[2..];
        p = p.TrimStart('/');
        if (p.Length == 0 || p.Split('/').Contains("..")) return null;
        var ext = Path.GetExtension(p).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" ? p : null;
    }

    /// <summary>The bytes of a mod's own picture, or null (no picture, too big, unreadable).</summary>
    public static byte[]? ReadIcon(string jarPath, string? entry)
    {
        if (CleanEntry(entry) is not { } e) return null;
        try
        {
            using var z = ZipFile.OpenRead(jarPath);
            if (z.GetEntry(e) is not { } ze || ze.Length <= 0 || ze.Length > MaxIconBytes) return null;
            using var s = ze.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    /// <summary>Modrinth's picture for each project (for mods whose jar has none), as safe https image urls.</summary>
    public static async Task<Dictionary<string, string>> ModrinthIconsAsync(IEnumerable<string> projectIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>();
        var ids = projectIds.Distinct().ToList();
        for (int i = 0; i < ids.Count; i += 100)
        {
            var chunk = new JsonArray(ids.Skip(i).Take(100).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            var projects = (await Http.GetJsonAsync($"https://api.modrinth.com/v2/projects?ids={Uri.EscapeDataString(chunk.ToJsonString())}", ct)).AsArray();
            foreach (var p in projects)
                if ((string?)p?["id"] is { } id && Browse.SafeImage((string?)p["icon_url"]) is { } url) result[id] = url;
        }
        return result;
    }

    // ------------------------------------------------------------------ search (0.9.19)

    /// <summary>Does the mod match what was typed? Every word must be in its name, file name or mod ids (case, spaces and dashes don't matter).</summary>
    public static bool Matches(TransferMod m, string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(FuzzySearch.Norm).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return true;
        var hay = new[] { m.Title, m.FileName, m.Facts.Name ?? "" }.Concat(m.Facts.Ids).Select(FuzzySearch.Norm).ToList();
        return words.All(w => hay.Any(h => h.Contains(w)));
    }

    /// <summary>A mods.toml: its mod ids, version, name, Minecraft range and required dependencies.</summary>
    internal static (List<string> ids, string? version, string? name, string? mc, List<string> needs, bool clientOnly) ParseToml(string toml)
    {
        var ids = new List<string>(); var needs = new List<string>();
        string? version = null, name = null, mc = null;
        bool clientOnly = false;
        string? block = null;                          // "mods" or "dep"
        string? depId = null, depRange = null, depSide = null; bool depRequired = false;
        void EndDep()
        {
            if (block != "dep" || depId is null) return;
            if (depId.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) mc ??= depRange;
            else if (depRequired && (depSide is null or "BOTH" or "SERVER")) needs.Add(depId);
        }
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#')) continue;
            if (line.StartsWith('['))
            {
                EndDep();
                block = Regex.IsMatch(line, @"^\[\[\s*mods\s*\]\]") ? "mods" : Regex.IsMatch(line, @"^\[\[\s*dependencies\.") ? "dep" : null;
                depId = depRange = depSide = null; depRequired = false;
                continue;
            }
            var kv = Regex.Match(line, @"^([A-Za-z]+)\s*=\s*(?:[""']([^""']*)[""']|(\w+))");
            if (!kv.Success) continue;
            var key = kv.Groups[1].Value; var val = kv.Groups[2].Success ? kv.Groups[2].Value : kv.Groups[3].Value;
            if (block == "mods")
            {
                if (key == "modId") ids.Add(val);
                else if (key == "version" && !val.Contains("${")) version ??= val;
                else if (key == "displayName") name ??= val;
                else if (key == "displayTest" && val == "IGNORE_ALL_VERSION") { }
            }
            else if (block == "dep")
            {
                if (key == "modId") depId = val;
                else if (key == "versionRange") depRange = val;
                else if (key == "side") depSide = val.ToUpperInvariant();
                else if (key == "mandatory") depRequired = val == "true";
                else if (key == "type") depRequired = val.Equals("required", StringComparison.OrdinalIgnoreCase);
            }
            else if (block is null && key == "clientSideOnly" && val == "true") clientOnly = true;
        }
        EndDep();
        return (ids, version, name, mc, needs, clientOnly);
    }

    // ------------------------------------------------------------------ checking

    /// <summary>Loaders a jar may use in a pack: its own loaders, and Forge mods in NeoForge 1.20.1.</summary>
    public static bool LoaderFits(IEnumerable<string> jarLoaders, IList<string> packLoaders, string? mc) =>
        jarLoaders.Any(l => packLoaders.Contains(l) || (l == "forge" && packLoaders.Contains("neoforge") && mc == "1.20.1"));

    /// <summary>Is the Minecraft range (Fabric's or a mods.toml's) fine with this version? True when it can't tell.</summary>
    public static bool McFits(string? range, string mc)
    {
        if (string.IsNullOrWhiteSpace(range) || range.Trim() is "*" or "") return true;
        foreach (var part in range.Split("||").Select(p => p.Trim()))
        {
            var p = part;
            if (Regex.IsMatch(p, @"^\d+\.\d+(?:\.\d+)?$")) { if (p == mc) return true; continue; }
            if (VersionRange.Parse(p) is not { } r) return true;
            if (r.Contains(mc)) return true;
        }
        return false;
    }

    /// <summary>Check every jar of the source against the pack.</summary>
    public static async Task<List<TransferMod>> CheckAsync(ModSource source, InstalledPack pack, CancellationToken ct = default)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var mc = meta.McVersion!;
        var loaders = ModBrowser.LoadersFor(pack);
        var jars = new List<(string path, bool clientFolder)>();
        foreach (var (dir, client) in new[] { (source.ModsDir, false), (Path.Combine(source.GameDir, ModBrowser.ClientModsFolder), true) })
            if (Directory.Exists(dir)) jars.AddRange(Directory.EnumerateFiles(dir, "*.jar").Select(f => (f, client)));

        // What the pack has: mod ids, file names and Modrinth projects.
        var have = ModBrowser.ListMods(pack);
        var haveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in have)
        {
            var f = Path.Combine(pack.Dir, m.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(f)) haveIds.UnionWith(ModFix.ReadJar(f).ids);
        }
        var haveFiles = have.Select(m => m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var facts = jars.Select(j => (j.path, j.clientFolder, facts: ReadFacts(j.path), sha: TrySha(j.path))).ToList();
        Dictionary<string, ModVersionInfo> known = new();
        try { known = await ModVersions.ByHashesAsync(facts.Select(f => f.sha).OfType<string>(), ct); } catch { }
        var haveProjects = new HashSet<string>();
        try
        {
            var hh = have.Select(m => TrySha(Path.Combine(pack.Dir, m.Path.Replace('/', Path.DirectorySeparatorChar)))).OfType<string>();
            haveProjects = (await ModVersions.ByHashesAsync(hh, ct)).Values.Select(v => v.ProjectId).ToHashSet();
        }
        catch { }

        var result = new List<TransferMod>();
        foreach (var (path, clientFolder, f, sha) in facts)
        {
            var file = Path.GetFileName(path);
            var kv = sha is not null && known.TryGetValue(sha, out var k) ? k : null;
            var title = f.Name ?? ModFix.TitleFromFile(file);
            var clientOnly = clientFolder || f.Side == "client";
            if (haveFiles.Contains(file) || (kv is not null && haveProjects.Contains(kv.ProjectId)) || (f.Ids.Count > 0 && f.Ids.All(haveIds.Contains)))
            {
                result.Add(new TransferMod(path, file, title, f, "inpack", "Already in the pack", false, clientOnly, kv, null));
                continue;
            }
            if (Path.GetFileName(path).StartsWith("mono-", StringComparison.OrdinalIgnoreCase) || f.Ids.Contains("mcserverlink"))
            {
                result.Add(new TransferMod(path, file, title, f, "inpack", "MCserver's own mod: every pack gets it", false, clientOnly, kv, null));
                continue;
            }
            var jarLoaders = kv?.Loaders.Count > 0 ? kv.Loaders : f.Loaders;
            var loaderOk = jarLoaders.Count == 0 || LoaderFits(jarLoaders, loaders, mc);
            var mcOk = kv is not null ? kv.GameVersions.Contains(mc) : McFits(f.McRange, mc);
            if (loaderOk && mcOk)
            {
                var needs = f.Needs.Where(n => !haveIds.Contains(n) && !facts.Any(o => o.facts.Ids.Contains(n, StringComparer.OrdinalIgnoreCase) || o.facts.Bundled.Contains(n, StringComparer.OrdinalIgnoreCase))).ToList();
                var note = (clientOnly ? "Only on players' PCs" : "Fits") + (jarLoaders.Count == 0 ? " (can't tell its loader)" : "")
                    + (needs.Count > 0 ? $". Needs {string.Join(", ", needs.Take(3))}{(needs.Count > 3 ? "…" : "")}, added from Modrinth if it can be found" : "");
                result.Add(new TransferMod(path, file, title, f, jarLoaders.Count == 0 ? "unknown" : clientOnly ? "players" : "ok", note, true, clientOnly, kv, null));
                continue;
            }
            // Wrong build, but Modrinth has one for this pack: get that instead.
            if (kv is not null)
            {
                ModVersionInfo? rep = null;
                try { rep = ModVersions.Pick(await ModVersions.ListAsync(kv.ProjectId, mc, loaders, ct)); } catch { }
                if (rep is not null)
                {
                    result.Add(new TransferMod(path, file, title, f, "swap", $"Its {(mcOk ? Launchers.LoaderName(jarLoaders.FirstOrDefault()) : "Minecraft " + kv.GameVersions.LastOrDefault())} build won't load here, so the {rep.Short} build for this pack comes from Modrinth", true, clientOnly, kv, rep));
                    continue;
                }
            }
            var why = !loaderOk
                ? $"Made for {string.Join(" or ", jarLoaders.Select(Launchers.LoaderName))}; this pack runs {string.Join(" and ", loaders.Select(Launchers.LoaderName))}"
                : $"Made for Minecraft {(kv?.GameVersions.LastOrDefault() ?? f.McRange)}; this pack is {mc}";
            result.Add(new TransferMod(path, file, title, f, "wrong", why, false, clientOnly, kv, null));
        }
        return result.OrderBy(r => r.Status switch { "ok" or "players" or "swap" or "unknown" => 0, "wrong" => 1, _ => 2 }).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string? TrySha(string f) { try { return Http.Sha1Of(f); } catch { return null; } }

    // ------------------------------------------------------------------ copying

    public record CopyResult(List<string> Copied, List<string> Added, List<string> Failed, string SnapshotId);

    /// <summary>
    /// Copy these mods into the pack (or Modrinth's build for it), then add what they need from Modrinth.
    /// All in one snapshot: Undo takes it all back out. withConfig: their config files come too (never over the pack's own).
    /// </summary>
    public static async Task<CopyResult> CopyAsync(InstalledPack pack, ModSource source, IReadOnlyList<TransferMod> mods, bool withConfig,
        string? who = null, Action<Progress>? onProgress = null, CancellationToken ct = default)
    {
        if (pack.Meta is null) throw new InvalidOperationException("That pack isn't fully installed.");
        var todo = mods.Where(m => m.CanCopy).ToList();
        if (todo.Count == 0) throw new InvalidOperationException("Pick at least one mod that fits.");
        var draft = ModSnapshots.Begin(pack, $"brought {todo.Count} {(todo.Count == 1 ? "mod" : "mods")} from {source.Name}", "transfer");
        var copied = new List<string>(); var added = new List<string>(); var failed = new List<string>();
        try
        {
            var changes = ModBrowser.ReadChanges(pack.Dir);
            int n = 0;
            foreach (var m in todo)
            {
                n++;
                onProgress?.Invoke(new("mods", $"bringing {m.Title} ({n} of {todo.Count})"));
                var folder = m.ClientOnly ? ModBrowser.ClientModsFolder : "mods";
                try
                {
                    if (m.Replacement is { File: { } rf } rep)
                    {
                        var rel = $"{folder}/{Path.GetFileName(rf.FileName)}";
                        var staged = draft.Incoming(rf.FileName);
                        await ModFix.DownloadVerifiedAsync(rf, staged, ct);
                        draft.Save(rel);
                        var dest = SafePath.SafeJoin(pack.Dir, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.Move(staged, dest, true);
                        draft.Added(rel);
                        changes.Added.RemoveAll(a => a.ProjectId == rep.ProjectId);
                        changes.Added.Add(new ModBrowser.AddedMod(rel, rep.ProjectId));
                        changes.Removed.RemoveWhere(r => Path.GetFileName(r).Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        var rel = $"{folder}/{m.FileName}";
                        draft.Save(rel);
                        var dest = SafePath.SafeJoin(pack.Dir, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.Copy(m.FilePath, dest, true);
                        draft.Added(rel);
                        if (m.Known is { } k)
                        {
                            changes.Added.RemoveAll(a => a.ProjectId == k.ProjectId);
                            changes.Added.Add(new ModBrowser.AddedMod(rel, k.ProjectId));
                        }
                        changes.Removed.RemoveWhere(r => Path.GetFileName(r).Equals(m.FileName, StringComparison.OrdinalIgnoreCase));
                    }
                    copied.Add(m.Title);
                    if (withConfig) CopyConfig(source, pack, m.Facts.Ids, draft);
                }
                catch (Exception e) when (e is not OperationCanceledException) { failed.Add($"{m.Title} ({e.Message})"); }
            }
            ModBrowser.WriteChanges(pack.Dir, changes);
            // Then what they need.
            var fresh = Packs.ListInstalled().First(p => p.Slug == pack.Slug);
            foreach (var issue in (await CheckHostingAsync(fresh, ct)).Where(i => i.Kind == "missing"))
            {
                try
                {
                    if (await ModFix.FindProjectAsync(fresh, issue.NeedsId!, null) is not { } project) { failed.Add($"{issue.NeedsId} (needed by {issue.Mod}, not found on Modrinth)"); continue; }
                    changes = ModBrowser.ReadChanges(pack.Dir);
                    var (title, _, _) = await ModFix.AddProjectAsync(fresh, draft, changes, project, null, null, onProgress, ct);
                    ModBrowser.WriteChanges(pack.Dir, changes);
                    added.Add(title);
                }
                catch (Exception e) when (e is not OperationCanceledException) { failed.Add($"{issue.NeedsId} (needed by {issue.Mod}: {e.Message})"); }
            }
            if (copied.Count == 0 && added.Count == 0) throw new InvalidOperationException("Nothing could be copied: " + string.Join("; ", failed));
            changes = ModBrowser.ReadChanges(pack.Dir);
            changes.LastChange = $"{who ?? "Someone"} brought {copied.Count} {(copied.Count == 1 ? "mod" : "mods")} from {source.Name}" + (added.Count > 0 ? $" (and added {string.Join(", ", added)})" : "");
            ModBrowser.WriteChanges(pack.Dir, changes);
            foreach (var c in copied) draft.Info.Changes.Add(new ModChange(c, null, "added", "from " + source.Name));
            foreach (var a in added) draft.Info.Changes.Add(new ModChange(a, null, "added", "needed"));
            draft.Commit();
        }
        catch { draft.Revert(); throw; }
        ModBrowser.Touch(pack);
        return new CopyResult(copied, added, failed, draft.Id);
    }

    /// <summary>Config files named after the mod's ids (config/&lt;id&gt;*.toml, config/&lt;id&gt;/…), only where the pack has none yet.</summary>
    static void CopyConfig(ModSource source, InstalledPack pack, IEnumerable<string> ids, ModSnapshots.Draft draft)
    {
        if (!Directory.Exists(source.ConfigDir)) return;
        foreach (var id in ids.Where(i => i.Length >= 3 && !IsPlatform(i)))
            foreach (var entry in Directory.EnumerateFileSystemEntries(source.ConfigDir))
            {
                var name = Path.GetFileName(entry);
                if (!name.StartsWith(id, StringComparison.OrdinalIgnoreCase)) continue;
                var files = Directory.Exists(entry) ? Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories) : new[] { entry };
                foreach (var f in files.Take(200))
                {
                    var rel = "config/" + Path.GetRelativePath(source.ConfigDir, f).Replace('\\', '/');
                    if (PackSync.IsPersonal(rel)) continue;
                    var dest = SafePath.SafeJoin(pack.Dir, rel);
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(f, dest);
                    draft.Added(rel);
                }
            }
    }

    // ------------------------------------------------------------------ ready to host?

    /// <summary>
    /// What would stop the pack's server: a mod that needs a mod nobody provides ("missing"), and a players-only
    /// mod sitting in the server's mods folder ("client").
    /// </summary>
    public static Task<List<HostingIssue>> CheckHostingAsync(InstalledPack pack, CancellationToken ct = default) => Task.Run(() =>
    {
        var issues = new List<HostingIssue>();
        var mods = Path.Combine(pack.Dir, "mods");
        if (!Directory.Exists(mods)) return issues;
        var jars = Directory.EnumerateFiles(mods, "*.jar").Select(f => (f, facts: ReadFacts(f))).ToList();
        var provided = new HashSet<string>(jars.SelectMany(j => j.facts.Ids.Concat(j.facts.Bundled)), StringComparer.OrdinalIgnoreCase);
        // Connector packs: Forgified Fabric API stands in for Fabric API.
        foreach (var (f, facts) in jars)
        {
            var title = facts.Name ?? ModFix.TitleFromFile(Path.GetFileName(f));
            if (facts.Side == "client")
                issues.Add(new HostingIssue("client", title, Path.GetFileName(f), null, $"{title} only runs on players' PCs and would crash the server"));
            foreach (var need in facts.Needs.Where(n => !provided.Contains(n) && !provided.Contains(n.Replace('-', '_')) && !provided.Contains(n.Replace('_', '-'))))
                if (!issues.Any(i => i.Kind == "missing" && string.Equals(i.NeedsId, need, StringComparison.OrdinalIgnoreCase)))
                    issues.Add(new HostingIssue("missing", title, Path.GetFileName(f), need, $"{title} needs {need}, which isn't in the pack"));
        }
        return issues;
    }, ct);

    /// <summary>Move a players-only mod out of the server's mods folder into the players-only one (one snapshot, Undo puts it back).</summary>
    public static void MoveToPlayers(InstalledPack pack, IEnumerable<string> files, string? who = null)
    {
        var list = files.ToList();
        if (list.Count == 0) return;
        var draft = ModSnapshots.Begin(pack, $"moved {list.Count} players-only {(list.Count == 1 ? "mod" : "mods")} off the server", "transfer");
        try
        {
            var changes = ModBrowser.ReadChanges(pack.Dir);
            foreach (var file in list)
            {
                var from = $"mods/{Path.GetFileName(file)}";
                var to = $"{ModBrowser.ClientModsFolder}/{Path.GetFileName(file)}";
                var src = SafePath.SafeJoin(pack.Dir, from);
                if (!File.Exists(src)) continue;
                draft.Save(from); draft.Save(to);
                var dest = SafePath.SafeJoin(pack.Dir, to);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(src, dest, true);
                draft.Added(to);
                foreach (var a in changes.Added.Where(a => a.Path.Equals(from, StringComparison.OrdinalIgnoreCase)).ToList())
                { changes.Added.Remove(a); changes.Added.Add(a with { Path = to }); }
                draft.Info.Changes.Add(new ModChange(ModFix.TitleFromFile(file), "server", "players' PCs"));
            }
            changes.LastChange = $"{who ?? "Someone"} moved players-only mods off the server";
            ModBrowser.WriteChanges(pack.Dir, changes);
            draft.Commit();
        }
        catch { draft.Revert(); throw; }
        ModBrowser.Touch(pack);
    }
}
