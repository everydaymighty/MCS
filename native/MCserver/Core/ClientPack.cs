using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>
/// The player's side of a pack: puts the right mods and configs into a launcher's
/// game folder. Uses the pack's .mrpack when there is one (exact client mod list,
/// including client-only mods like minimaps), otherwise the server's mods and configs.
/// </summary>
public static class ClientPack
{
    public const string MrpackName = "client.mrpack";
    public const string MarkerName = "mcserver-pack.json";

    // Folders a server pack shares with the client.
    static readonly string[] SharedFolders = { "mods", "config", "defaultconfigs", "kubejs", "resourcepacks", "shaderpacks", "global_packs", "packmenu", "scripts" };

    public static bool HasExactClientList(string packDir) => File.Exists(Path.Combine(packDir, MrpackName));

    /// <summary>Install (or refresh) the pack's client files into gameDir. The old mods folder is kept as a backup once.</summary>
    public static async Task InstallIntoAsync(InstalledPack pack, string gameDir, Action<Progress>? onProgress = null)
    {
        onProgress ??= _ => { };
        Directory.CreateDirectory(gameDir);
        var mods = Path.Combine(gameDir, "mods");
        var backup = Path.Combine(gameDir, "mods.before-mcserver");
        var marker = Path.Combine(gameDir, MarkerName);
        if (Directory.Exists(mods) && !Directory.Exists(backup) && !File.Exists(marker))
            Directory.Move(mods, backup);
        else
            Deps.TryDeleteDir(mods);
        Directory.CreateDirectory(mods);

        var changes = ModBrowser.ReadChanges(pack.Dir);
        // CurseForge mods whose jar didn't come along: get the exact file that was added.
        if (changes.Added.Any(a => a.Source == "curseforge" && !File.Exists(SafePath.SafeJoin(pack.Dir, a.Path))))
        {
            onProgress(new("mods", "getting mods from CurseForge"));
            await CurseForge.FetchMissingAsync(pack);
        }
        var mrpack = Path.Combine(pack.Dir, MrpackName);
        if (File.Exists(mrpack))
        {
            JsonNode manifest;
            using (var zip = ZipFile.OpenRead(mrpack))
            {
                var e = zip.GetEntry("modrinth.index.json") ?? throw new InvalidDataException("The pack's .mrpack is damaged.");
                using (var s = e.Open()) manifest = (await JsonNode.ParseAsync(s))!;
                onProgress(new("overrides", "configs"));
                Extract(zip, "overrides/", gameDir);
                Extract(zip, "client-overrides/", gameDir);
            }
            var files = (manifest["files"]?.AsArray() ?? new JsonArray())
                .Where(f => (string?)f!["env"]?["client"] != "unsupported" && !changes.Removed.Contains((string)f!["path"]!)).ToList();
            for (int i = 0; i < files.Count; i++)
            {
                var f = files[i]!;
                var rel = (string)f["path"]!;
                var dest = SafePath.SafeJoin(gameDir, rel);
                onProgress(new("mods", rel, (int)Math.Round((i + 1) * 100.0 / files.Count)));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                // Reuse the server's copy of the same file when we already have it.
                var local = Path.Combine(pack.Dir, rel.Replace('/', Path.DirectorySeparatorChar));
                var sha1 = (string?)f["hashes"]?["sha1"];
                if (File.Exists(local) && sha1 is not null && Http.Sha1Of(local) == sha1) { File.Copy(local, dest, true); continue; }
                Exception? last = null;
                foreach (var url in f["downloads"]?.AsArray().Select(u => (string)u!) ?? Enumerable.Empty<string>())
                {
                    try { await Http.DownloadToAsync(url, dest, null, sha1); last = null; break; }
                    catch (Exception ex) { last = ex; }
                }
                if (last is not null) throw new HttpRequestException($"Couldn't download {rel}: {last.Message}");
            }
            // Mods added in MCserver on top of the .mrpack list.
            foreach (var a in changes.Added)
            {
                var src = SafePath.SafeJoin(pack.Dir, a.Path);
                if (File.Exists(src)) File.Copy(src, Path.Combine(mods, Path.GetFileName(src)), true);
            }
        }
        else
        {
            onProgress(new("mods", "copying the pack's mods and configs"));
            foreach (var folder in SharedFolders)
            {
                var src = Path.Combine(pack.Dir, folder);
                if (Directory.Exists(src)) CopyDir(src, Path.Combine(gameDir, folder));
            }
        }

        // Client-only mods the server never loads.
        var clientMods = Path.Combine(pack.Dir, ModBrowser.ClientModsFolder);
        if (Directory.Exists(clientMods))
            foreach (var jar in Directory.EnumerateFiles(clientMods, "*.jar"))
                File.Copy(jar, Path.Combine(mods, Path.GetFileName(jar)), true);

        // Our own mod (built in MC2\mod\dist), so the game can talk to MCserver.
        PlaceOwnMod(mods, pack.Meta);

        // Prism/MultiMC instances: keep the instance's loader version the same as the pack's.
        SyncMmcLoader(gameDir, pack.Meta);

        File.WriteAllText(marker, JsonSerializer.Serialize(new { slug = pack.Slug, title = pack.Title, installedAt = pack.Meta?.InstalledAt }, Http.JsonOpts));
        onProgress(new("done"));
    }

    // Older names of our mod; any of these in a mods folder is replaced with the current jar.
    static readonly string[] OwnModPrefixes = { "mono-", "mcserverlink-" };

    /// <summary>
    /// Our own mod jar (everything in MC2\mod\dist is built into the exe) that fits this pack's
    /// loader and game version. File names look like mono-loader-mcversion.jar.
    /// </summary>
    public static (string name, byte[] bytes)? OwnModJar(PackMeta? meta)
    {
        if (meta?.Loader is null || meta.McVersion is null) return null;
        var loader = meta.Loader == "quilt" ? "fabric" : meta.Loader;
        var asm = typeof(ClientPack).Assembly;
        var jars = asm.GetManifestResourceNames().Where(n => n.StartsWith("ownmod/") && n.EndsWith(".jar")).ToList();
        var fits = jars.Where(n => Path.GetFileName(n).Contains($"-{loader}-", StringComparison.OrdinalIgnoreCase)
                                && (Path.GetFileName(n).Contains($"-{meta.McVersion}-", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(n).EndsWith($"-{meta.McVersion}.jar", StringComparison.OrdinalIgnoreCase))).ToList();
        if (fits.Count == 0 && jars.Count == 1 && meta.McVersion == "1.21.1") fits = jars;
        // Prefer the current name over the old mcserverlink one.
        var res = fits.OrderBy(n => Path.GetFileName(n).StartsWith("mcserverlink-") ? 1 : 0).FirstOrDefault();
        if (res is null) return null;
        using var s = asm.GetManifestResourceStream(res)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return (Path.GetFileName(res), ms.ToArray());
    }

    /// <summary>Put our own mod into a mods folder, replacing older copies. Used for players and for the server.</summary>
    public static void PlaceOwnMod(string modsDir, PackMeta? meta)
    {
        if (OwnModJar(meta) is not { } jar) return;
        Directory.CreateDirectory(modsDir);
        foreach (var old in Directory.EnumerateFiles(modsDir, "*.jar"))
        {
            var n = Path.GetFileName(old);
            if (n != jar.name && OwnModPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                try { File.Delete(old); } catch { }
        }
        var dest = Path.Combine(modsDir, jar.name);
        if (!File.Exists(dest) || new FileInfo(dest).Length != jar.bytes.Length) File.WriteAllBytes(dest, jar.bytes);
    }
    static readonly Dictionary<string, string> LoaderUids = new()
    {
        ["neoforge"] = "net.neoforged", ["forge"] = "net.minecraftforge",
        ["fabric"] = "net.fabricmc.fabric-loader", ["quilt"] = "org.quiltmc.quilt-loader",
    };

    static void SyncMmcLoader(string gameDir, PackMeta? meta)
    {
        try
        {
            if (meta?.Loader is null || meta.LoaderVersion is null or "bundled" || !LoaderUids.TryGetValue(meta.Loader, out var uid)) return;
            var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(gameDir).TrimEnd('\\', '/'))!, "mmc-pack.json");
            if (!File.Exists(file)) return;
            var j = JsonNode.Parse(File.ReadAllText(file))!;
            var comp = j["components"]?.AsArray().FirstOrDefault(c => (string?)c?["uid"] == uid);
            if (comp is null || (string?)comp["version"] == meta.LoaderVersion) return;
            comp["version"] = meta.LoaderVersion;
            comp.AsObject().Remove("cachedVersion");
            File.WriteAllText(file, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>Which pack (and which copy of it) a game folder was set up with, if any.</summary>
    public static (string slug, string? installedAt)? ReadMarker(string gameDir)
    {
        try
        {
            var path = Path.Combine(gameDir, MarkerName);
            if (!File.Exists(path)) return null;
            var n = JsonNode.Parse(File.ReadAllText(path));
            var slug = (string?)n?["slug"];
            return slug is null ? null : (slug, (string?)n!["installedAt"]);
        }
        catch { return null; }
    }

    static void Extract(ZipArchive zip, string prefix, string dest)
    {
        foreach (var e in zip.Entries)
        {
            if (!e.FullName.StartsWith(prefix) || e.FullName.EndsWith('/')) continue;
            var rel = e.FullName[prefix.Length..];
            if (rel.Length == 0) continue;
            var outPath = SafePath.SafeJoin(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            e.ExtractToFile(outPath, true);
        }
    }

    static void CopyDir(string src, string dest)
    {
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(src, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}
