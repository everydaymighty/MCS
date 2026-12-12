using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>What kind of modpack file someone picked.</summary>
public enum PackFileKind { Mrpack, CurseForge, ServerPack, PrismInstance, Unknown }

/// <summary>One file of a CurseForge modpack: the CurseForge project and the exact file of it.</summary>
public record CfFile(long Project, long File, bool Required);

/// <summary>A CurseForge modpack's manifest.json (what the CurseForge app and Prism's "Export to CurseForge" write).</summary>
public record CfManifest(string Name, string? Version, string McVersion, string Loader, string LoaderVersion, string Overrides, int? RecommendedRamMb, List<CfFile> Files);

/// <summary>A file of the pack that couldn't be got: its maker only allows downloads on CurseForge's own site.</summary>
public record MissingMod(string Title, string? Url, string FileName);

/// <summary>What an import did: the pack, how many files came in, how many were found already on this PC, and what's missing.</summary>
public record PackImportResult(PackMeta Meta, int Files, int FromPc, List<MissingMod> Missing);

/// <summary>
/// 0.9.21: bring in a whole modpack in one go from any modpack file: a Modrinth .mrpack (also when it's named .zip),
/// a CurseForge modpack .zip (manifest.json, exported by the CurseForge app or Prism), or a server pack .zip.
/// CurseForge files come through praeco.site's CurseForge proxy, the same as adding a CurseForge mod. A file whose
/// maker blocks other apps is looked for on this PC first (in launcher instances and Downloads), then listed as missing.
/// </summary>
public static partial class Packs
{
    /// <summary>Downloads a file (url, dest, sha1). Tests swap this for a fake.</summary>
    public static Func<string, string, string?, Task> DownloadFile { get; set; } = (url, dest, sha1) => Http.DownloadToAsync(url, dest, null, sha1);

    /// <summary>How many CurseForge files are looked at and downloaded at once.</summary>
    public const int ImportParallel = 6;

    // ------------------------------------------------------------------ what is it

    public static PackFileKind KindOf(ZipArchive zip)
    {
        if (zip.GetEntry("modrinth.index.json") is not null) return PackFileKind.Mrpack;
        if (zip.GetEntry("manifest.json") is { } man)
        {
            try
            {
                using var s = man.Open();
                var j = JsonNode.Parse(s);
                if (j?["minecraft"] is JsonObject && j["files"] is JsonArray) return PackFileKind.CurseForge;
            }
            catch { }
        }
        if (zip.Entries.Any(e => e.FullName.Replace('\\', '/') is "instance.cfg" or "mmc-pack.json"
                || Regex.IsMatch(e.FullName.Replace('\\', '/'), @"^[^/]+/(instance\.cfg|mmc-pack\.json)$")))
            return PackFileKind.PrismInstance;
        try { InspectServerPack(zip); return PackFileKind.ServerPack; } catch { }
        return PackFileKind.Unknown;
    }

    public static PackFileKind KindOf(string path)
    {
        try { using var zip = ZipFile.OpenRead(path); return KindOf(zip); }
        catch (InvalidDataException) { return PackFileKind.Unknown; }
    }

    // ------------------------------------------------------------------ CurseForge manifest

    /// <summary>"neoforge-21.1.172" → (neoforge, 21.1.172). Also "neoforge-1.20.1-47.1.106" (1.20.1 NeoForge), "forge-47.3.0",
    /// "fabric-0.16.9", "quilt-0.26.0". Null when it isn't a loader MCserver knows.</summary>
    public static (string loader, string version)? ParseCfLoaderId(string? id, string mc)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var dash = id.IndexOf('-');
        if (dash <= 0 || dash == id.Length - 1) return null;
        var loader = id[..dash].Trim().ToLowerInvariant();
        var version = id[(dash + 1)..].Trim();
        if (loader is not ("forge" or "neoforge" or "fabric" or "quilt")) return null;
        if (version.StartsWith(mc + "-")) version = version[(mc.Length + 1)..];
        if (!Regex.IsMatch(version, @"^[0-9A-Za-z][0-9A-Za-z.+\-]*$")) return null;
        return (loader, version);
    }

    /// <summary>Read a CurseForge manifest.json. Throws a message for people when it can't be used.</summary>
    public static CfManifest ReadCfManifest(JsonNode j, string fallbackName)
    {
        var mcNode = j["minecraft"] as JsonObject ?? throw new InvalidDataException("This isn't a CurseForge modpack (its manifest has no Minecraft version).");
        var mc = ((string?)mcNode["version"])?.Trim();
        if (string.IsNullOrEmpty(mc) || !Regex.IsMatch(mc, @"^[0-9][0-9A-Za-z.\-]*$")) throw new InvalidDataException("The modpack doesn't say which Minecraft it's for.");
        var loaders = (mcNode["modLoaders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var pick = loaders.FirstOrDefault(l => (bool?)l["primary"] == true) ?? loaders.FirstOrDefault();
        var parsed = ParseCfLoaderId((string?)pick?["id"], mc)
            ?? throw new InvalidDataException(pick is null ? "The modpack has no mod loader, so there's nothing to host."
                : $"The modpack uses {(string?)pick["id"]}, which MCserver can't run yet. It runs Forge, NeoForge, Fabric and Quilt.");
        int? ram = null;
        try { if ((int?)mcNode["recommendedRam"] is int r && r >= 1024 && r <= 65536) ram = r; } catch { }
        var overrides = ((string?)j["overrides"])?.Trim().Trim('/') ?? "overrides";
        if (overrides.Length == 0 || overrides.Contains("..") || overrides.Contains('\\')) overrides = "overrides";
        var files = new List<CfFile>();
        foreach (var f in (j["files"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            long? p = null, id = null;
            try { p = (long?)f["projectID"]; id = (long?)f["fileID"]; } catch { }
            if (p is not > 0 || id is not > 0) continue;
            bool required = true;
            try { required = (bool?)f["required"] ?? true; } catch { }
            files.Add(new CfFile(p.Value, id.Value, required));
        }
        var name = PackCreator.CleanTitle((string?)j["name"]) ?? PackCreator.CleanTitle(fallbackName) ?? "CurseForge pack";
        return new CfManifest(name, ((string?)j["version"])?.Trim(), mc, parsed.loader, parsed.version, overrides, ram, files);
    }

    // ------------------------------------------------------------------ importing

    /// <summary>Import any modpack file: works out what it is, then brings the whole pack in.</summary>
    public static async Task<PackImportResult> ImportFileAsync(string path, Action<Progress> onProgress, string? who = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {path}");
        var kind = KindOf(path);
        switch (kind)
        {
            case PackFileKind.Mrpack:
            {
                string? name = null;
                try
                {
                    using var zip = ZipFile.OpenRead(path);
                    using var s = zip.GetEntry("modrinth.index.json")!.Open();
                    name = PackCreator.CleanTitle((string?)JsonNode.Parse(s)?["name"]);
                }
                catch { }
                name ??= Path.GetFileNameWithoutExtension(path);
                var meta = await InstallFromMrpackAsync(path, Slugify(name), name, onProgress, deleteSource: false);
                return new PackImportResult(meta, CountMods(meta.Slug), 0, new());
            }
            case PackFileKind.CurseForge:
                return await ImportCurseForgeModpackAsync(path, onProgress, null, who);
            case PackFileKind.ServerPack:
            {
                var meta = await ImportServerPackAsync(path, onProgress);
                return new PackImportResult(meta, CountMods(meta.Slug), 0, new());
            }
            case PackFileKind.PrismInstance:
                throw new InvalidOperationException("That's a Prism instance export. Import it into Prism, then press Make a pack beside it on the Launchers tab. Or export it from Prism as a Modrinth (.mrpack) or CurseForge (.zip) modpack.");
            default:
                throw new InvalidOperationException("That file isn't a modpack MCserver knows. Pick a Modrinth .mrpack, a CurseForge modpack .zip, or a server pack .zip.");
        }
    }

    static int CountMods(string slug)
    {
        var n = 0;
        foreach (var folder in new[] { "mods", ModBrowser.ClientModsFolder })
        {
            var d = Path.Combine(Paths.Packs, slug, folder);
            if (Directory.Exists(d)) n += Directory.GetFiles(d, "*.jar").Length;
        }
        return n;
    }

    /// <summary>
    /// Import a CurseForge modpack zip: its overrides (configs, scripts, resource packs), every required file from CurseForge,
    /// then the loader's server. lookIn: folders to look in for files whose makers block other apps (null: launchers and Downloads).
    /// Everyone should import the same zip so the slug matches.
    /// </summary>
    public static async Task<PackImportResult> ImportCurseForgeModpackAsync(string zipPath, Action<Progress> onProgress, IReadOnlyList<string>? lookIn = null, string? who = null)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException($"File not found: {zipPath}");
        onProgress(new("extract"));
        CfManifest m;
        string packDir, slug;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("This isn't a CurseForge modpack (no manifest.json inside).");
            using (var s = entry.Open())
                m = ReadCfManifest(JsonNode.Parse(s) ?? throw new InvalidDataException("The modpack's manifest.json is empty."), Path.GetFileNameWithoutExtension(zipPath));
            slug = Slugify(m.Name);
            packDir = Path.Combine(Paths.Packs, slug);
            Directory.CreateDirectory(packDir);
            // Re-import or update: the old mods go, so removed ones don't linger. Worlds and settings stay.
            ClearMods(packDir);
            Deps.TryDeleteDir(Path.Combine(packDir, ModBrowser.ClientModsFolder));
            ExtractOverrides(zip, packDir, m.Overrides, onProgress);
        }

        var got = await FetchCurseForgeFilesAsync(m, packDir, lookIn ?? DefaultLookIn(), onProgress);

        var changes = ModBrowser.ReadChanges(packDir);
        changes.Added.RemoveAll(a => a.Source == "curseforge");
        changes.Added.AddRange(got.Added);
        changes.LastChange = $"{who ?? "Someone"} imported {m.Name}" + (m.Version is { Length: > 0 } v ? $" {v}" : "");
        ModBrowser.WriteChanges(packDir, changes);

        onProgress(new("loader", $"{Launchers.LoaderName(m.Loader)} {m.LoaderVersion}"));
        var launch = await InstallLoaderAsync(m.McVersion, m.Loader, m.LoaderVersion, packDir, onProgress);
        var meta = new PackMeta
        {
            Slug = slug, Title = m.Name, McVersion = m.McVersion, Loader = m.Loader, LoaderVersion = m.LoaderVersion,
            Launch = launch, ServerJar = launch.Kind == "jar" ? launch.Jar : null, MemoryMb = m.RecommendedRamMb,
            Source = "curseforge-modpack", VersionNumber = m.Version, InstalledAt = DateTime.UtcNow.ToString("o"),
        };
        WriteMeta(packDir, meta);
        onProgress(new("done"));
        return new PackImportResult(meta, got.Files, got.FromPc, got.Missing);
    }

    public record CfFetchResult(List<ModBrowser.AddedMod> Added, int Files, int FromPc, List<MissingMod> Missing);

    /// <summary>Folders where a blocked file may already be: every launcher instance's mods, resourcepacks and shaderpacks, and Downloads.</summary>
    public static List<string> DefaultLookIn()
    {
        var list = new List<string>();
        try
        {
            foreach (var l in Launchers.Detect())
                foreach (var i in l.Instances)
                    foreach (var f in new[] { "mods", "resourcepacks", "shaderpacks" })
                        list.Add(Path.Combine(i.GameDir, f));
        }
        catch { }
        try { list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")); } catch { }
        return list.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Which pack folder a file goes in: jars to mods (or client-mods when CurseForge says players only),
    /// resource packs and shader packs to theirs. Null: something a server pack doesn't use.</summary>
    public static string? CfFolderFor(string fileName, IEnumerable<string?> gameVersions, int? classId)
    {
        if (fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            var gv = gameVersions.ToList();
            return gv.Contains("Client") && !gv.Contains("Server") ? ModBrowser.ClientModsFolder : "mods";
        }
        return classId switch { 12 => "resourcepacks", 6552 => Shaders.Folder, 6 => "mods", _ => null };
    }

    /// <summary>Get every required file of the manifest into the pack, a few at a time.</summary>
    public static async Task<CfFetchResult> FetchCurseForgeFilesAsync(CfManifest m, string packDir, IReadOnlyList<string> lookIn, Action<Progress> onProgress)
    {
        var files = m.Files.Where(f => f.Required).GroupBy(f => f.File).Select(g => g.First()).ToList();
        var added = new List<ModBrowser.AddedMod>();
        var missing = new List<MissingMod>();
        var lk = new object();
        int count = 0, fromPc = 0, done = 0;
        var onPc = new Lazy<Dictionary<string, List<string>>>(() => IndexFiles(lookIn));
        using var gate = new SemaphoreSlim(ImportParallel);
        using var stop = new CancellationTokenSource();

        async Task One(CfFile f)
        {
            await gate.WaitAsync(stop.Token);
            string label = $"file {f.File}";
            try
            {
                var data = (await CfGetAsync($"/v1/mods/{f.Project}/files/{f.File}"))["data"]
                    ?? throw new InvalidOperationException("CurseForge doesn't know that file.");
                var name = Path.GetFileName(((string?)data["fileName"] ?? "").Replace('\\', '/'));
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.'))
                    throw new InvalidOperationException("its file name isn't usable");
                label = name;
                JsonNode? mod = null;
                async Task<JsonNode?> Mod() => mod ??= (await CfGetAsync($"/v1/mods/{f.Project}"))["data"];
                var gv = (data["gameVersions"] as JsonArray ?? new JsonArray()).Select(v => (string?)v);
                int? classId = null;
                if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    try { classId = (int?)(await Mod())?["classId"]; } catch (CurseForgeUnavailableException) { throw; } catch { }
                var folder = CfFolderFor(name, gv, classId);
                if (folder is null) return;   // a world or an addon a server pack has no place for
                var rel = $"{folder}/{name}";
                var dest = SafePath.SafeJoin(packDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var sha1 = CurseForge.Sha1(data);
                var url = (string?)data["downloadUrl"];
                if (CurseForge.IsCdnUrl(url))
                {
                    await DownloadFile(url!, dest, sha1);
                    lock (lk) { added.Add(new ModBrowser.AddedMod(rel, f.Project.ToString(), "curseforge", f.File, null)); count++; }
                    return;
                }
                // Its maker blocks other apps: maybe it's already on this PC (the same pack in the CurseForge app, Downloads…).
                if (FindOnPc(onPc.Value, name, sha1) is { } local)
                {
                    File.Copy(local, dest, overwrite: true);
                    lock (lk) { count++; fromPc++; }
                    return;
                }
                string title = name; string? site = null;
                try { var d = await Mod(); title = (string?)d?["name"] ?? name; site = CurseForge.SafeHttps((string?)d?["links"]?["websiteUrl"]); }
                catch (CurseForgeUnavailableException) { throw; } catch { }
                lock (lk) missing.Add(new MissingMod(title, site, name));
            }
            catch (CurseForgeUnavailableException) { stop.Cancel(); throw; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                lock (lk) missing.Add(new MissingMod(label, $"https://www.curseforge.com/projects/{f.Project}", label + " (" + e.Message.TrimEnd('.') + ")"));
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                onProgress(new("mods", label, (int)Math.Round(n * 100.0 / Math.Max(1, files.Count))));
            }
        }

        try { await Task.WhenAll(files.Select(One)); }
        catch (CurseForgeUnavailableException e) { throw new InvalidOperationException($"CurseForge can't be reached right now ({e.Message}), so the pack's mods can't be downloaded. Try again later."); }
        catch (OperationCanceledException) { throw new InvalidOperationException("CurseForge can't be reached right now, so the pack's mods can't be downloaded. Try again later."); }
        return new CfFetchResult(added, count, fromPc, missing.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>A CurseForge proxy call, tried again twice when the network hiccups (not when CurseForge is switched off).</summary>
    static async Task<JsonNode> CfGetAsync(string path)
    {
        for (int i = 0; ; i++)
        {
            try { return await CurseForge.GetAsync(path); }
            catch (CurseForgeUnavailableException) { throw; }
            catch (Exception) when (i < 2) { await Task.Delay(i == 0 ? 800 : 2500); }
        }
    }

    static Dictionary<string, List<string>> IndexFiles(IEnumerable<string> dirs)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirs)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(d))
                {
                    var n = Path.GetFileName(f);
                    if (!index.TryGetValue(n, out var l)) index[n] = l = new();
                    l.Add(f);
                }
            }
            catch { }
        }
        return index;
    }

    /// <summary>The same file on this PC: same name, and the same SHA-1 when CurseForge gives one.</summary>
    static string? FindOnPc(Dictionary<string, List<string>> index, string name, string? sha1)
    {
        if (!index.TryGetValue(name, out var paths)) return null;
        foreach (var p in paths)
        {
            try { if (sha1 is null || string.Equals(Http.Sha1Of(p), sha1, StringComparison.OrdinalIgnoreCase)) return p; }
            catch { }
        }
        return null;
    }
}
