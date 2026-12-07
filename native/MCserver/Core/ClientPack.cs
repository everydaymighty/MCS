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
                .Where(f => (string?)f!["env"]?["client"] != "unsupported").ToList();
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

        File.WriteAllText(marker, JsonSerializer.Serialize(new { slug = pack.Slug, title = pack.Title, installedAt = pack.Meta?.InstalledAt }, Http.JsonOpts));
        onProgress(new("done"));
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
