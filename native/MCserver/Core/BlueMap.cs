using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>What the live map of the pack being hosted looks like right now.</summary>
/// <param name="Firewall">"ok", "missing" (friends may be blocked: POST /v2/map/firewall adds the rule) or "unknown".</param>
public record MapState(int Port, bool Ready, string Firewall);

/// <summary>
/// BlueMap (a server-side live map mod) set up by itself when a pack that has it is hosted:
/// it only renders once its config says accept-download: true, so that's switched on before the
/// server starts (the original file is kept as core.conf.mcserver-backup). Its web map is on the
/// port in config/bluemap/webserver.conf (8100 unless changed); friends open it over Tailscale.
/// </summary>
public static partial class BlueMap
{
    public const int DefaultPort = 8100;
    public const string BackupSuffix = ".mcserver-backup";

    static string ConfigDir(string packDir) => Path.Combine(packDir, "config", "bluemap");

    /// <summary>Is BlueMap one of the server's mods?</summary>
    public static bool IsInstalled(string packDir)
    {
        var mods = Path.Combine(packDir, "mods");
        if (!Directory.Exists(mods)) return false;
        try
        {
            return Directory.EnumerateFiles(mods, "*.jar")
                .Any(f => Path.GetFileName(f).StartsWith("bluemap", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    [GeneratedRegex(@"^(?<pre>[ \t]*accept-download[ \t]*[:=][ \t]*)(?<v>true|false)\b(?<rest>.*)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex AcceptRx();

    [GeneratedRegex(@"^[ \t]*port[ \t]*[:=][ \t]*(?<p>\d{1,5})[ \t]*(#.*|//.*)?$", RegexOptions.Multiline)]
    private static partial Regex PortRx();

    /// <summary>
    /// Turn on accept-download in core.conf (made if missing). The first change keeps the original
    /// beside it. Returns what was done, for the server log, or null when nothing was needed.
    /// </summary>
    public static string? AcceptDownload(string packDir)
    {
        var dir = ConfigDir(packDir);
        var path = Path.Combine(dir, "core.conf");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(dir);
            // BlueMap fills in every other setting with its defaults.
            WriteAtomic(path,
                "# Made by MCserver so the live map can download Minecraft's textures (Mojang's EULA: https://aka.ms/MinecraftEULA).\n" +
                "accept-download: true\n");
            return "made config/bluemap/core.conf with accept-download: true";
        }
        var text = File.ReadAllText(path);
        var m = AcceptRx().Match(text);
        if (m.Success && m.Groups["v"].Value.Equals("true", StringComparison.OrdinalIgnoreCase)) return null;
        var backup = path + BackupSuffix;
        if (!File.Exists(backup)) File.Copy(path, backup);
        var changed = m.Success
            ? AcceptRx().Replace(text, x => x.Groups["pre"].Value + "true" + x.Groups["rest"].Value, 1)
            : text.TrimEnd('\r', '\n') + (text.Contains("\r\n") ? "\r\n" : "\n") + "accept-download: true\n";
        WriteAtomic(path, changed);
        return "set accept-download: true in config/bluemap/core.conf (the old file is core.conf" + BackupSuffix + ")";
    }

    /// <summary>The web map's port from webserver.conf, or 8100.</summary>
    public static int ReadPort(string packDir)
    {
        try
        {
            var path = Path.Combine(ConfigDir(packDir), "webserver.conf");
            if (!File.Exists(path)) return DefaultPort;
            var m = PortRx().Match(File.ReadAllText(path));
            return m.Success && int.TryParse(m.Groups["p"].Value, out var p) && p is > 0 and < 65536 ? p : DefaultPort;
        }
        catch { return DefaultPort; }
    }

    static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Does the map answer on this PC?</summary>
    public static async Task<bool> ProbeAsync(int port)
    {
        try
        {
            using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            using var r = await c.GetAsync($"http://127.0.0.1:{port}/", HttpCompletionOption.ResponseHeadersRead);
            return (int)r.StatusCode < 500;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ Windows firewall

    public static string RuleName(int port) => $"MCserver live map (TCP {port})";

    /// <summary>
    /// Our inbound rule for the map port. Only friends on Tailscale (100.64.0.0/10 and Tailscale's
    /// IPv6 range) may reach it. Java's own allow rule usually covers the map already; this is for
    /// when it doesn't.
    /// </summary>
    public static string RuleArgs(int port) =>
        $"advfirewall firewall add rule name=\"{RuleName(port)}\" dir=in action=allow protocol=TCP localport={port} remoteip=100.64.0.0/10,fd7a:115c:a1e0::/48 profile=any";

    /// <summary>Is our rule there? Reading rules needs no admin.</summary>
    public static async Task<bool?> RuleExistsAsync(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{RuleName(port)}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(5000);
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch { return null; }
    }

    /// <summary>Add the rule. Windows asks for an admin's OK (the same way MCserver starts Tailscale's service).</summary>
    public static async Task<(bool ok, string message)> AddRuleAsync(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", RuleArgs(port)) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(60_000);
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0
                ? (true, $"Friends on Tailscale can open the live map now (port {port}).")
                : (false, "Windows didn't add the rule.");
        }
        catch (System.ComponentModel.Win32Exception) { return (false, "Windows asked for an admin's OK and it wasn't given. Try again and say Yes."); }
        catch (Exception e) { return (false, "Couldn't add the firewall rule: " + e.Message); }
    }
}
