using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>
/// The app updates itself from friends: whoever has the newest MCserver.exe (by build time)
/// hands it to the others over Tailscale, on the pack-sharing port. No accounts or servers needed.
/// Our own mod jar is built into the exe, so it updates along with it.
/// </summary>
public static class AppUpdate
{
    /// <summary>When this exe was built. Newer build wins.</summary>
    public static DateTimeOffset Build { get; } =
        typeof(AppUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildTime")?.Value is { } v
        && DateTimeOffset.TryParse(v, out var d) ? d : DateTimeOffset.MinValue;

    /// <summary>The exe we're running from, when it's the published single-file app (not dotnet run).</summary>
    public static string? OwnExe =>
        Environment.ProcessPath is { } p && Path.GetFileName(p).Equals("MCserver.exe", StringComparison.OrdinalIgnoreCase)
        && !p.Contains(Path.Combine("bin", "Debug"), StringComparison.OrdinalIgnoreCase) ? p : null;

    public record Offer(string Ip, string From, DateTimeOffset Build, string Version, long Size);

    /// <summary>A newer MCserver published on praeco.site (the same file FM installs).</summary>
    public record OnlineOffer(string Version, string Url, long Size, string? Sha256);

    const string Manifest = "https://praeco.site/download/mcserver-windows.json";

    /// <summary>Only plain .exe files straight under https://praeco.site/download/.</summary>
    public static bool IsTrustedDownload(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "praeco.site" && u.IsDefaultPort
        && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0
        && System.Text.RegularExpressions.Regex.IsMatch(u.AbsolutePath, @"^/download/[A-Za-z0-9._-]+\.exe$");

    /// <summary>Read praeco.site's manifest; the offer when it's newer than us (x.y.z), else null.</summary>
    public static OnlineOffer? ParseManifest(JsonNode? m, string current)
    {
        var ver = (string?)m?["version"];
        var url = (string?)m?["url"];
        var sha = ((string?)m?["sha256"])?.ToLowerInvariant();
        var size = m?["size"] is JsonValue v && v.TryGetValue<long>(out var s) ? s : 0;
        if (ver is null || !System.Text.RegularExpressions.Regex.IsMatch(ver, @"^\d+\.\d+\.\d+$")) return null;
        if (!IsTrustedDownload(url) || sha is null || !System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") || size <= 0) return null;
        return AppCore.IsNewer(ver, current) ? new OnlineOffer(ver, url!, size, sha) : null;
    }

    /// <summary>Where friends download MCserver: the newest exe on praeco.site, else its download page.</summary>
    public static async Task<string> DownloadUrlAsync()
    {
        try { if (ParseManifest(await Http.GetJsonAsync(Manifest), "0.0.0") is { } o) return o.Url; } catch { }
        return "https://praeco.site/download/";
    }

    public static async Task<OnlineOffer?> FindOnlineAsync() =>
        ParseManifest(await Http.GetJsonAsync(Manifest), AppInfo.Version);
    /// <summary>Download a published MCserver, check it, swap it in and start it (like a friend's update).</summary>
    public static async Task InstallOnlineAsync(OnlineOffer offer, Action<int>? onPct = null, bool fmMode = false)
    {
        var exe = OwnExe ?? throw new InvalidOperationException("Updating only works in the MCserver.exe app.");
        var dir = Path.GetDirectoryName(exe)!;
        var incoming = Path.Combine(dir, "MCserver.new.exe");
        await Http.DownloadToAsync(offer.Url, incoming, p => onPct?.Invoke(p), null);
        if (!IsTrustedDownload(offer.Url) || offer.Sha256 is null) throw new InvalidDataException("That update isn't from praeco.site.");
        var ok = new FileInfo(incoming).Length == offer.Size;
        if (ok && offer.Sha256 is { } want)
        {
            using var f = File.OpenRead(incoming);
            ok = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(f)).ToLowerInvariant() == want;
        }
        using (var check = File.OpenRead(incoming))
            ok = ok && check.ReadByte() == 'M' && check.ReadByte() == 'Z';
        if (!ok) { File.Delete(incoming); throw new InvalidDataException("The download didn't match the published file. Try again later."); }
        SwapAndStart(exe, incoming, fmMode);
    }

    /// <summary>
    /// 0.9.15: start the updated exe, telling it which process to wait for (--after), so it opens
    /// once this copy has fully closed instead of giving up while it's still shutting down.
    /// </summary>
    static void StartNewCopy(string exe, string dir, bool fmMode) =>
        Process.Start(new ProcessStartInfo(exe, $"--updated --after {Environment.ProcessId}" + (fmMode ? " --fm" : ""))
            { UseShellExecute = true, WorkingDirectory = dir });

    static void SwapAndStart(string exe, string incoming, bool fmMode)
    {
        var dir = Path.GetDirectoryName(exe)!;
        var old = Path.Combine(dir, "MCserver.old.exe");
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Move(incoming, exe); }
        catch { File.Move(old, exe); throw; }
        StartNewCopy(exe, dir, fmMode);
    }

    // ------------------------------------------------------------------ serving (called by PackSync)

    internal static async Task ServeInfoAsync(Stream s)
    {
        var exe = OwnExe;
        var o = new JsonObject { ["type"] = "APP", ["build"] = Build.ToString("o"), ["version"] = AppInfo.Version, ["sizeBytes"] = exe is null ? 0 : new FileInfo(exe).Length };
        await s.WriteAsync(Encoding.UTF8.GetBytes(o.ToJsonString() + "\n"));
    }

    internal static async Task ServeExeAsync(Stream s)
    {
        var exe = OwnExe;
        if (exe is null) { await s.WriteAsync(Encoding.UTF8.GetBytes("{\"type\":\"ERROR\",\"reason\":\"not the published app\"}\n")); return; }
        await using var f = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new JsonObject { ["type"] = "APP", ["build"] = Build.ToString("o"), ["sizeBytes"] = f.Length };
        await s.WriteAsync(Encoding.UTF8.GetBytes(head.ToJsonString() + "\n"));
        await f.CopyToAsync(s);
    }

    // ------------------------------------------------------------------ checking

    /// <summary>Ask each friend with MCserver open which build they run. Returns the newest one that's newer than ours.</summary>
    public static async Task<Offer?> FindNewerAsync(IEnumerable<(string ip, string name)> peers)
    {
        if (OwnExe is null) return null;
        var tasks = peers.Select(async p =>
        {
            try
            {
                using var c = await ConnectAsync(p.ip, TimeSpan.FromSeconds(4));
                var s = c.GetStream();
                await s.WriteAsync(Encoding.UTF8.GetBytes("{\"type\":\"APP_INFO\"}\n"));
                var line = await Handoff.ReadLineAsync(s, 4096, TimeSpan.FromSeconds(5));
                var n = line is null ? null : JsonNode.Parse(line);
                if ((string?)n?["type"] != "APP" || !DateTimeOffset.TryParse((string?)n["build"], out var b)) return null;
                var size = (long?)n["sizeBytes"] ?? 0;
                return size > 0 ? new Offer(p.ip, p.name, b, (string?)n["version"] ?? "", size) : null;
            }
            catch { return null; }
        });
        var offers = (await Task.WhenAll(tasks)).OfType<Offer>();
        return offers.Where(o => o.Build > Build.AddMinutes(1)).OrderByDescending(o => o.Build).FirstOrDefault();
    }

    // ------------------------------------------------------------------ installing

    /// <summary>
    /// Download the friend's exe next to ours, swap it in and start it. Windows lets a running exe be
    /// renamed, so the old one moves aside as MCserver.old.exe and is deleted on the next start.
    /// The caller should quit the app right after this returns.
    /// </summary>
    public static async Task InstallFromAsync(Offer offer, Action<int>? onPct = null, bool fmMode = false)
    {
        var exe = OwnExe ?? throw new InvalidOperationException("Updating only works in the MCserver.exe app.");
        var dir = Path.GetDirectoryName(exe)!;
        var incoming = Path.Combine(dir, "MCserver.new.exe");
        var old = Path.Combine(dir, "MCserver.old.exe");

        using (var c = await ConnectAsync(offer.Ip, TimeSpan.FromSeconds(10)))
        {
            var s = c.GetStream();
            await s.WriteAsync(Encoding.UTF8.GetBytes("{\"type\":\"GET_APP\"}\n"));
            var (line, rest) = await PackSync.ReadHeaderAsync(s, TimeSpan.FromSeconds(30), CancellationToken.None) ?? throw new IOException($"{offer.From} didn't answer.");
            var head = JsonNode.Parse(line);
            if ((string?)head?["type"] != "APP") throw new IOException((string?)head?["reason"] ?? "Your friend couldn't send the app.");
            var size = head!["sizeBytes"]!.GetValue<long>();
            await using (var f = File.Create(incoming))
            {
                long got = 0; int last = -1;
                if (rest.Length > 0) { await f.WriteAsync(rest); got += rest.Length; }
                var buf = new byte[256 * 1024];
                while (got < size)
                {
                    var n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, size - got)));
                    if (n == 0) throw new IOException("The connection dropped before the update finished downloading.");
                    await f.WriteAsync(buf.AsMemory(0, n));
                    got += n;
                    var pct = (int)(got * 100 / Math.Max(1, size));
                    if (pct != last) { last = pct; onPct?.Invoke(pct); }
                }
            }
            // A Windows exe starts with "MZ"; refuse anything else.
            using (var check = File.OpenRead(incoming))
                if (check.ReadByte() != 'M' || check.ReadByte() != 'Z') { check.Dispose(); File.Delete(incoming); throw new InvalidDataException("That download wasn't a Windows app."); }
        }

        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Move(incoming, exe); }
        catch { File.Move(old, exe); throw; }
        StartNewCopy(exe, dir, fmMode);
    }

    /// <summary>Tell FM (Praeco) where this exe lives: %APPDATA%\MCserver\install.json.</summary>
    public static void WriteInstallInfo()
    {
        if (OwnExe is not { } exe) return;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCserver");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "install.json"), new JsonObject { ["exe"] = exe, ["version"] = AppInfo.Version }.ToJsonString());
        }
        catch { }
    }

    /// <summary>Remove the previous exe left behind by an update.</summary>
    public static void CleanUpOld()
    {
        if (OwnExe is not { } exe) return;
        var old = Path.Combine(Path.GetDirectoryName(exe)!, "MCserver.old.exe");
        for (int i = 0; i < 10 && File.Exists(old); i++)
        {
            try { File.Delete(old); } catch { Thread.Sleep(500); }
        }
    }

    static async Task<TcpClient> ConnectAsync(string ip, TimeSpan timeout)
    {
        var c = new TcpClient(IPAddress.TryParse(ip, out var a) ? a.AddressFamily : AddressFamily.InterNetwork);
        using var cts = new CancellationTokenSource(timeout);
        try { await c.ConnectAsync(ip, PackSync.Port, cts.Token); return c; }
        catch { c.Dispose(); throw; }
    }
}
