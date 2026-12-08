using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

public record Skin(string Name, byte[] Png, bool Slim);

/// <summary>Things about the player's own Minecraft: their name, their skin, and whether the game is open.</summary>
public static partial class MinecraftClient
{
    [GeneratedRegex("^[A-Za-z0-9_]{3,16}$")] public static partial Regex ValidName();

    /// <summary>Read the signed-in profile name from the official launcher's account file, if there is one.</summary>
    public static string? DetectLauncherName()
    {
        // Prism / PolyMC / MultiMC keep accounts.json; only the profile name is read, never the tokens.
        foreach (var dir in new[] { "PrismLauncher", "PolyMC" })
        {
            try
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), dir, "accounts.json");
                if (!File.Exists(path)) continue;
                var accts = JsonNode.Parse(File.ReadAllText(path))?["accounts"]?.AsArray();
                var pick = accts?.FirstOrDefault(a => (bool?)a?["active"] == true) ?? accts?.FirstOrDefault();
                var name = (string?)pick?["profile"]?["name"];
                if (name is not null && ValidName().IsMatch(name)) return name;
            }
            catch { }
        }
        var mc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        foreach (var file in new[] { "launcher_accounts_microsoft_store.json", "launcher_accounts.json" })
        {
            try
            {
                var path = Path.Combine(mc, file);
                if (!File.Exists(path)) continue;
                var root = JsonNode.Parse(File.ReadAllText(path));
                if (root?["accounts"] is not JsonObject accounts) continue;
                var activeId = (string?)root["activeAccountLocalId"];
                JsonNode? pick = activeId is not null && accounts.ContainsKey(activeId) ? accounts[activeId] : accounts.FirstOrDefault().Value;
                var name = (string?)pick?["minecraftProfile"]?["name"];
                if (name is not null && ValidName().IsMatch(name)) return name;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Is Minecraft (the game, not a server) open on this PC? Returns its window title,
    /// e.g. "Minecraft 1.21.1 - Multiplayer (3rd-party Server)", or null.
    /// </summary>
    public static string? RunningGameTitle()
    {
        foreach (var name in new[] { "javaw", "java" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); } catch { continue; }
            foreach (var p in procs)
            {
                try
                {
                    var t = p.MainWindowTitle;
                    if (t.StartsWith("Minecraft", StringComparison.OrdinalIgnoreCase)) return t;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        return null;
    }

    /// <summary>Make a window title into something short: "Minecraft 1.21.1 · Multiplayer".</summary>
    public static string DescribeGame(string title)
    {
        var m = Regex.Match(title, @"Minecraft\*?\s*([0-9][\w.\-]*)?(?:\s*-\s*(.+))?");
        var version = m.Groups[1].Success ? m.Groups[1].Value : null;
        var mode = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null;
        if (mode is not null)
        {
            if (mode.StartsWith("Multiplayer", StringComparison.OrdinalIgnoreCase)) mode = "Multiplayer";
            else if (mode.StartsWith("Singleplayer", StringComparison.OrdinalIgnoreCase)) mode = "Singleplayer";
        }
        var sb = new StringBuilder("Minecraft");
        if (version is not null) sb.Append(' ').Append(version);
        if (mode is not null) sb.Append(" · ").Append(mode);
        return sb.ToString();
    }

    /// <summary>Fetch a player's skin texture from Mojang (cached on disk for offline use).</summary>
    public static async Task<Skin?> FetchSkinAsync(string name)
    {
        if (!ValidName().IsMatch(name)) return null;
        var cacheDir = Paths.Skins;
        var cachePng = Path.Combine(cacheDir, name.ToLowerInvariant() + ".png");
        var cacheSlim = cachePng + ".slim";
        try
        {
            var profile = await Http.GetJsonAsync($"https://api.mojang.com/users/profiles/minecraft/{name}");
            var id = (string)profile["id"]!;
            var realName = (string?)profile["name"] ?? name;
            var session = await Http.GetJsonAsync($"https://sessionserver.mojang.com/session/minecraft/profile/{id}");
            var b64 = (string?)session["properties"]?.AsArray().FirstOrDefault(p => (string?)p!["name"] == "textures")?["value"];
            if (b64 is null) return null;
            var tex = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            var skinNode = tex?["textures"]?["SKIN"];
            var url = (string?)skinNode?["url"];
            if (url is null) return null;
            if (url.StartsWith("http://")) url = "https://" + url[7..];
            var slim = (string?)skinNode?["metadata"]?["model"] == "slim";
            var png = await Http.Client.GetByteArrayAsync(url);
            Directory.CreateDirectory(cacheDir);
            await File.WriteAllBytesAsync(cachePng, png);
            if (slim) await File.WriteAllTextAsync(cacheSlim, "1"); else if (File.Exists(cacheSlim)) File.Delete(cacheSlim);
            return new Skin(realName, png, slim);
        }
        catch
        {
            if (File.Exists(cachePng)) return new Skin(name, await File.ReadAllBytesAsync(cachePng), File.Exists(cacheSlim));
            return null;
        }
    }

    public static string HeadUrl(string? name) =>
        $"https://mc-heads.net/avatar/{(name is not null && ValidName().IsMatch(name) ? name : "MHF_Steve")}/64";
}
