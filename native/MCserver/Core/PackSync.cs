using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>
/// Copies an installed pack from one friend's MCserver to another over the tailnet,
/// so the whole group runs the exact same mods, configs and loader.
///
/// Port 25582. Client sends {"type":"GET_PACK","slug"}\n. Server answers a header line
/// {"type":"PACK","slug","sizeBytes","installedAt"}\n followed by a zip of the pack folder
/// (never the world, logs or the player's own server settings), or {"type":"ERROR"}.
/// </summary>
public partial class PackSync
{
    public const int Port = 25582;

    public event Action<string, int?, string?>? ProgressChanged;   // stage, pct, detail
    /// <summary>Return false to refuse serving/replacing a pack (e.g. its server is running here).</summary>
    public Func<string, bool> CanReplace { get; set; } = _ => true;
    /// <summary>May this pack (slug) be sent to the PC at this address? False for a pack shared only with other friends.</summary>
    public Func<string, string, bool> MayServe { get; set; } = (_, _) => true;

    TcpListener? _listener;
    CancellationTokenSource? _cts;

    // Top-level things that are personal or live state, never sent or replaced.
    [GeneratedRegex(@"^(world|world\.previous|logs|crash-reports|backups|\.mcserver-snapshots|_[^/]*)(/|$)|^(server\.properties|eula\.txt|ops\.json|whitelist\.json|banned-players\.json|banned-ips\.json|usercache\.json|installer\.log)$", RegexOptions.IgnoreCase)]
    private static partial Regex Personal();

    public static bool IsPersonal(string rel) => Personal().IsMatch(rel.Replace('\\', '/'));

    public void Start()
    {
        if (_listener is not null) return;
        _cts = new CancellationTokenSource();
        var l = new TcpListener(IPAddress.IPv6Any, Port);
        l.Server.DualMode = true;
        l.Start();
        _listener = l;
        _ = AcceptLoop(l, _cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); } catch { break; }
            _ = Serve(c);
        }
    }

    // ------------------------------------------------------------------ serving

    async Task Serve(TcpClient c)
    {
        using var _ = c;
        var remote = SafePath.IpOf(c.Client.RemoteEndPoint);
        if (!SafePath.IsTrustedPeer(remote)) return;
        await ServeStreamAsync(c.GetStream(), remote);
    }

    /// <summary>Answer one request on a connection from <paramref name="remote"/> (split out so tests can drive it).</summary>
    internal async Task ServeStreamAsync(Stream s, string remote)
    {
        async Task Line(JsonObject o) => await s.WriteAsync(Encoding.UTF8.GetBytes(o.ToJsonString() + "\n"));
        string? zip = null;
        try
        {
            var req = await Handoff.ReadLineAsync(s, 8192, TimeSpan.FromSeconds(10));
            var msg = req is null ? null : JsonNode.Parse(req);
            var slug = (string?)msg?["slug"];
            // The app itself is shared on this port too, so friends can update from each other.
            if ((string?)msg?["type"] == "APP_INFO") { await AppUpdate.ServeInfoAsync(s); return; }
            if ((string?)msg?["type"] == "GET_APP") { ProgressChanged?.Invoke("serve", null, "MCserver update"); await AppUpdate.ServeExeAsync(s); return; }
            if ((string?)msg?["type"] != "GET_PACK" || !SafePath.IsSafeSlug(slug)) { await Line(new() { ["type"] = "ERROR", ["reason"] = "bad request" }); return; }
            var dir = Path.Combine(Paths.Packs, slug!);
            var meta = Packs.ReadMeta(dir);
            if (meta is null) { await Line(new() { ["type"] = "ERROR", ["reason"] = "pack not installed here" }); return; }
            // A pack shared with chosen friends only goes to them.
            if (!MayServe(slug!, remote)) { await Line(new() { ["type"] = "ERROR", ["reason"] = "That pack is shared with other friends only." }); return; }

            ProgressChanged?.Invoke("serve", null, meta.Title ?? slug);
            zip = Path.Combine(Path.GetTempPath(), $"mcserver-pack-{Guid.NewGuid():N}.zip");
            await Task.Run(() => ZipPack(dir, zip));
            var size = new FileInfo(zip).Length;
            await Line(new() { ["type"] = "PACK", ["slug"] = slug, ["sizeBytes"] = size, ["installedAt"] = meta.InstalledAt });
            await using (var f = File.OpenRead(zip)) await f.CopyToAsync(s);
            ProgressChanged?.Invoke("serve-done", null, meta.Title ?? slug);
        }
        catch (Exception e) { ProgressChanged?.Invoke("serve-error", null, e.Message); }
        finally { if (zip is not null) try { File.Delete(zip); } catch { } }
    }

    /// <summary>Zip everything in the pack folder except personal/live files. Reads files the server may have open.</summary>
    internal static void ZipPack(string dir, string zipPath)
    {
        var root = Path.GetFullPath(dir);
        using var fs = File.Create(zipPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsPersonal(rel) || rel.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
            var entry = zip.CreateEntry(rel, rel.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
            using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }
    }

    // ------------------------------------------------------------------ fetching

    /// <summary>Download a pack from a friend and install it here, replacing our copy (world and settings kept).</summary>
    public async Task<PackMeta> FetchAsync(string peerIp, string slug, string? fromName = null, CancellationToken ct = default)
    {
        if (!SafePath.IsSafeSlug(slug)) throw new ArgumentException("Invalid pack name");
        if (!CanReplace(slug)) throw new InvalidOperationException("That pack's server is running on this PC. Stop it first.");
        var label = fromName ?? peerIp;
        ProgressChanged?.Invoke("connect", null, label);

        var packDir = Path.Combine(Paths.Packs, slug);
        Directory.CreateDirectory(Paths.Packs);
        var zip = Path.Combine(Paths.Packs, $"_incoming-{slug}.zip");
        var staging = Path.Combine(Paths.Packs, $"_incoming-{slug}");
        try
        {
            using var c = new TcpClient(IPAddress.TryParse(peerIp, out var a) ? a.AddressFamily : AddressFamily.InterNetwork);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromHours(1));
            await c.ConnectAsync(peerIp, Port, cts.Token);
            var s = c.GetStream();
            await s.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "GET_PACK", ["slug"] = slug }.ToJsonString() + "\n"), cts.Token);
            ProgressChanged?.Invoke("prepare", null, label);

            // Header (the friend zips the pack first, which can take a minute for big packs).
            var headerLine = await ReadHeaderAsync(s, TimeSpan.FromMinutes(10), cts.Token) ?? throw new IOException($"{label} didn't answer.");
            var header = JsonNode.Parse(headerLine.line);
            if ((string?)header?["type"] != "PACK") throw new IOException((string?)header?["reason"] ?? "Your friend couldn't send that pack.");
            var size = header!["sizeBytes"]!.GetValue<long>();

            await using (var f = File.Create(zip))
            {
                long got = 0; int last = -1;
                if (headerLine.rest.Length > 0) { await f.WriteAsync(headerLine.rest, cts.Token); got += headerLine.rest.Length; }
                var buf = new byte[256 * 1024];
                while (got < size)
                {
                    var n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, size - got)), cts.Token);
                    if (n == 0) throw new IOException("The connection dropped before the pack finished downloading.");
                    await f.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    got += n;
                    var pct = (int)(got * 100 / Math.Max(1, size));
                    if (pct != last) { last = pct; ProgressChanged?.Invoke("download", pct, $"{got / 1048576.0:0} of {size / 1048576.0:0} MB"); }
                }
            }

            ProgressChanged?.Invoke("install", null, slug);
            if (!CanReplace(slug)) throw new InvalidOperationException("That pack's server started while downloading. Stop it and try again.");
            await Task.Run(() =>
            {
                Deps.TryDeleteDir(staging);
                using (var z = ZipFile.OpenRead(zip))
                {
                    if (z.Entries.Any(e => IsPersonal(e.FullName))) throw new InvalidDataException("The pack contained files it shouldn't (a world or settings). Refused.");
                    SafePath.SafeExtract(z, staging);
                }
                if (!File.Exists(Path.Combine(staging, "pack-meta.json"))) throw new InvalidDataException("That download isn't an MCserver pack.");
                Directory.CreateDirectory(packDir);
                // Swap every top-level item; the world and personal files aren't in the zip, so they stay.
                foreach (var item in Directory.EnumerateFileSystemEntries(packDir))
                {
                    var name = Path.GetFileName(item);
                    if (IsPersonal(name)) continue;
                    if (Directory.Exists(item)) Directory.Delete(item, true); else File.Delete(item);
                }
                foreach (var item in Directory.EnumerateFileSystemEntries(staging))
                {
                    var dest = Path.Combine(packDir, Path.GetFileName(item));
                    if (Directory.Exists(item)) Directory.Move(item, dest); else File.Move(item, dest);
                }
            }, cts.Token);
            var meta = Packs.ReadMeta(packDir) ?? throw new InvalidDataException("The pack arrived without its details.");
            ProgressChanged?.Invoke("done", 100, meta.Title ?? slug);
            return meta;
        }
        finally
        {
            try { File.Delete(zip); } catch { }
            Deps.TryDeleteDir(staging);
        }
    }

    internal static async Task<(string line, byte[] rest)?> ReadHeaderAsync(Stream s, TimeSpan timeout, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(timeout);
        var acc = new MemoryStream();
        var buf = new byte[64 * 1024];
        while (true)
        {
            var n = await s.ReadAsync(buf, cts.Token);
            if (n == 0) return null;
            var nl = Array.IndexOf(buf, (byte)'\n', 0, n);
            if (nl < 0) { acc.Write(buf, 0, n); if (acc.Length > 64 * 1024) return null; continue; }
            acc.Write(buf, 0, nl);
            return (Encoding.UTF8.GetString(acc.ToArray()), buf.AsSpan(nl + 1, n - nl - 1).ToArray());
        }
    }
}
