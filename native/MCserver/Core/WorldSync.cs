using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>
/// Sends the world save peer-to-peer during a handoff — wire-compatible with the Electron app.
/// Receiver (port 25581): header line {"slug","sizeBytes"}\n, then the zip bytes, then we
/// reply {"type":"OK"}\n. The old world is only replaced after a complete, clean unpack,
/// and it's kept as world.previous.
/// </summary>
public class WorldSync
{
    public const int Port = 25581;
    static readonly TimeSpan ExpectTtl = TimeSpan.FromMinutes(10);

    /// <summary>(stage, pct, detail) — stage: zip, connect, send, recv-start, recv, recv-done, error.</summary>
    public event Action<string, int?, string?>? ProgressChanged;
    /// <summary>A full world arrived for this slug.</summary>
    public event Action<string>? Received;

    TcpListener? _listener;
    CancellationTokenSource? _cts;
    (string ip, string slug, DateTime until)? _expected;
    readonly object _gate = new();

    public void StartReceiver()
    {
        if (_listener is not null) return;
        _cts = new CancellationTokenSource();
        var l = new TcpListener(IPAddress.IPv6Any, Port);
        l.Server.DualMode = true;
        l.Start();
        _listener = l;
        _ = AcceptLoop(l, _cts.Token);
    }

    public void StopReceiver()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    /// <summary>Allow exactly one upload of slug from ip in the next 10 minutes.</summary>
    public void ExpectWorld(string ip, string slug, TimeSpan? ttl = null)
    {
        lock (_gate) _expected = (SafePath.NormalizeIp(ip), slug, DateTime.UtcNow + (ttl ?? ExpectTtl));
    }

    public void CancelExpectedWorld() { lock (_gate) _expected = null; }

    string? TakeExpectation(string remoteIp, string slug)
    {
        lock (_gate)
        {
            if (_expected is not { } e) return "no handoff was requested";
            if (DateTime.UtcNow > e.until) { _expected = null; return "handoff request expired"; }
            if (SafePath.NormalizeIp(remoteIp) != e.ip) return "sender is not the peer that requested the handoff";
            if (slug != e.slug) return "unexpected pack";
            _expected = null;
            return null;
        }
    }

    // ------------------------------------------------------------------ sender

    public async Task SendToAsync(string peerIp, string slug, CancellationToken ct = default)
    {
        if (!SafePath.IsSafeSlug(slug)) throw new ArgumentException($"Invalid pack slug: {slug}");
        var worldDir = Path.Combine(Paths.Packs, slug, "world");
        if (!Directory.Exists(worldDir)) throw new DirectoryNotFoundException($"No world folder at {worldDir} — has the server run at least once?");

        ProgressChanged?.Invoke("zip", null, slug);
        var zipPath = Path.Combine(Path.GetTempPath(), $"mcserver-world-{Guid.NewGuid():N}.zip");
        try
        {
            await Task.Run(() => ZipFile.CreateFromDirectory(worldDir, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false), ct);
            var size = new FileInfo(zipPath).Length;

            ProgressChanged?.Invoke("connect", null, peerIp);
            using var c = new TcpClient(IPAddress.TryParse(peerIp, out var a) ? a.AddressFamily : AddressFamily.InterNetwork);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(30));
            await c.ConnectAsync(peerIp, Port, cts.Token);
            var s = c.GetStream();
            var header = new JsonObject { ["slug"] = slug, ["sizeBytes"] = size }.ToJsonString() + "\n";
            await s.WriteAsync(Encoding.UTF8.GetBytes(header), cts.Token);

            await using (var f = File.OpenRead(zipPath))
            {
                var buf = new byte[256 * 1024];
                long sent = 0; int n, lastPct = -1;
                while ((n = await f.ReadAsync(buf, cts.Token)) > 0)
                {
                    await s.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    sent += n;
                    var pct = (int)(sent * 100 / Math.Max(1, size));
                    if (pct != lastPct) { lastPct = pct; ProgressChanged?.Invoke("send", pct, $"{sent / 1048576.0:0.0} MB"); }
                }
            }

            var ackLine = await Handoff.ReadLineAsync(s, 64 * 1024, TimeSpan.FromMinutes(10), cts.Token);
            var ack = ackLine is null ? null : JsonNode.Parse(ackLine);
            if ((string?)ack?["type"] != "OK")
                throw new IOException("Receiver rejected the world: " + ((string?)ack?["reason"] ?? "no answer"));
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }

    // ------------------------------------------------------------------ receiver

    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = HandleIncoming(c);
        }
    }

    async Task HandleIncoming(TcpClient c)
    {
        using var _ = c;
        var remoteIp = SafePath.IpOf(c.Client.RemoteEndPoint);
        if (!SafePath.IsTrustedPeer(remoteIp)) return;
        var s = c.GetStream();
        async Task Reply(JsonObject o) { try { await s.WriteAsync(Encoding.UTF8.GetBytes(o.ToJsonString() + "\n")); } catch { } }
        static JsonObject Err(string reason) => new() { ["type"] = "ERROR", ["reason"] = reason };

        // Header: read until '\n', keeping whatever body bytes came along with it.
        var headerBuf = new MemoryStream();
        var chunk = new byte[64 * 1024];
        byte[] overflow = Array.Empty<byte>();
        using (var hcts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            while (true)
            {
                int n;
                try { n = await s.ReadAsync(chunk, hcts.Token); } catch { return; }
                if (n == 0) return;
                var nl = Array.IndexOf(chunk, (byte)'\n', 0, n);
                if (nl < 0)
                {
                    headerBuf.Write(chunk, 0, n);
                    if (headerBuf.Length > 64 * 1024) return;
                    continue;
                }
                headerBuf.Write(chunk, 0, nl);
                overflow = chunk.AsSpan(nl + 1, n - nl - 1).ToArray();
                break;
            }
        }

        JsonNode? header;
        try { header = JsonNode.Parse(Encoding.UTF8.GetString(headerBuf.ToArray())); }
        catch { await Reply(Err("bad header")); return; }
        var slug = (string?)header?["slug"];
        long size;
        try { size = header?["sizeBytes"]?.GetValue<long>() ?? 0; }
        catch { try { size = (long)(header?["sizeBytes"]?.GetValue<double>() ?? 0); } catch { size = 0; } }
        if (slug is null || header?["sizeBytes"] is null) { await Reply(Err("bad header fields")); return; }
        if (!SafePath.IsSafeSlug(slug)) { await Reply(Err("invalid slug")); return; }
        if (size <= 0) { await Reply(Err("bad size")); return; }
        if (TakeExpectation(remoteIp, slug) is { } refusal) { await Reply(Err(refusal)); return; }

        var packDir = Path.Combine(Paths.Packs, slug);
        Directory.CreateDirectory(packDir);
        var zipPath = Path.Combine(packDir, "_incoming-world.zip");
        ProgressChanged?.Invoke("recv-start", null, slug);

        long received = 0;
        var complete = false;
        try
        {
            await using (var f = File.Create(zipPath))
            {
                if (overflow.Length > 0) { await f.WriteAsync(overflow); received += overflow.Length; }
                int lastPct = -1;
                using var bcts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                while (received < size)
                {
                    var want = (int)Math.Min(chunk.Length, size - received);
                    var n = await s.ReadAsync(chunk.AsMemory(0, want), bcts.Token);
                    if (n == 0) break;
                    await f.WriteAsync(chunk.AsMemory(0, n));
                    received += n;
                    var pct = (int)(received * 100 / size);
                    if (pct != lastPct && pct % 5 == 0) { lastPct = pct; ProgressChanged?.Invoke("recv", pct, $"{received / 1048576.0:0.0} MB"); }
                }
            }
            complete = received >= size;
            if (!complete)
            {
                ProgressChanged?.Invoke("error", null, "sender disconnected before the transfer finished");
                return;
            }
            await Task.Run(() => CompleteReceive(packDir, zipPath));
            Received?.Invoke(slug);
            ProgressChanged?.Invoke("recv-done", 100, slug);
            await Reply(new JsonObject { ["type"] = "OK" });
        }
        catch (Exception e)
        {
            await Reply(Err(e.Message));
            ProgressChanged?.Invoke("error", null, e.Message);
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }

    /// <summary>Unpack next to the live world, and only swap once it fully extracted.</summary>
    internal static void CompleteReceive(string packDir, string zipPath)
    {
        var worldDir = Path.Combine(packDir, "world");
        var staging = Path.Combine(packDir, "_incoming-world");
        var previous = Path.Combine(packDir, "world.previous");
        Deps.TryDeleteDir(staging);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            SafePath.SafeExtract(zip, staging);
        }
        catch
        {
            Deps.TryDeleteDir(staging);
            throw;
        }
        if (Directory.Exists(worldDir))
        {
            if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
            Directory.Move(worldDir, previous);
        }
        Directory.Move(staging, worldDir);
    }
}
