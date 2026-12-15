using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

public record LocalHostState(string PackSlug, int McPort, long Since);
public record RemoteHostState(string Ip, string Name, string? PackSlug, long? Since);

/// <summary>
/// Host handoff protocol over the tailnet — wire-compatible with the Electron app.
///
/// Every app listens on 25580 for one-shot JSON lines: one request, one reply, close.
///   WHO_IS_HOST      → WHO_IS_HOST_RESP { isHost, packSlug?, mcPort?, since? }
///   REQUEST_HANDOFF  { fromName, fromIp, packSlug } → HANDOFF_ACK { accepted, reason?, worldSyncPort? }
///   HANDOFF_DONE     { newHostIp, packSlug } → OK
///   PRESENCE (new)   → PRESENCE_RESP { mcName, game, hosting, packs, playing?, ... }
///                      0.9.6 adds playing {packSlug, hostIp} and lists only packs shared with the asker.
///                      0.9.8 adds hosting.map {port, ready} and hosting.waypointsRev.
///   WAYPOINTS (0.9.8) { op: list|add|remove, packSlug, author, waypoint?, id? } → WAYPOINTS_RESP { ok, rev, waypoints, waypoint?, error? }
///                      answered by the host only (AppCore.HandleWaypointsMessage).
///   PRESENCE_RESP 0.9.10 adds skin {hash (sha1 of the png), slim} when wearing a skin made in the editor.
///   SKIN (0.9.10) { name } → SKIN_RESP { ok, png (base64, ≤ 64 KB), slim, hash, error? } (Skins.HandlePeerMessage).
///   PROFILE (0.9.21) → PROFILE_RESP { mcName, packs [{slug, title, made, modCount, mods}], favorites, curated,
///                      badges (given to me), badgesForYou (I gave the asker) } (Profiles.BuildAnswer).
/// Older apps answer PRESENCE with ERROR, which we treat as "MCserver open, no details".
/// </summary>
public class Handoff
{
    public const int CoordPort = 25580;
    const int PeerTimeoutMs = 2000;

    public LocalHostState? LocalHost { get; private set; }
    public RemoteHostState? RemoteHost { get; private set; }
    public string? SelfIp { get; set; }

    public Func<Task<List<Peer>>> PeerProvider { get; set; } = () => Task.FromResult(new List<Peer>());
    /// <summary>Decides on an incoming REQUEST_HANDOFF. Gets the message (with remoteIp set), returns the ack fields.</summary>
    public Func<JsonObject, Task<(bool accepted, JsonObject extra)>>? IncomingHandoff { get; set; }
    /// <summary>Builds our answer to PRESENCE for the asking PC's address (packs not shared with it are left out).</summary>
    public Func<string?, JsonObject>? PresenceProvider { get; set; }
    /// <summary>Builds our answer to PROFILE for the asking PC's address (0.9.21).</summary>
    public Func<string?, Task<JsonObject>>? ProfileProvider { get; set; }
    /// <summary>Handles message types this class doesn't know (e.g. INVITE). Return null to answer ERROR.</summary>
    public Func<JsonObject, JsonObject?>? ExtraMessage { get; set; }

    public event Action? HostChanged;

    TcpListener? _listener;
    CancellationTokenSource? _cts;

    public void Start()
    {
        if (_listener is not null) return;
        _cts = new CancellationTokenSource();
        var l = new TcpListener(IPAddress.IPv6Any, CoordPort);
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
            try { c = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = HandleConn(c);
        }
    }

    // ------------------------------------------------------------------ state changes

    /// <summary>Become host for a pack, unless someone else already is (two-phase, with a deterministic tiebreak).</summary>
    public async Task<(bool ok, string? reason)> ClaimHostAsync(string packSlug, int mcPort = 25565)
    {
        if (LocalHost is not null) return (false, "You are already hosting");
        var pre = await FindHostingPeerAsync();
        if (pre is not null) return (false, $"{pre.Value.name} is already hosting {pre.Value.packSlug}");

        var since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        LocalHost = new LocalHostState(packSlug, mcPort, since);

        var conflict = await FindHostingPeerAsync();
        if (conflict is not null && PeerClaimWins(conflict.Value.ip, conflict.Value.since, since))
        {
            LocalHost = null;
            return (false, $"{conflict.Value.name} claimed host at the same moment — they won the tiebreak");
        }
        RemoteHost = null;
        HostChanged?.Invoke();
        return (true, null);
    }

    /// <summary>Mark ourselves host without polling — used right after receiving a world in a handoff.</summary>
    public void SetLocalHost(string packSlug, int mcPort = 25565)
    {
        LocalHost = new LocalHostState(packSlug, mcPort, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        RemoteHost = null;
    }

    public void ReleaseLocal()
    {
        LocalHost = null;
        HostChanged?.Invoke();
    }

    public void MarkRemoteHost(string ip, string name, string? packSlug)
    {
        RemoteHost = new RemoteHostState(ip, name, packSlug, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        LocalHost = null;
        HostChanged?.Invoke();
    }

    public void RaiseHostChanged() => HostChanged?.Invoke();

    bool PeerClaimWins(string peerIp, long? theirSince, long ourSince)
    {
        var t = theirSince ?? long.MaxValue;
        if (t < ourSince) return true;
        if (t > ourSince) return false;
        return string.CompareOrdinal(peerIp, SelfIp ?? "") < 0;
    }

    async Task<(string ip, string name, string? packSlug, long? since)?> FindHostingPeerAsync()
    {
        var peers = (await PeerProvider()).Where(p => p.Online && p.Ip is not null).ToList();
        var answers = await Task.WhenAll(peers.Select(async p => (p, resp: await SendAsync(p.Ip!, new JsonObject { ["type"] = "WHO_IS_HOST" }))));
        foreach (var (p, resp) in answers)
            if ((bool?)resp?["isHost"] == true)
                return (p.Ip!, p.Name, (string?)resp!["packSlug"], (long?)resp["since"]?.AsValue().GetValue<double>());
        return null;
    }

    public Task<JsonNode?> RequestHandoffAsync(string peerIp, string packSlug, string fromName, string fromIp) =>
        SendAsync(peerIp, new JsonObject
        {
            ["type"] = "REQUEST_HANDOFF", ["fromName"] = fromName, ["fromIp"] = fromIp, ["packSlug"] = packSlug,
        }, timeoutMs: 8000);

    public Task<JsonNode?> SendHandoffDoneAsync(string peerIp, string newHostIp, string packSlug) =>
        SendAsync(peerIp, new JsonObject { ["type"] = "HANDOFF_DONE", ["newHostIp"] = newHostIp, ["packSlug"] = packSlug });

    public Task<JsonNode?> AskPresenceAsync(string peerIp) =>
        SendAsync(peerIp, new JsonObject { ["type"] = "PRESENCE" });

    public Task<JsonNode?> AskProfileAsync(string peerIp) =>
        SendAsync(peerIp, new JsonObject { ["type"] = "PROFILE" }, timeoutMs: 10000);

    public Task<JsonNode?> AskWhoIsHostAsync(string peerIp) =>
        SendAsync(peerIp, new JsonObject { ["type"] = "WHO_IS_HOST" });

    /// <summary>Update RemoteHost from a round of WHO_IS_HOST answers (done by the presence poller).</summary>
    public void ApplyPoll(IEnumerable<(Peer peer, JsonNode? whoIsHost)> answers)
    {
        if (LocalHost is not null) return;
        var was = RemoteHost?.Ip;
        var found = answers.FirstOrDefault(a => (bool?)a.whoIsHost?["isHost"] == true);
        if (found.peer is not null)
        {
            RemoteHost = new RemoteHostState(found.peer.Ip!, found.peer.Name, (string?)found.whoIsHost!["packSlug"],
                (long?)found.whoIsHost["since"]?.AsValue().GetValue<double>());
        }
        else RemoteHost = null;
        if (was != RemoteHost?.Ip) HostChanged?.Invoke();
    }

    // ------------------------------------------------------------------ wire

    async Task HandleConn(TcpClient c)
    {
        using var _ = c;
        var remoteIp = SafePath.IpOf(c.Client.RemoteEndPoint);
        if (!SafePath.IsTrustedPeer(remoteIp)) return;
        try
        {
            c.ReceiveTimeout = 5000;
            var stream = c.GetStream();
            var line = await ReadLineAsync(stream, 64 * 1024, TimeSpan.FromSeconds(5));
            if (line is null) return;
            if (JsonNode.Parse(line) is not JsonObject msg) return;
            msg["remoteIp"] = remoteIp;
            var reply = await DispatchAsync(msg);
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n");
            await stream.WriteAsync(bytes);
        }
        catch { }
    }

    async Task<JsonObject> DispatchAsync(JsonObject msg)
    {
        switch ((string?)msg["type"])
        {
            case "WHO_IS_HOST":
                var h = LocalHost;
                var r = new JsonObject { ["type"] = "WHO_IS_HOST_RESP", ["isHost"] = h is not null };
                if (h is not null) { r["packSlug"] = h.PackSlug; r["mcPort"] = h.McPort; r["since"] = h.Since; }
                return r;

            case "REQUEST_HANDOFF":
                if (IncomingHandoff is null) return Ack(false, new JsonObject { ["reason"] = "not ready" });
                var decide = IncomingHandoff(msg);
                if (await Task.WhenAny(decide, Task.Delay(5000)) != decide)
                    return Ack(false, new JsonObject { ["reason"] = "timeout" });
                var (accepted, extra) = await decide;
                return Ack(accepted, extra);

            case "HANDOFF_DONE":
                var newHostIp = (string?)msg["newHostIp"];
                var isSelf = SelfIp is not null && newHostIp == SelfIp;
                if (LocalHost is null && !isSelf && newHostIp is not null)
                    MarkRemoteHost(newHostIp, newHostIp, (string?)msg["packSlug"]);
                return new JsonObject { ["type"] = "OK" };

            case "PRESENCE":
                var p = PresenceProvider?.Invoke((string?)msg["remoteIp"]) ?? new JsonObject();
                p["type"] = "PRESENCE_RESP";
                return p;

            case "PROFILE" when ProfileProvider is not null:
                var build = ProfileProvider((string?)msg["remoteIp"]);
                if (await Task.WhenAny(build, Task.Delay(6000)) != build)
                    return new JsonObject { ["type"] = "ERROR", ["reason"] = "timeout" };
                return await build;

            default:
                if (ExtraMessage?.Invoke(msg) is { } extraReply) return extraReply;
                return new JsonObject { ["type"] = "ERROR", ["reason"] = "unknown message type" };
        }

        static JsonObject Ack(bool accepted, JsonObject extra)
        {
            var o = new JsonObject { ["type"] = "HANDOFF_ACK", ["accepted"] = accepted };
            foreach (var (k, v) in extra.ToList()) { extra.Remove(k); o[k] = v; }
            return o;
        }
    }

    /// <summary>Send one JSON line to peer:25580, read one JSON line back. Null on any failure.</summary>
    public static async Task<JsonNode?> SendAsync(string peerIp, JsonObject msg, int timeoutMs = PeerTimeoutMs, int port = CoordPort)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            using var c = new TcpClient(IPAddress.TryParse(peerIp, out var a) ? a.AddressFamily : AddressFamily.InterNetwork);
            await c.ConnectAsync(peerIp, port, cts.Token);
            var s = c.GetStream();
            await s.WriteAsync(Encoding.UTF8.GetBytes(msg.ToJsonString() + "\n"), cts.Token);
            var line = await ReadLineAsync(s, 1024 * 1024, TimeSpan.FromMilliseconds(timeoutMs), cts.Token);
            return line is null ? null : JsonNode.Parse(line);
        }
        catch { return null; }
    }

    internal static async Task<string?> ReadLineAsync(Stream s, int max, TimeSpan timeout, CancellationToken outer = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(timeout);
        var buf = new List<byte>();
        var one = new byte[4096];
        while (true)
        {
            var n = await s.ReadAsync(one, cts.Token);
            if (n == 0) return null;
            for (int i = 0; i < n; i++)
            {
                if (one[i] == (byte)'\n') return Encoding.UTF8.GetString(buf.ToArray());
                buf.Add(one[i]);
            }
            if (buf.Count > max) return null;
        }
    }
}
