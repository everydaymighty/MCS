using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

public enum LauncherKind { Official, Prism, MultiMC, ModrinthApp, CurseForge, ATLauncher, GDLauncher }

public record LauncherInstance(LauncherKind Launcher, string Name, string GameDir, string? McVersion, string? Loader, string? LoaderVersion)
{
    public (string slug, string? installedAt)? Linked => ClientPack.ReadMarker(GameDir);
}

public record LauncherInfo(LauncherKind Kind, string Name, string Root, List<LauncherInstance> Instances, bool CanCreate);

/// <summary>Finds Minecraft launchers on this PC, lists their instances, and sets packs up in them.</summary>
public static partial class Launchers
{
    static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DisplayName(LauncherKind k) => k switch
    {
        LauncherKind.Official => "Minecraft Launcher",
        LauncherKind.Prism => "Prism Launcher",
        LauncherKind.MultiMC => "MultiMC / PolyMC",
        LauncherKind.ModrinthApp => "Modrinth App",
        LauncherKind.CurseForge => "CurseForge",
        LauncherKind.ATLauncher => "ATLauncher",
        LauncherKind.GDLauncher => "GDLauncher",
        _ => k.ToString(),
    };

    public static string LoaderName(string? l) => l?.ToLowerInvariant() switch
    {
        "neoforge" => "NeoForge", "forge" => "Forge", "fabric" => "Fabric", "quilt" => "Quilt", "vanilla" => "Vanilla",
        null or "" => "", var x => char.ToUpper(x[0]) + x[1..],
    };

    public static List<LauncherInfo> Detect()
    {
        var list = new List<LauncherInfo>();
        void Try(Func<LauncherInfo?> f) { try { if (f() is { } l) list.Add(l); } catch { } }
        Try(DetectPrism);
        Try(DetectMultiMc);
        Try(DetectModrinth);
        Try(DetectCurseForge);
        Try(DetectAtLauncher);
        Try(DetectGdLauncher);
        Try(DetectOfficial);
        return list;
    }

    // ------------------------------------------------------------------ Prism / MultiMC

    static LauncherInfo? DetectPrism()
    {
        var root = new[] { Path.Combine(AppData, "PrismLauncher"), Path.Combine(LocalAppData, "Programs", "PrismLauncher"), OwnPrismDir }
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "prismlauncher.cfg")) || Directory.Exists(Path.Combine(d, "instances")));
        return root is null ? null : new LauncherInfo(LauncherKind.Prism, DisplayName(LauncherKind.Prism), root, MmcInstances(LauncherKind.Prism, MmcInstancesDir(root, "prismlauncher.cfg")), true);
    }

    static LauncherInfo? DetectMultiMc()
    {
        var root = new[] { Path.Combine(AppData, "PolyMC"), Path.Combine(LocalAppData, "Programs", "MultiMC"), Path.Combine(Home, "MultiMC"), @"C:\MultiMC" }
            .FirstOrDefault(d => Directory.Exists(Path.Combine(d, "instances")));
        if (root is null) return null;
        var cfg = File.Exists(Path.Combine(root, "polymc.cfg")) ? "polymc.cfg" : "multimc.cfg";
        return new LauncherInfo(LauncherKind.MultiMC, DisplayName(LauncherKind.MultiMC), root, MmcInstances(LauncherKind.MultiMC, MmcInstancesDir(root, cfg)), true);
    }

    static string MmcInstancesDir(string root, string cfgName)
    {
        var cfg = Path.Combine(root, cfgName);
        if (File.Exists(cfg))
        {
            var line = File.ReadLines(cfg).FirstOrDefault(l => l.StartsWith("InstanceDir="));
            if (line is not null)
            {
                var v = line["InstanceDir=".Length..].Trim();
                if (v.Length > 0) return Path.IsPathRooted(v) ? v : Path.Combine(root, v);
            }
        }
        return Path.Combine(root, "instances");
    }

    static readonly Dictionary<string, string> MmcLoaderUids = new()
    {
        ["net.fabricmc.fabric-loader"] = "fabric",
        ["org.quiltmc.quilt-loader"] = "quilt",
        ["net.minecraftforge"] = "forge",
        ["net.neoforged"] = "neoforge",
    };

    static List<LauncherInstance> MmcInstances(LauncherKind kind, string dir)
    {
        var list = new List<LauncherInstance>();
        if (!Directory.Exists(dir)) return list;
        foreach (var inst in Directory.GetDirectories(dir))
        {
            var cfg = Path.Combine(inst, "instance.cfg");
            if (!File.Exists(cfg)) continue;
            var name = File.ReadLines(cfg).FirstOrDefault(l => l.StartsWith("name="))?["name=".Length..] ?? Path.GetFileName(inst);
            string? mc = null, loader = null, lv = null;
            try
            {
                var pack = JsonNode.Parse(File.ReadAllText(Path.Combine(inst, "mmc-pack.json")));
                foreach (var c in pack?["components"]?.AsArray() ?? new JsonArray())
                {
                    var uid = (string?)c?["uid"];
                    if (uid == "net.minecraft") mc = (string?)c!["version"];
                    else if (uid is not null && MmcLoaderUids.TryGetValue(uid, out var l)) { loader = l; lv = (string?)c!["version"]; }
                }
            }
            catch { }
            var game = Directory.Exists(Path.Combine(inst, ".minecraft")) ? Path.Combine(inst, ".minecraft") : Path.Combine(inst, "minecraft");
            list.Add(new LauncherInstance(kind, name, game, mc, loader ?? (mc is null ? null : "vanilla"), lv));
        }
        return list;
    }

    /// <summary>Create a ready-to-play Prism/MultiMC instance for a pack. Prism downloads Minecraft and the loader on first launch.</summary>
    public static async Task<LauncherInstance> CreateMmcInstanceAsync(LauncherInfo launcher, InstalledPack pack, Action<Progress>? onProgress = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var dir = MmcInstancesDir(launcher.Root, launcher.Kind == LauncherKind.Prism ? "prismlauncher.cfg" : "multimc.cfg");
        var folderName = Regex.Replace(pack.Title, @"[^\w\- .]", "").Trim();
        if (folderName.Length == 0) folderName = pack.Slug;
        var inst = Path.Combine(dir, folderName);
        Directory.CreateDirectory(inst);

        var components = new JsonArray { new JsonObject { ["uid"] = "net.minecraft", ["version"] = meta.McVersion, ["important"] = true } };
        switch (meta.Loader)
        {
            case "fabric":
                components.Add(new JsonObject { ["uid"] = "net.fabricmc.intermediary", ["version"] = meta.McVersion, ["dependencyOnly"] = true });
                components.Add(new JsonObject { ["uid"] = "net.fabricmc.fabric-loader", ["version"] = await ResolveLoaderVersion(meta) });
                break;
            case "quilt":
                components.Add(new JsonObject { ["uid"] = "net.fabricmc.intermediary", ["version"] = meta.McVersion, ["dependencyOnly"] = true });
                components.Add(new JsonObject { ["uid"] = "org.quiltmc.quilt-loader", ["version"] = await ResolveLoaderVersion(meta) });
                break;
            case "forge":
                components.Add(new JsonObject { ["uid"] = "net.minecraftforge", ["version"] = meta.LoaderVersion });
                break;
            case "neoforge":
                components.Add(new JsonObject { ["uid"] = "net.neoforged", ["version"] = meta.LoaderVersion });
                break;
        }
        await File.WriteAllTextAsync(Path.Combine(inst, "mmc-pack.json"), new JsonObject { ["formatVersion"] = 1, ["components"] = components }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var cfg = Path.Combine(inst, "instance.cfg");
        if (!File.Exists(cfg))
        {
            var memMb = Math.Max(4096, Math.Min(meta.MemoryMb ?? 4096, 10240));
            await File.WriteAllTextAsync(cfg, string.Join("\n",
                "InstanceType=OneSix", $"name={pack.Title}", "iconKey=grass",
                "OverrideMemory=true", $"MaxMemAlloc={memMb}", "MinMemAlloc=1024", "notes=Set up by MCserver. It keeps the mods in sync with your friends.", ""));
        }
        var game = Directory.Exists(Path.Combine(inst, "minecraft")) ? Path.Combine(inst, "minecraft") : Path.Combine(inst, ".minecraft");
        await InstallPackAsync(pack, game, onProgress);
        return new LauncherInstance(launcher.Kind, pack.Title, game, meta.McVersion, meta.Loader, meta.LoaderVersion);
    }

    /// <summary>Put the pack's client files into a game folder (ClientPack), then its shader packs (0.9.9).</summary>
    public static async Task InstallPackAsync(InstalledPack pack, string gameDir, Action<Progress>? onProgress = null)
    {
        await ClientPack.InstallIntoAsync(pack, gameDir, onProgress);
        Shaders.SyncInto(pack, gameDir);
    }

    /// <summary>Server packs may only know "bundled"; ask the loader's meta for its newest version then.</summary>
    static async Task<string?> ResolveLoaderVersion(PackMeta meta)
    {
        if (meta.LoaderVersion is { } v && v != "bundled") return v;
        try
        {
            var url = meta.Loader == "quilt" ? "https://meta.quiltmc.org/v3/versions/loader" : "https://meta.fabricmc.net/v2/versions/loader";
            var arr = (await Http.GetJsonAsync(url)).AsArray();
            return (string?)(arr.FirstOrDefault(x => (bool?)x!["stable"] != false) ?? arr.FirstOrDefault())?["version"];
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ Modrinth App

    static LauncherInfo? DetectModrinth()
    {
        var root = new[] { Path.Combine(AppData, "ModrinthApp"), Path.Combine(AppData, "com.modrinth.theseus") }
            .FirstOrDefault(d => Directory.Exists(Path.Combine(d, "profiles")));
        if (root is null) return null;
        var list = new List<LauncherInstance>();
        foreach (var p in Directory.GetDirectories(Path.Combine(root, "profiles")))
        {
            string? mc = null, loader = null, lv = null, name = Path.GetFileName(p);
            try
            {
                // Older versions keep a profile.json; newer ones keep it in a database, so the name is all we know.
                var j = JsonNode.Parse(File.ReadAllText(Path.Combine(p, "profile.json")));
                name = (string?)j?["metadata"]?["name"] ?? name;
                mc = (string?)j?["metadata"]?["game_version"];
                loader = (string?)j?["metadata"]?["loader"];
                lv = (string?)j?["metadata"]?["loader_version"]?["id"];
            }
            catch { }
            list.Add(new LauncherInstance(LauncherKind.ModrinthApp, name, p, mc, loader, lv));
        }
        return new LauncherInfo(LauncherKind.ModrinthApp, DisplayName(LauncherKind.ModrinthApp), root, list, true);
    }

    /// <summary>Hand the pack's .mrpack to the Modrinth App, which imports it as a new instance.</summary>
    public static void OpenInModrinthApp(InstalledPack pack)
    {
        var mrpack = Path.Combine(pack.Dir, ClientPack.MrpackName);
        if (!File.Exists(mrpack)) throw new InvalidOperationException("This pack wasn't installed from a .mrpack, so the Modrinth App can't import it. Use \"Put the mods in\" on an instance instead.");
        var copy = Path.Combine(Path.GetTempPath(), Packs.Slugify(pack.Title) + ".mrpack");
        File.Copy(mrpack, copy, true);
        Process.Start(new ProcessStartInfo(copy) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ CurseForge / ATLauncher / GDLauncher

    static LauncherInfo? DetectCurseForge()
    {
        var dir = new[] { Path.Combine(Home, "curseforge", "minecraft", "Instances"), Path.Combine(Home, "Documents", "Curse", "Minecraft", "Instances") }
            .FirstOrDefault(Directory.Exists);
        if (dir is null) return null;
        var list = new List<LauncherInstance>();
        foreach (var inst in Directory.GetDirectories(dir))
        {
            string? mc = null, loader = null, lv = null, name = Path.GetFileName(inst);
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(Path.Combine(inst, "minecraftinstance.json")));
                name = (string?)j?["name"] ?? name;
                mc = (string?)j?["gameVersion"];
                var ml = (string?)j?["baseModLoader"]?["name"];   // e.g. "forge-47.2.0", "neoforge-21.1.77", "fabric-0.16.5-1.21.1"
                if (ml is not null)
                {
                    var dash = ml.IndexOf('-');
                    loader = dash > 0 ? ml[..dash].ToLowerInvariant() : ml;
                    lv = dash > 0 ? ml[(dash + 1)..] : null;
                }
            }
            catch { }
            list.Add(new LauncherInstance(LauncherKind.CurseForge, name, inst, mc, loader, lv));
        }
        return new LauncherInfo(LauncherKind.CurseForge, DisplayName(LauncherKind.CurseForge), dir, list, false);
    }

    static LauncherInfo? DetectAtLauncher()
    {
        var root = new[] { Path.Combine(AppData, "ATLauncher"), Path.Combine(Home, "ATLauncher") }.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "instances")));
        if (root is null) return null;
        var list = new List<LauncherInstance>();
        foreach (var inst in Directory.GetDirectories(Path.Combine(root, "instances")))
        {
            string? mc = null, loader = null, lv = null, name = Path.GetFileName(inst);
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(Path.Combine(inst, "instance.json")));
                name = (string?)j?["launcher"]?["name"] ?? name;
                mc = (string?)j?["id"];
                loader = ((string?)j?["launcher"]?["loaderVersion"]?["type"])?.ToLowerInvariant();
                lv = (string?)j?["launcher"]?["loaderVersion"]?["version"];
            }
            catch { }
            list.Add(new LauncherInstance(LauncherKind.ATLauncher, name, inst, mc, loader, lv));
        }
        return new LauncherInfo(LauncherKind.ATLauncher, DisplayName(LauncherKind.ATLauncher), root, list, false);
    }

    static LauncherInfo? DetectGdLauncher()
    {
        var dir = new[] { Path.Combine(AppData, "gdlauncher_carbon", "data", "instances"), Path.Combine(AppData, "gdlauncher_next", "instances") }
            .FirstOrDefault(Directory.Exists);
        if (dir is null) return null;
        var list = new List<LauncherInstance>();
        foreach (var inst in Directory.GetDirectories(dir))
        {
            var game = Directory.Exists(Path.Combine(inst, "instance")) ? Path.Combine(inst, "instance") : inst;
            list.Add(new LauncherInstance(LauncherKind.GDLauncher, Path.GetFileName(inst), game, null, null, null));
        }
        return new LauncherInfo(LauncherKind.GDLauncher, DisplayName(LauncherKind.GDLauncher), dir, list, false);
    }

    // ------------------------------------------------------------------ official launcher

    static string OfficialRoot => Path.Combine(AppData, ".minecraft");

    static LauncherInfo? DetectOfficial()
    {
        var root = OfficialRoot;
        var profilesPath = Path.Combine(root, "launcher_profiles.json");
        if (!File.Exists(profilesPath)) return null;
        var list = new List<LauncherInstance>();
        try
        {
            var j = JsonNode.Parse(File.ReadAllText(profilesPath));
            if (j?["profiles"] is JsonObject profiles)
                foreach (var (_, p) in profiles)
                {
                    var type = (string?)p?["type"];
                    if (type is "latest-release" or "latest-snapshot") continue;
                    var ver = (string?)p?["lastVersionId"] ?? "";
                    var (mc, loader, lv) = ParseVersionId(ver);
                    var gameDir = (string?)p?["gameDir"] is { Length: > 0 } gd ? gd : root;
                    list.Add(new LauncherInstance(LauncherKind.Official, (string?)p?["name"] is { Length: > 0 } n ? n : ver, gameDir, mc, loader, lv));
                }
        }
        catch { }
        return new LauncherInfo(LauncherKind.Official, DisplayName(LauncherKind.Official), root, list, true);
    }

    /// <summary>"fabric-loader-0.16.5-1.21.1" / "1.20.1-forge-47.2.0" / "neoforge-21.1.77" / "1.21.1" → (mc, loader, loaderVersion).</summary>
    public static (string? mc, string? loader, string? lv) ParseVersionId(string id)
    {
        Match m;
        if ((m = Regex.Match(id, @"^fabric-loader-([\w.\-+]+?)-(\d[\w.\-]*)$")).Success) return (m.Groups[2].Value, "fabric", m.Groups[1].Value);
        if ((m = Regex.Match(id, @"^quilt-loader-([\w.\-+]+?)-(\d[\w.\-]*)$")).Success) return (m.Groups[2].Value, "quilt", m.Groups[1].Value);
        if ((m = Regex.Match(id, @"^(\d[\w.]*)-forge-([\w.\-]+)$")).Success) return (m.Groups[1].Value, "forge", m.Groups[2].Value);
        if ((m = Regex.Match(id, @"^neoforge-([\w.\-]+)$")).Success) return (Packs.McVersionFromNeoForge(m.Groups[1].Value), "neoforge", m.Groups[1].Value);
        if (Regex.IsMatch(id, @"^\d+\.\d+(\.\d+)?$")) return (id, "vanilla", null);
        return (null, null, null);
    }

    /// <summary>
    /// Add a profile to the official Minecraft Launcher with its own game folder.
    /// Fabric/Quilt: the loader is installed directly. Forge/NeoForge: their installer
    /// opens, and the player clicks "Install client" once. Returns a note for the player, if any.
    /// </summary>
    public static async Task<string?> AddToOfficialAsync(InstalledPack pack, Action<Progress>? onProgress = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var root = OfficialRoot;
        string versionId; string? note = null;
        switch (meta.Loader)
        {
            case "fabric":
            case "quilt":
            {
                var lv = await ResolveLoaderVersion(meta) ?? throw new InvalidOperationException("Couldn't find the loader version.");
                var url = meta.Loader == "fabric"
                    ? $"https://meta.fabricmc.net/v2/versions/loader/{meta.McVersion}/{lv}/profile/json"
                    : $"https://meta.quiltmc.org/v3/versions/loader/{meta.McVersion}/{lv}/profile/json";
                var profile = await Http.GetJsonAsync(url);
                versionId = (string)profile["id"]!;
                var vdir = Path.Combine(root, "versions", versionId);
                Directory.CreateDirectory(vdir);
                await File.WriteAllTextAsync(Path.Combine(vdir, versionId + ".json"), profile.ToJsonString());
                break;
            }
            case "forge":
            case "neoforge":
            {
                var combined = $"{meta.McVersion}-{meta.LoaderVersion}";
                var url = meta.Loader == "forge"
                    ? $"https://maven.minecraftforge.net/net/minecraftforge/forge/{combined}/forge-{combined}-installer.jar"
                    : $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{meta.LoaderVersion}/neoforge-{meta.LoaderVersion}-installer.jar";
                versionId = meta.Loader == "forge" ? $"{meta.McVersion}-forge-{meta.LoaderVersion}" : $"neoforge-{meta.LoaderVersion}";
                if (!Directory.Exists(Path.Combine(root, "versions", versionId)))
                {
                    var jar = Path.Combine(Path.GetTempPath(), $"{meta.Loader}-{meta.LoaderVersion}-installer.jar");
                    onProgress?.Invoke(new("loader", $"downloading the {(meta.Loader == "forge" ? "Forge" : "NeoForge")} installer"));
                    await Http.DownloadToAsync(url, jar);
                    var java = await Deps.EnsureJavaAsync(Deps.RequiredJavaFor(meta.McVersion));
                    var javaw = java == "java" ? "javaw" : Path.Combine(Path.GetDirectoryName(java)!, "javaw.exe");
                    var psi = new ProcessStartInfo(File.Exists(javaw) || javaw == "javaw" ? javaw : java) { UseShellExecute = false };
                    psi.ArgumentList.Add("-jar"); psi.ArgumentList.Add(jar);
                    Process.Start(psi);
                    note = $"The {(meta.Loader == "forge" ? "Forge" : "NeoForge")} installer opened. Leave \"Install client\" selected and click OK. Then pick the \"{pack.Title}\" profile in the Minecraft Launcher.";
                }
                break;
            }
            default:
                versionId = meta.McVersion ?? throw new InvalidOperationException("Unknown Minecraft version.");
                break;
        }

        var gameDir = Path.Combine(root, "mcserver", pack.Slug);
        await InstallPackAsync(pack, gameDir, onProgress);
        AddOfficialProfile(root, pack, versionId, gameDir, meta.MemoryMb);
        return note ?? $"Open the Minecraft Launcher and pick the \"{pack.Title}\" profile. If the launcher was already open, restart it first.";
    }

    static void AddOfficialProfile(string root, InstalledPack pack, string versionId, string gameDir, int? memoryMb)
    {
        var path = Path.Combine(root, "launcher_profiles.json");
        var j = (File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null) ?? new JsonObject();
        if (j["profiles"] is not JsonObject profiles) j["profiles"] = profiles = new JsonObject();
        var key = "mcserver-" + pack.Slug;
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var mem = Math.Max(4096, Math.Min(memoryMb ?? 4096, 10240));
        profiles[key] = new JsonObject
        {
            ["name"] = pack.Title,
            ["type"] = "custom",
            ["icon"] = "Grass",
            ["lastVersionId"] = versionId,
            ["gameDir"] = gameDir,
            ["javaArgs"] = $"-Xmx{mem}M -XX:+UnlockExperimentalVMOptions -XX:+UseG1GC",
            ["created"] = (string?)profiles[key]?["created"] ?? now,
            ["lastUsed"] = now,
        };
        File.Copy(path, path + ".before-mcserver", overwrite: true);
        File.WriteAllText(path, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    // ------------------------------------------------------------------ getting Prism for friends who don't have it

    /// <summary>Where MCserver puts its own portable copy of Prism Launcher.</summary>
    public static string OwnPrismDir => Path.Combine(Paths.Data, "PrismLauncher");

    /// <summary>Download Prism Launcher (portable, from its official GitHub releases) when no Prism or MultiMC is installed.</summary>
    public static async Task<LauncherInfo> EnsurePrismAsync(Action<Progress>? onProgress = null)
    {
        if (Detect().FirstOrDefault(l => l.Kind is LauncherKind.Prism or LauncherKind.MultiMC) is { } have) return have;
        onProgress?.Invoke(new("loader", "finding the newest Prism Launcher"));
        var rel = await Http.GetJsonAsync("https://api.github.com/repos/PrismLauncher/PrismLauncher/releases/latest");
        var asset = rel["assets"]!.AsArray().FirstOrDefault(a => Regex.IsMatch((string?)a!["name"] ?? "", @"^PrismLauncher-Windows-MSVC-Portable-[\d.]+\.zip$"))
            ?? throw new InvalidOperationException("Couldn't find Prism Launcher's download. Get it from prismlauncher.org.");
        var zip = Path.Combine(Path.GetTempPath(), (string)asset!["name"]!);
        await Http.DownloadToAsync((string)asset["browser_download_url"]!, zip, pct => onProgress?.Invoke(new("download", "Prism Launcher", pct)));
        var dir = OwnPrismDir;
        var staging = dir + ".incoming";
        Deps.TryDeleteDir(staging);
        onProgress?.Invoke(new("extract", "Prism Launcher"));
        using (var z = System.IO.Compression.ZipFile.OpenRead(zip)) SafePath.SafeExtract(z, staging);
        // Some zips wrap everything in one folder.
        var src = File.Exists(Path.Combine(staging, "prismlauncher.exe")) ? staging
            : Directory.GetDirectories(staging).FirstOrDefault(d => File.Exists(Path.Combine(d, "prismlauncher.exe")))
              ?? throw new InvalidDataException("The Prism Launcher download didn't look right.");
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(dir, Path.GetRelativePath(src, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, true);
        }
        Deps.TryDeleteDir(staging);
        try { File.Delete(zip); } catch { }
        Directory.CreateDirectory(Path.Combine(dir, "instances"));
        return Detect().First(l => l.Kind == LauncherKind.Prism);
    }

    /// <summary>Has the player signed in to Prism with a Microsoft account yet?</summary>
    public static bool PrismHasAccount(LauncherInfo prism)
    {
        try
        {
            var path = Path.Combine(prism.Root, "accounts.json");
            if (!File.Exists(path)) return false;
            return JsonNode.Parse(File.ReadAllText(path))?["accounts"]?.AsArray().Any(a => (string?)a?["type"] == "MSA") == true;
        }
        catch { return false; }
    }

    /// <summary>Open Prism's own window (for the one-time sign-in).</summary>
    public static void OpenLauncher(LauncherInfo l)
    {
        if (FindExe(l) is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
    }

    // ------------------------------------------------------------------ playing

    static string? FindExe(LauncherInfo l) => l.Kind switch
    {
        LauncherKind.Prism => new[]
        {
            Path.Combine(l.Root, "prismlauncher.exe"),
            Path.Combine(LocalAppData, "Programs", "PrismLauncher", "prismlauncher.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PrismLauncher", "prismlauncher.exe"),
        }.FirstOrDefault(File.Exists),
        LauncherKind.MultiMC => new[] { Path.Combine(l.Root, "MultiMC.exe"), Path.Combine(l.Root, "polymc.exe"), Path.Combine(LocalAppData, "Programs", "PolyMC", "polymc.exe") }.FirstOrDefault(File.Exists),
        LauncherKind.Official => new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Minecraft Launcher", "MinecraftLauncher.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Minecraft Launcher", "MinecraftLauncher.exe"),
        }.FirstOrDefault(File.Exists),
        LauncherKind.ModrinthApp => new[] { Path.Combine(LocalAppData, "Modrinth App", "Modrinth App.exe"), Path.Combine(LocalAppData, "Programs", "Modrinth App", "Modrinth App.exe") }.FirstOrDefault(File.Exists),
        LauncherKind.CurseForge => new[] { Path.Combine(LocalAppData, "Programs", "CurseForge Windows", "CurseForge.exe") }.FirstOrDefault(File.Exists),
        _ => null,
    };

    /// <summary>Can MCserver start this instance straight into the game (and a server)?</summary>
    public static bool CanLaunchDirectly(LauncherInstance inst) => inst.Launcher is LauncherKind.Prism or LauncherKind.MultiMC;

    /// <summary>
    /// Start the game. Prism/MultiMC launch the instance with the player's signed-in account
    /// and join <paramref name="server"/> straight away. Other launchers are just opened.
    /// Returns true when the game itself was started.
    /// </summary>
    public static bool Launch(LauncherInstance inst, string? server)
    {
        var info = Detect().FirstOrDefault(l => l.Kind == inst.Launcher);
        var exe = info is null ? null : FindExe(info);
        if (CanLaunchDirectly(inst) && exe is not null)
        {
            var instDir = Path.GetDirectoryName(Path.GetFullPath(inst.GameDir).TrimEnd('\\', '/'))!;
            // Shell-start so the launcher doesn't inherit our handles and lives on its own.
            var args = $"--launch \"{Path.GetFileName(instDir)}\"" + (server is not null ? $" --server \"{server}\"" : "");
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            return true;
        }
        if (exe is not null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        else if (inst.Launcher == LauncherKind.Official) Process.Start(new ProcessStartInfo("minecraft:") { UseShellExecute = true });
        else throw new InvalidOperationException($"Couldn't find {DisplayName(inst.Launcher)} to open. Open it yourself and play \"{inst.Name}\".");
        return false;
    }
    /// <summary>Does this instance run the same game + loader as the pack? Null when we can't tell.</summary>
    public static bool? Matches(LauncherInstance inst, PackMeta meta)
    {
        if (inst.McVersion is null || inst.Loader is null) return null;
        return inst.McVersion == meta.McVersion && string.Equals(inst.Loader, meta.Loader, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every game folder on this PC that MCserver set up with the given pack.</summary>
    public static IEnumerable<LauncherInstance> LinkedTo(string slug) =>
        Detect().SelectMany(l => l.Instances).Concat(OfficialMcserverDirs())
            .Where(i => i.Linked?.slug == slug)
            .GroupBy(i => Path.GetFullPath(i.GameDir).ToLowerInvariant()).Select(g => g.First());

    static IEnumerable<LauncherInstance> OfficialMcserverDirs()
    {
        var d = Path.Combine(OfficialRoot, "mcserver");
        if (!Directory.Exists(d)) yield break;
        foreach (var g in Directory.GetDirectories(d))
            yield return new LauncherInstance(LauncherKind.Official, Path.GetFileName(g), g, null, null, null);
    }
}
