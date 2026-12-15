using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

public class LaunchInfo
{
    public string Kind { get; set; } = "jar";   // "jar" | "args"
    public string? Jar { get; set; }
    public string? Base { get; set; }
}

/// <summary>pack-meta.json — same shape the Electron app writes, so installs carry over.</summary>
public class PackMeta
{
    public string Slug { get; set; } = "";
    public string? Title { get; set; }
    public string? McVersion { get; set; }
    public string? Loader { get; set; }
    public string? LoaderVersion { get; set; }
    public LaunchInfo? Launch { get; set; }
    public string? ServerJar { get; set; }
    public int? MemoryMb { get; set; }
    public string? Source { get; set; }
    public string? InstalledAt { get; set; }
    /// <summary>Modrinth project and version this came from (for the Update button).</summary>
    public string? ModrinthProject { get; set; }
    public string? ModrinthVersionId { get; set; }
    public string? VersionNumber { get; set; }

    /// <summary>When this copy was installed or updated; the group keeps the newest one.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset Revision => DateTimeOffset.TryParse(InstalledAt, out var d) ? d : DateTimeOffset.MinValue;
}

public record InstalledPack(string Slug, string Dir, bool Ready, PackMeta? Meta)
{
    public string Title => Meta?.Title ?? Slug;
}

public record SearchHit(string Id, string Slug, string Title, string Description, long Downloads, string? Icon);

public record Progress(string Stage, string? Detail = null, int? Pct = null);

public record ServerPackInfo(string Prefix, string Loader, string LoaderVersion, string McVersion, string? InstallerEntry, int MemoryMb, string? LaunchJar = null);

/// <summary>Modrinth modpacks (.mrpack) and CurseForge-style server packs (All the Mods 10 etc.).</summary>
public static partial class Packs
{
    const string ModrinthApi = "https://api.modrinth.com/v2";
    const string FabricMeta = "https://meta.fabricmc.net/v2";
    const string NeoForgeMaven = "https://maven.neoforged.net/releases/net/neoforged/neoforge";
    const string ForgeMaven = "https://maven.minecraftforge.net/net/minecraftforge/forge";
    const string ArgsFile = "win_args.txt";

    // ------------------------------------------------------------------ public

    public static Task<List<SearchHit>> SearchAsync(string query) => ModrinthPacksAsync(query, "relevance", 20);

    /// <summary>0.9.26: the most downloaded modpacks on Modrinth, for the bottom of the Packs page.</summary>
    public static Task<List<SearchHit>> PopularAsync(int limit = 20) => ModrinthPacksAsync("", "downloads", limit);

    static async Task<List<SearchHit>> ModrinthPacksAsync(string query, string index, int limit)
    {
        var url = $"{ModrinthApi}/search?query={Uri.EscapeDataString(query)}&index={index}"
                + $"&facets={Uri.EscapeDataString("[[\"project_type:modpack\"]]")}&limit={limit}";
        var data = await Http.GetJsonAsync(url);
        return data["hits"]!.AsArray().Select(h => new SearchHit(
            (string)h!["project_id"]!, (string)h["slug"]!, (string?)h["title"] ?? "",
            (string?)h["description"] ?? "", (long?)h["downloads"] ?? 0, (string?)h["icon_url"])).ToList();
    }

    // ------------------------------------------------------------------ the Packs page's order (0.9.26)

    /// <summary>A pack we made: New pack, or Make a pack from a launcher's modpack. A friend's made pack keeps this when we get it.</summary>
    public static bool IsMade(InstalledPack p) => p.Meta?.Source == "created";

    /// <summary>Your packs as the Packs page lists them: the ones we made first, then the rest, each part by name.</summary>
    public static List<InstalledPack> OrderForPage(IEnumerable<InstalledPack> packs) => packs
        .OrderBy(p => IsMade(p) ? 0 : 1)
        .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Popular packs minus the ones already in Your packs (same Modrinth project, or same slug), at most <paramref name="take"/>.</summary>
    public static List<SearchHit> PopularNotInstalled(IEnumerable<SearchHit> popular, IEnumerable<InstalledPack> installed, int take)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in installed)
        {
            have.Add(p.Slug);
            if (p.Meta?.ModrinthProject is { } id) have.Add(id);
        }
        return popular.Where(h => !have.Contains(h.Id) && !have.Contains(h.Slug)).Take(take).ToList();
    }

    public static async Task<PackMeta> InstallPackAsync(string packId, Action<Progress> onProgress)
    {
        onProgress(new("metadata"));
        var project = await Http.GetJsonAsync($"{ModrinthApi}/project/{Uri.EscapeDataString(packId)}");
        var versions = (await Http.GetJsonAsync($"{ModrinthApi}/project/{Uri.EscapeDataString(packId)}/version")).AsArray();
        if (versions.Count == 0) throw new InvalidOperationException($"Pack {packId} has no published versions");
        var latestVersion = versions[0]!;
        var files = latestVersion["files"]!.AsArray();
        var file = files.FirstOrDefault(f => ((string?)f!["filename"] ?? "").EndsWith(".mrpack"))
                ?? files.FirstOrDefault(f => (bool?)f!["primary"] == true) ?? files.FirstOrDefault()
                ?? throw new InvalidOperationException("No .mrpack file in this version");

        var slug = (string)project["slug"]!;
        if (!SafePath.IsSafeSlug(slug)) slug = Slugify(slug);
        var packDir = Path.Combine(Paths.Packs, slug);
        Directory.CreateDirectory(packDir);
        var mrpack = Path.Combine(packDir, "_pack.mrpack");
        onProgress(new("download", (string?)file!["filename"]));
        await Http.DownloadToAsync((string)file["url"]!, mrpack, pct => onProgress(new("download", (string?)file["filename"], pct)));
        var meta = await InstallFromMrpackAsync(mrpack, slug, (string?)project["title"] ?? slug, onProgress, deleteSource: true);
        meta.Source = "modrinth";
        meta.ModrinthProject = (string?)project["id"];
        meta.ModrinthVersionId = (string?)latestVersion["id"];
        meta.VersionNumber = (string?)latestVersion["version_number"];
        WriteMeta(packDir, meta);
        return meta;
    }

    /// <summary>Install from a .mrpack the user exported (e.g. from the Modrinth App).</summary>
    public static Task<PackMeta> InstallFromFileAsync(string filePath, Action<Progress> onProgress)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException($"File not found: {filePath}");
        if (!filePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Please pick a .mrpack file (export one from the Modrinth App: ⋯ → Export).");
        var baseName = Path.GetFileNameWithoutExtension(filePath);
        return InstallFromMrpackAsync(filePath, Slugify(baseName), baseName, onProgress, deleteSource: false);
    }

    static async Task<PackMeta> InstallFromMrpackAsync(string mrpackPath, string slug, string title,
        Action<Progress> onProgress, bool deleteSource)
    {
        var packDir = Path.Combine(Paths.Packs, slug);
        Directory.CreateDirectory(packDir);

        onProgress(new("extract"));
        JsonNode manifest;
        using (var zip = ZipFile.OpenRead(mrpackPath))
        {
            var entry = zip.GetEntry("modrinth.index.json") ?? throw new InvalidDataException("Not a valid .mrpack (missing modrinth.index.json)");
            using (var s = entry.Open()) manifest = (await JsonNode.ParseAsync(s))!;

            // Reinstall/update: drop the old mods so removed ones don't linger. Worlds and configs stay.
            ClearMods(packDir);
            ExtractOverrides(zip, packDir, "overrides", onProgress);
            ExtractOverrides(zip, packDir, "server-overrides", onProgress);
        }

        var serverFiles = (manifest["files"]?.AsArray() ?? new JsonArray())
            .Where(f => (string?)f!["env"]?["server"] != "unsupported").ToList();
        for (int i = 0; i < serverFiles.Count; i++)
        {
            var f = serverFiles[i]!;
            var rel = (string)f["path"]!;
            var dest = SafePath.SafeJoin(packDir, rel);
            onProgress(new("mods", rel, (int)Math.Round((i + 1) * 100.0 / serverFiles.Count)));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var urls = f["downloads"]?.AsArray().Select(u => (string)u!).ToList() ?? new();
            await DownloadWithFallbackAsync(urls, dest, (string?)f["hashes"]?["sha1"], rel);
        }

        onProgress(new("loader"));
        var deps = manifest["dependencies"] as JsonObject ?? new JsonObject();
        var mc = (string?)deps["minecraft"] ?? throw new InvalidDataException("Pack manifest missing minecraft version");
        string loader, loaderVersion; LaunchInfo launch;
        if (deps["fabric-loader"] is { } fl)
        {
            loader = "fabric"; loaderVersion = (string)fl!;
            var jar = await DownloadFabricServerJarAsync(mc, loaderVersion, packDir);
            launch = new LaunchInfo { Kind = "jar", Jar = Path.GetFileName(jar) };
        }
        else if (deps["neoforge"] is { } nf)
        {
            loader = "neoforge"; loaderVersion = (string)nf!;
            launch = new LaunchInfo { Kind = "args", Base = await InstallNeoForgeAsync(mc, loaderVersion, packDir, onProgress, null) };
        }
        else if (deps["forge"] is { } fg)
        {
            loader = "forge"; loaderVersion = (string)fg!;
            launch = new LaunchInfo { Kind = "args", Base = await InstallForgeAsync(mc, loaderVersion, packDir, onProgress, null) };
        }
        else if (deps["quilt-loader"] is { } ql)
        {
            loader = "quilt"; loaderVersion = (string)ql!;
            launch = new LaunchInfo { Kind = "jar", Jar = await InstallQuiltServerAsync(mc, loaderVersion, packDir, onProgress) };
        }
        else
            throw new InvalidDataException($"Unknown loader in dependencies: {deps.ToJsonString()}");

        var meta = new PackMeta
        {
            Slug = slug, Title = title, McVersion = mc, Loader = loader, LoaderVersion = loaderVersion,
            Launch = launch, ServerJar = launch.Kind == "jar" ? launch.Jar : null,
            InstalledAt = DateTime.UtcNow.ToString("o"),
        };
        WriteMeta(packDir, meta);
        // Keep the .mrpack: it lists the client-side mods, so players' launchers get exactly the right set.
        var keep = Path.Combine(packDir, ClientPack.MrpackName);
        if (!string.Equals(Path.GetFullPath(mrpackPath), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
            File.Copy(mrpackPath, keep, overwrite: true);
        if (deleteSource) { try { File.Delete(mrpackPath); } catch { } }
        onProgress(new("done"));
        return meta;
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NonAlnum();

    /// <summary>A filesystem/network-safe slug from any pack name.</summary>
    public static string Slugify(string name)
    {
        var s = NonAlnum().Replace(name.ToLowerInvariant(), "-").Trim('-');
        return s.Length > 0 ? s : "custom-pack";
    }

    public static List<InstalledPack> ListInstalled()
    {
        if (!Directory.Exists(Paths.Packs)) return new();
        return Directory.GetDirectories(Paths.Packs)
            .Where(dir => !Path.GetFileName(dir).StartsWith('_'))
            .Select(dir => (dir, meta: ReadMeta(dir)))
            .Select(x => new InstalledPack(Path.GetFileName(x.dir), x.dir, x.meta is not null, x.meta))
            .OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Latest Modrinth version (id, number) for a pack installed from Modrinth, or null.</summary>
    /// <summary>Loader versions that work with the pack's Minecraft version, newest first.</summary>
    public static async Task<List<string>> LoaderVersionsAsync(PackMeta meta)
    {
        var mc = meta.McVersion ?? throw new InvalidOperationException("Unknown Minecraft version.");
        switch (meta.Loader)
        {
            case "neoforge":
            {
                // NeoForge 21.1.x is for Minecraft 1.21.1, 21.0.x for 1.21, 20.4.x for 1.20.4…
                var parts = mc.Split('.');
                var prefix = parts.Length >= 2 ? $"{parts[1]}.{(parts.Length >= 3 ? parts[2] : "0")}." : mc;
                var all = (await Http.GetJsonAsync("https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge"))["versions"]!.AsArray()
                    .Select(v => (string)v!).Where(v => v.StartsWith(prefix) && !v.Contains("beta")).ToList();
                return all.OrderByDescending(v => int.TryParse(v[prefix.Length..].Split('-')[0], out var n) ? n : 0).ToList();
            }
            case "forge":
            {
                var j = await Http.GetJsonAsync("https://files.minecraftforge.net/net/minecraftforge/forge/maven-metadata.json");
                return (j[mc]?.AsArray() ?? new JsonArray()).Select(v => ((string)v!)[(mc.Length + 1)..]).Reverse().ToList();
            }
            case "fabric":
                return (await Http.GetJsonAsync($"https://meta.fabricmc.net/v2/versions/loader/{mc}")).AsArray()
                    .Select(v => (string)v!["loader"]!["version"]!).ToList();
            case "quilt":
                return (await Http.GetJsonAsync($"https://meta.quiltmc.org/v3/versions/loader/{mc}")).AsArray()
                    .Select(v => (string)v!["loader"]!["version"]!).Where(v => !v.Contains("beta")).ToList();
            default:
                return new();
        }
    }

    /// <summary>Switch the pack's server to another loader version. Mods, configs and the world stay.</summary>
    public static async Task<PackMeta> ChangeLoaderVersionAsync(InstalledPack pack, string version, Action<Progress> onProgress)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var launch = await InstallLoaderAsync(meta.McVersion!, meta.Loader, version, pack.Dir, onProgress);
        meta.LoaderVersion = version;
        meta.Launch = launch;
        meta.ServerJar = launch.Kind == "jar" ? launch.Jar : null;
        meta.InstalledAt = DateTime.UtcNow.ToString("o");    // friends and linked instances pick it up
        WriteMeta(pack.Dir, meta);
        onProgress(new("done"));
        return meta;
    }

    /// <summary>Install a loader's server into packDir, the same way imports and version switches do.</summary>
    internal static async Task<LaunchInfo> InstallLoaderAsync(string mc, string? loader, string version, string packDir, Action<Progress> onProgress) => loader switch
    {
        "neoforge" => new LaunchInfo { Kind = "args", Base = await InstallNeoForgeAsync(mc, version, packDir, onProgress, null) },
        "forge" => new LaunchInfo { Kind = "args", Base = await InstallForgeAsync(mc, version, packDir, onProgress, null) },
        "fabric" => new LaunchInfo { Kind = "jar", Jar = Path.GetFileName(await DownloadFabricServerJarAsync(mc, version, packDir)) },
        "quilt" => new LaunchInfo { Kind = "jar", Jar = await InstallQuiltServerAsync(mc, version, packDir, onProgress) },
        _ => throw new InvalidOperationException("This pack's loader can't be changed here."),
    };

    public static async Task<(string id, string number)?> LatestModrinthVersionAsync(PackMeta meta)
    {
        if (meta.ModrinthProject is null) return null;
        var versions = (await Http.GetJsonAsync($"{ModrinthApi}/project/{Uri.EscapeDataString(meta.ModrinthProject)}/version")).AsArray();
        if (versions.Count == 0) return null;
        return ((string)versions[0]!["id"]!, (string?)versions[0]!["version_number"] ?? "");
    }

    public static PackMeta? ReadMeta(string packDir)
    {
        try
        {
            var path = Path.Combine(packDir, "pack-meta.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<PackMeta>(File.ReadAllText(path), Http.JsonOpts) : null;
        }
        catch { return null; }
    }

    internal static void WriteMeta(string packDir, PackMeta meta) =>
        File.WriteAllText(Path.Combine(packDir, "pack-meta.json"), JsonSerializer.Serialize(meta, Http.JsonOpts));

    // ------------------------------------------------------------------ helpers

    static async Task DownloadWithFallbackAsync(List<string> urls, string dest, string? sha1, string label)
    {
        if (urls.Count == 0) throw new InvalidDataException($"No download URLs for {label}");
        Exception? last = null;
        foreach (var url in urls)
        {
            try { await Http.DownloadToAsync(url, dest, null, sha1); return; }
            catch (Exception e) { last = e; }
        }
        throw new HttpRequestException($"All mirrors failed for {label}: {last?.Message}");
    }

    static void ExtractOverrides(ZipArchive zip, string packDir, string folder, Action<Progress> onProgress)
    {
        var prefix = folder + "/";
        var entries = zip.Entries.Where(e => e.FullName.StartsWith(prefix) && !e.FullName.EndsWith('/')).ToList();
        if (entries.Count == 0) return;
        onProgress(new("overrides", folder));
        foreach (var e in entries)
        {
            var rel = e.FullName[prefix.Length..];
            if (rel.Length == 0) continue;
            var dest = SafePath.SafeJoin(packDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, overwrite: true);
        }
    }

    static void ClearMods(string packDir) => Deps.TryDeleteDir(Path.Combine(packDir, "mods"));

    static Task<string> InstallNeoForgeAsync(string mc, string neo, string packDir, Action<Progress> p, string? localInstaller)
    {
        var url = $"{NeoForgeMaven}/{neo}/neoforge-{neo}-installer.jar";
        var b = $"libraries/net/neoforged/neoforge/{neo}";
        return RunLoaderInstallerAsync("NeoForge", url, b, packDir, p, localInstaller, mc);
    }

    static Task<string> InstallForgeAsync(string mc, string forge, string packDir, Action<Progress> p, string? localInstaller)
    {
        var combined = $"{mc}-{forge}";
        var url = $"{ForgeMaven}/{combined}/forge-{combined}-installer.jar";
        var b = $"libraries/net/minecraftforge/forge/{combined}";
        return RunLoaderInstallerAsync("Forge", url, b, packDir, p, localInstaller, mc);
    }

    static async Task<string> RunLoaderInstallerAsync(string label, string url, string argsBase, string packDir,
        Action<Progress> onProgress, string? localInstaller, string mc)
    {
        var installer = Path.Combine(packDir, "_loader-installer.jar");
        if (localInstaller is not null && File.Exists(localInstaller))
            File.Copy(localInstaller, installer, overwrite: true);
        else
        {
            onProgress(new("loader", $"downloading {label} installer"));
            await Http.DownloadToAsync(url, installer);
        }

        onProgress(new("loader", $"running {label} installer (this can take a minute)"));
        var java = await Deps.EnsureJavaAsync(Deps.RequiredJavaFor(mc), d => onProgress(new("java", d)));
        await RunJavaAsync(java, new[] { "-jar", installer, "--installServer" }, packDir);

        var argsPath = Path.Combine(packDir, argsBase, ArgsFile);
        if (!File.Exists(argsPath))
            throw new InvalidOperationException($"{label} install finished but {argsBase}/{ArgsFile} is missing. The installer may have failed.");
        try { File.Delete(installer); } catch { }
        try { File.Delete(Path.Combine(packDir, "installer.log")); } catch { }
        return argsBase;
    }

    static async Task RunJavaAsync(string java, string[] args, string cwd)
    {
        var psi = new ProcessStartInfo(java)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var tail = new StringBuilder();
        void Grab(string? line) { if (line is null) return; lock (tail) { tail.AppendLine(line); if (tail.Length > 4000) tail.Remove(0, tail.Length - 2000); } }
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => Grab(e.Data);
        p.ErrorDataReceived += (_, e) => Grab(e.Data);
        try { p.Start(); }
        catch (Exception e) { throw new InvalidOperationException("Java failed to start: " + e.Message); }
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"Installer exited with code {p.ExitCode}.\n{tail.ToString().Trim()}");
    }

    static async Task<string> DownloadFabricServerJarAsync(string mc, string loaderVersion, string packDir)
    {
        var installers = (await Http.GetJsonAsync($"{FabricMeta}/versions/installer")).AsArray();
        var iv = (string?)installers.FirstOrDefault(i => (bool?)i!["stable"] == true)?["version"] ?? (string)installers[0]!["version"]!;
        var url = $"{FabricMeta}/versions/loader/{Uri.EscapeDataString(mc)}/{Uri.EscapeDataString(loaderVersion)}/{Uri.EscapeDataString(iv)}/server/jar";
        var dest = Path.Combine(packDir, "server.jar");
        await Http.DownloadToAsync(url, dest);
        return dest;
    }

    // ------------------------------------------------------------------ server packs

    /// <summary>Files a re-import must not clobber: the world and the user's own settings.</summary>
    [GeneratedRegex(@"^(world(\.previous)?/|server\.properties$|eula\.txt$|ops\.json$|whitelist\.json$|banned-(players|ips)\.json$)")]
    private static partial Regex KeepOnReimport();

    /// <summary>Work out what a server-pack zip needs. Reads only; writes nothing.</summary>
    public static ServerPackInfo InspectServerPack(ZipArchive zip)
    {
        var files = zip.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => e.FullName.Replace('\\', '/')).ToList();
        if (files.Count == 0) throw new InvalidDataException("This zip is empty.");

        var firstDir = files[0].Contains('/') ? files[0].Split('/')[0] + "/" : "";
        var prefix = firstDir.Length > 0 && files.All(f => f.StartsWith(firstDir)) ? firstDir : "";
        var rel = files.Select(f => f[prefix.Length..]).ToList();

        if (rel.Contains("modrinth.index.json"))
            throw new InvalidDataException("This is a Modrinth pack — rename it to .mrpack and use \"Install .mrpack\" instead.");
        if (!rel.Any(f => f.StartsWith("mods/")))
            throw new InvalidDataException("No mods/ folder found. Pick the pack's SERVER files zip (on CurseForge: Files → the version → Additional Files → Server Pack).");

        string ReadText(string name)
        {
            var e = zip.Entries.FirstOrDefault(x => x.FullName.Replace('\\', '/') == prefix + name);
            if (e is null) return "";
            using var r = new StreamReader(e.Open());
            return r.ReadToEnd();
        }

        var scriptText = string.Join("\n", rel
            .Where(f => !f.Contains('/') && Regex.IsMatch(f, @"\.(sh|bat|cmd|ps1|txt|cfg|properties)$", RegexOptions.IgnoreCase))
            .Select(ReadText));
        string? Variable(string name)
        {
            var m = Regex.Match(scriptText, $"(?:^|\\s|set\\s+)\"?{name}\\s*=\\s*\"?([0-9A-Za-z._-]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        string? loader = null, loaderVersion = null, installerEntry = null;
        var mc = Variable("MINECRAFT_VERSION") ?? Variable("MC_VERSION");

        var neoJar = rel.FirstOrDefault(f => Regex.IsMatch(f, @"^neoforge-[0-9][\w.-]*-installer\.jar$", RegexOptions.IgnoreCase));
        var forgeJar = rel.FirstOrDefault(f => Regex.IsMatch(f, @"^forge-[0-9][\w.-]*-installer\.jar$", RegexOptions.IgnoreCase));
        if (neoJar is not null)
        {
            loader = "neoforge";
            loaderVersion = Regex.Replace(Regex.Replace(neoJar, "^neoforge-", "", RegexOptions.IgnoreCase), @"-installer\.jar$", "", RegexOptions.IgnoreCase);
            installerEntry = prefix + neoJar;
        }
        else if (Variable("NEOFORGE_VERSION") is { } nv) { loader = "neoforge"; loaderVersion = nv; }
        else if (forgeJar is not null)
        {
            loader = "forge";
            var combined = Regex.Replace(Regex.Replace(forgeJar, "^forge-", "", RegexOptions.IgnoreCase), @"-installer\.jar$", "", RegexOptions.IgnoreCase);
            var dash = combined.IndexOf('-');
            mc ??= combined[..dash];
            loaderVersion = combined[(dash + 1)..];
            installerEntry = prefix + forgeJar;
        }
        else if (Variable("FORGE_VERSION") is { } fv) { loader = "forge"; loaderVersion = fv; }
        else
        {
            var lib = rel.FirstOrDefault(f => Regex.IsMatch(f, @"^libraries/net/neoforged/neoforge/[^/]+/(unix|win)_args\.txt$"));
            if (lib is not null) { loader = "neoforge"; loaderVersion = lib.Split('/')[4]; }
        }

        // Fabric / Quilt server packs ship a small launcher jar instead of an installer.
        string? launchJar = null;
        if (loader is null)
        {
            var fabricLauncher = rel.Select(f => Regex.Match(f, @"^fabric-server-mc\.([0-9][\w.\-]*?)-loader\.([0-9][\w.\-]*?)-launcher\.[\w.\-]+\.jar$", RegexOptions.IgnoreCase)).FirstOrDefault(m => m.Success);
            if (fabricLauncher is not null)
            {
                loader = "fabric"; mc ??= fabricLauncher.Groups[1].Value; loaderVersion = fabricLauncher.Groups[2].Value;
                launchJar = fabricLauncher.Value;
            }
            else if (rel.FirstOrDefault(f => f.Equals("quilt-server-launch.jar", StringComparison.OrdinalIgnoreCase)) is { } q)
            {
                loader = "quilt"; launchJar = q; loaderVersion = Variable("QUILT_VERSION") ?? Variable("QUILT_LOADER_VERSION") ?? "bundled";
            }
            else if (rel.FirstOrDefault(f => Regex.IsMatch(f, @"^fabric-server-launch(er)?\.jar$", RegexOptions.IgnoreCase)) is { } fj)
            {
                loader = "fabric"; launchJar = fj; loaderVersion = Variable("FABRIC_VERSION") ?? Variable("FABRIC_LOADER_VERSION") ?? "bundled";
            }
            if (launchJar is not null && mc is null && zip.Entries.FirstOrDefault(x => x.FullName.Replace('\\', '/') == prefix + "server.jar") is { } sj)
                mc = VanillaVersionOf(sj);
        }

        if (loader is null || loaderVersion is null)
            throw new InvalidDataException("Could not tell which mod loader this server pack uses. Looked for a NeoForge/Forge installer, a Fabric or Quilt server launcher, or NEOFORGE_VERSION / FORGE_VERSION in its start scripts.");
        if (loader == "neoforge" && mc is null) mc = McVersionFromNeoForge(loaderVersion);
        if (mc is null)
            throw new InvalidDataException($"Found {loader} {loaderVersion} but not the Minecraft version (MINECRAFT_VERSION) in the start scripts.");

        var memoryMb = 8192;
        var jvm = string.Join(" ", ReadText("user_jvm_args.txt").Split('\n').Where(l => !l.Trim().StartsWith('#')));
        var xmx = Regex.Match(jvm, "-Xmx(\\d+)([gGmM])");
        if (xmx.Success) memoryMb = int.Parse(xmx.Groups[1].Value) * (xmx.Groups[2].Value is "g" or "G" ? 1024 : 1);

        if (launchJar is not null && !xmx.Success) memoryMb = 4096;
        return new ServerPackInfo(prefix, loader, loaderVersion, mc, installerEntry, memoryMb, launchJar);
    }

    /// <summary>Read the Minecraft version from a vanilla server.jar's version.json.</summary>
    static string? VanillaVersionOf(ZipArchiveEntry serverJar)
    {
        try
        {
            var ms = new MemoryStream();
            using (var s = serverJar.Open()) s.CopyTo(ms);
            ms.Position = 0;
            using var inner = new ZipArchive(ms, ZipArchiveMode.Read);
            var v = inner.GetEntry("version.json");
            if (v is null) return null;
            using var vs = v.Open();
            return (string?)JsonNode.Parse(vs)?["id"];
        }
        catch { return null; }
    }

    /// <summary>Download the vanilla server.jar Fabric/Quilt launchers expect next to them.</summary>
    static async Task EnsureVanillaServerJarAsync(string mc, string packDir, Action<Progress> onProgress)
    {
        var dest = Path.Combine(packDir, "server.jar");
        if (File.Exists(dest)) return;
        onProgress(new("loader", $"downloading Minecraft {mc} server"));
        var manifest = await Http.GetJsonAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");
        var entry = manifest["versions"]!.AsArray().FirstOrDefault(v => (string?)v!["id"] == mc)
            ?? throw new InvalidDataException($"Minecraft {mc} isn't a version Mojang knows.");
        var version = await Http.GetJsonAsync((string)entry!["url"]!);
        var server = version["downloads"]?["server"] ?? throw new InvalidDataException($"Minecraft {mc} has no server download.");
        await Http.DownloadToAsync((string)server["url"]!, dest, null, (string?)server["sha1"]);
    }

    /// <summary>Install a Quilt server with the official Quilt installer (writes quilt-server-launch.jar + server.jar).</summary>
    static async Task<string> InstallQuiltServerAsync(string mc, string loaderVersion, string packDir, Action<Progress> onProgress)
    {
        onProgress(new("loader", "downloading the Quilt installer"));
        var installers = (await Http.GetJsonAsync("https://meta.quiltmc.org/v3/versions/installer")).AsArray();
        var iv = (string?)installers.FirstOrDefault()?["version"] ?? throw new InvalidDataException("Couldn't find the Quilt installer.");
        var url = (string?)installers.FirstOrDefault()?["url"]
            ?? $"https://maven.quiltmc.org/repository/release/org/quiltmc/quilt-installer/{iv}/quilt-installer-{iv}.jar";
        var installer = Path.Combine(packDir, "_quilt-installer.jar");
        await Http.DownloadToAsync(url, installer);
        onProgress(new("loader", "running the Quilt installer"));
        var java = await Deps.EnsureJavaAsync(Deps.RequiredJavaFor(mc), d => onProgress(new("java", d)));
        await RunJavaAsync(java, new[] { "-jar", installer, "install", "server", mc, loaderVersion, "--download-server", $"--install-dir={packDir}" }, packDir);
        try { File.Delete(installer); } catch { }
        var launch = Path.Combine(packDir, "quilt-server-launch.jar");
        if (!File.Exists(launch)) throw new InvalidOperationException("The Quilt installer finished but quilt-server-launch.jar is missing.");
        await EnsureVanillaServerJarAsync(mc, packDir, onProgress);
        return "quilt-server-launch.jar";
    }

    /// <summary>NeoForge 21.1.x → Minecraft 1.21.1, 20.4.x → 1.20.4, 21.0.x → 1.21.</summary>
    public static string? McVersionFromNeoForge(string v)
    {
        var p = v.Split('.');
        if (p.Length < 2 || !int.TryParse(p[0], out var maj) || !int.TryParse(p[1], out var min)) return null;
        if (maj <= 21) return min == 0 ? $"1.{maj}" : $"1.{maj}.{min}";
        return $"{maj}.{min}";
    }

    /// <summary>Import a CurseForge-style server pack zip. Everyone should import the same zip so the slug matches.</summary>
    public static async Task<PackMeta> ImportServerPackAsync(string zipPath, Action<Progress> onProgress)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException($"File not found: {zipPath}");
        if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Pick the server pack .zip file.");

        onProgress(new("extract"));
        var title = Path.GetFileNameWithoutExtension(zipPath);
        var slug = Slugify(title);
        var packDir = Path.Combine(Paths.Packs, slug);
        ServerPackInfo info;
        string? installerPath = null;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            info = InspectServerPack(zip);
            Directory.CreateDirectory(packDir);
            ClearMods(packDir);
            onProgress(new("overrides", "server files"));
            foreach (var e in zip.Entries)
            {
                var name = e.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                var rel = name[info.Prefix.Length..];
                if (rel.Length == 0) continue;
                var dest = SafePath.SafeJoin(packDir, rel);
                if (KeepOnReimport().IsMatch(rel) && File.Exists(dest)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, overwrite: true);
                if (info.InstallerEntry is not null && name == info.InstallerEntry) installerPath = dest;
            }
        }

        onProgress(new("loader", $"{info.Loader} {info.LoaderVersion}"));
        LaunchInfo launch;
        if (info.LaunchJar is not null)
        {
            // Fabric's all-in-one launcher fetches Minecraft itself; the plain launchers need server.jar beside them.
            if (!info.LaunchJar.StartsWith("fabric-server-mc.", StringComparison.OrdinalIgnoreCase))
                await EnsureVanillaServerJarAsync(info.McVersion, packDir, onProgress);
            launch = new LaunchInfo { Kind = "jar", Jar = info.LaunchJar };
        }
        else
        {
            var b = info.Loader == "neoforge"
                ? await InstallNeoForgeAsync(info.McVersion, info.LoaderVersion, packDir, onProgress, installerPath)
                : await InstallForgeAsync(info.McVersion, info.LoaderVersion, packDir, onProgress, installerPath);
            launch = new LaunchInfo { Kind = "args", Base = b };
        }

        var meta = new PackMeta
        {
            Slug = slug, Title = title, McVersion = info.McVersion, Loader = info.Loader, LoaderVersion = info.LoaderVersion,
            Launch = launch, ServerJar = launch.Kind == "jar" ? launch.Jar : null, MemoryMb = info.MemoryMb, Source = "server-pack",
            InstalledAt = DateTime.UtcNow.ToString("o"),
        };
        WriteMeta(packDir, meta);
        onProgress(new("done"));
        return meta;
    }
}


