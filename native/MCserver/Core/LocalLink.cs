using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

public record GameInvite(string Id, string From, string FromIp, string? PackSlug, string? PackTitle, string Address, DateTimeOffset At);

/// <summary>
/// The link between MCserver and the Mono game mod: a tiny JSON-over-HTTP
/// API on 127.0.0.1:25583, reachable only from this PC.
///
///   GET  /v1/status          me, host, friends, invites, packs
///   POST /v1/host            { slug }  start hosting that pack
///   POST /v1/invite          { ip }    invite a friend to the server being hosted
///   POST /v1/invite/dismiss  { id }
///   POST /v1/handoff         { ip }    pass the host to a friend (we must be hosting)
///   status host.map { url, port, ready, firewall? } and host.waypointsRev (0.9.8)
///   GET  /v2/skins           { ok, skins: { "&lt;mcName&gt;": { hash, slim } } }  custom skins: mine and friends' (0.9.10)
///   GET  /v2/skins/&lt;mcName&gt;  the skin PNG (image/png), 404 when that player has no custom skin
///   /v2/*                             the fuller API for FM (Praeco's app), answered by UI/FmApi.cs
///
/// Browsers can't use it: requests carrying an Origin header, a Host header other
/// than the loopback address, or (for POST) no X-MCserver-Link header are refused.
///
/// Friends' copies of MCserver send each other INVITE over the coordination port (25580).
/// </summary>
public class LocalLink
{
    public static int Port { get; internal set; } = 25583;   // tests move it when a real MCserver holds it

    /// <summary>Does another MCserver already answer on this PC's link port? (A second copy, or one in another Windows session.)</summary>
    public static bool OtherMCserverRunning()
    {
        try
        {
            using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var text = c.GetStringAsync($"http://127.0.0.1:{Port}/v1/status").GetAwaiter().GetResult();
            return (string?)System.Text.Json.Nodes.JsonNode.Parse(text)?["app"] == "MCserver";
        }
        catch { return false; }
    }
    const int MaxRequest = 32 * 1024;
    /// <summary>POST /v2/packs/create carries the pack's icon (up to 512 KB, base64).</summary>
    const int MaxCreateRequest = 1024 * 1024;
    static readonly TimeSpan InviteLifetime = TimeSpan.FromMinutes(15);

    readonly AppCore _core;
    readonly Action<string, string, string> _note;
    readonly List<GameInvite> _invites = new();
    TcpListener? _listener;

    /// <summary>
    /// The v2 API (for FM, Praeco's app) is answered by the UI layer, which owns the window's actions.
    /// Called with (method, path, query, body) after the same safety checks as v1.
    /// </summary>
    public static Func<string, string, Dictionary<string, string>, JsonObject, Task<(int, JsonObject)>>? V2 { get; set; }

    public LocalLink(AppCore core, Action<string, string, string> note)
    {
        _core = core;
        _note = note;
    }

    public void Start()
    {
        if (_listener is not null) return;
        var l = new TcpListener(IPAddress.Loopback, Port);
        l.Start();
        _listener = l;
        _ = AcceptLoop(l);
    }

    public void Stop()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    async Task AcceptLoop(TcpListener l)
    {
        while (true)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(); }
            catch { break; }
            _ = HandleAsync(c);
        }
    }

    // ------------------------------------------------------------------ invites between friends

    /// <summary>Handles coordination-port messages Handoff doesn't know. Returns null for unknown types.</summary>
    public JsonObject? HandlePeerMessage(JsonObject msg)
    {
        if ((string?)msg["type"] != "INVITE") return null;
        var fromIp = (string?)msg["remoteIp"] ?? "";
        var address = (string?)msg["address"] ?? "";
        // Only accept invites to servers on the tailnet (or the sender's own loopback, for tests).
        var hostPart = HostOf(address);
        if (hostPart is null || !SafePath.IsTrustedPeer(hostPart) || (IPAddress.TryParse(hostPart, out var ha) && IPAddress.IsLoopback(ha) && fromIp != "127.0.0.1"))
            return new JsonObject { ["type"] = "ERROR", ["reason"] = "bad address" };

        var from = Trim((string?)msg["fromName"], 32) ?? fromIp;
        var inv = new GameInvite(Guid.NewGuid().ToString("N")[..12], from, fromIp,
            SafePath.IsSafeSlug((string?)msg["packSlug"]) ? (string?)msg["packSlug"] : null,
            Trim((string?)msg["packTitle"], 64), address, DateTimeOffset.UtcNow);
        lock (_invites)
        {
            _invites.RemoveAll(i => i.FromIp == fromIp);   // newest invite per friend
            _invites.Add(inv);
            if (_invites.Count > 10) _invites.RemoveAt(0);
        }
        _note("Game invite", $"{from} invited you to play{(inv.PackTitle is { } t ? " " + t : "")}. Press G in game to join.", "info");
        return new JsonObject { ["type"] = "OK" };
    }

    List<GameInvite> CurrentInvites()
    {
        lock (_invites)
        {
            _invites.RemoveAll(i => DateTimeOffset.UtcNow - i.At > InviteLifetime);
            return _invites.ToList();
        }
    }

    static string? Trim(string? s, int max) => s is null ? null : (s.Length > max ? s[..max] : s);

    static string? HostOf(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        if (address.StartsWith('['))
        {
            var end = address.IndexOf(']');
            return end > 0 ? address[1..end] : null;
        }
        var colon = address.LastIndexOf(':');
        return colon > 0 && address.IndexOf(':') == colon ? address[..colon] : address;
    }

    static string Join(string ip, int port) => ip.Contains(':') ? $"[{ip}]:{port}" : $"{ip}:{port}";

    // ------------------------------------------------------------------ status

    public JsonObject BuildStatus()
    {
        var ts = _core.Tailscale;
        var packs = Packs.ListInstalled().Where(p => p.Ready).ToList();
        string? Title(string? slug) => slug is null ? null : packs.FirstOrDefault(p => p.Slug == slug)?.Title ?? slug;

        JsonObject? host = null;
        if (_core.Handoff.LocalHost is { } lh)
        {
            host = new JsonObject
            {
                ["you"] = true,
                ["name"] = _core.Settings.MinecraftName ?? "You",
                ["ip"] = ts.Ip,
                ["address"] = Join("127.0.0.1", lh.McPort),
                ["packSlug"] = lh.PackSlug,
                ["packTitle"] = _core.Server.CurrentTitle ?? Title(lh.PackSlug),
                ["ready"] = _core.Server.Ready,
                ["players"] = new JsonArray(_core.Server.Players.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                // The live map (BlueMap) when the pack has it, and the shared waypoints' change counter.
                ["map"] = _core.MapFor(local: true, null, null),
                ["waypointsRev"] = _core.HostWaypointsRev,
            };
        }
        else if (_core.Handoff.RemoteHost is { } rh)
        {
            var pres = _core.PresenceOf(rh.Ip);
            var hosting = pres?["hosting"];
            host = new JsonObject
            {
                ["you"] = false,
                ["name"] = (string?)pres?["mcName"] ?? rh.Name,
                ["ip"] = rh.Ip,
                ["address"] = Join(rh.Ip, 25565),
                ["packSlug"] = rh.PackSlug,
                ["packTitle"] = (string?)hosting?["packTitle"] ?? Title(rh.PackSlug),
                // Older MCserver versions don't say; assume ready.
                ["ready"] = (bool?)hosting?["ready"] ?? true,
                ["players"] = new JsonArray(_core.HostPlayers.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                // Older MCserver hosts don't say: no map, rev 0.
                ["map"] = _core.MapFor(local: false, rh.Ip, hosting?["map"]),
                ["waypointsRev"] = Waypoints.Rev(hosting?["waypointsRev"]),
            };
        }

        return new JsonObject
        {
            ["app"] = "MCserver",
            ["version"] = AppInfo.Version,
            ["me"] = new JsonObject
            {
                ["mcName"] = _core.Settings.MinecraftName,
                ["ip"] = ts.Ip,
                ["tailscale"] = ts.LoggedIn && ts.Ip is not null,
            },
            ["host"] = host,
            ["friends"] = new JsonArray(_core.Friends.Select(f => (JsonNode)new JsonObject
            {
                ["name"] = f.Name, ["mcName"] = f.McName, ["ip"] = f.Ip, ["online"] = f.Online, ["hasApp"] = f.HasApp,
                ["activity"] = f.Activity, ["kind"] = f.Kind.ToString(), ["isHost"] = f.IsHost,
            }).ToArray()),
            ["invites"] = new JsonArray(CurrentInvites().Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id, ["from"] = i.From, ["packTitle"] = i.PackTitle, ["address"] = i.Address,
                ["at"] = i.At.ToUnixTimeMilliseconds(),
            }).ToArray()),
            ["packs"] = new JsonArray(packs.Select(p => (JsonNode)new JsonObject { ["slug"] = p.Slug, ["title"] = p.Title }).ToArray()),
        };
    }

    // ------------------------------------------------------------------ actions

    async Task<JsonObject> HostAsync(JsonObject body)
    {
        var slug = (string?)body["slug"];
        if (!SafePath.IsSafeSlug(slug)) return Fail("Which pack? This game wasn't set up by MCserver.");
        if (_core.Handoff.LocalHost is not null) return Ok("You're already hosting.");
        var claim = _core.ClaimHostAsync(slug!);
        // Starting can take a while (Java download, big packs). Answer within a few seconds either way.
        if (await Task.WhenAny(claim, Task.Delay(15000)) == claim)
        {
            var (ok, reason) = await claim;
            return ok ? Ok("Starting the server.") : Fail(reason ?? "Couldn't start hosting.");
        }
        _ = claim.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !t.Result.ok) _note("Couldn't start hosting", t.Result.reason ?? "", "bad");
        });
        return Ok("Starting the server.");
    }

    internal async Task<JsonObject> InviteAsync(JsonObject body)
    {
        var ip = (string?)body["ip"];
        var friend = _core.Friends.FirstOrDefault(f => f.Ip is not null && f.Ip == ip);
        if (friend is null) return Fail("That friend isn't on your Tailscale network.");
        if (!friend.HasApp) return Fail($"{friend.McName ?? friend.Name} doesn't have MCserver open.");

        string address; string? slug; string? title;
        if (_core.Handoff.LocalHost is { } lh)
        {
            if (_core.Tailscale.Ip is not { } myIp) return Fail("Tailscale is off on this PC.");
            address = Join(myIp, lh.McPort); slug = lh.PackSlug; title = _core.Server.CurrentTitle ?? lh.PackSlug;
        }
        else if (_core.Handoff.RemoteHost is { } rh)
        {
            address = Join(rh.Ip, 25565); slug = rh.PackSlug; title = _core.HostPackTitle ?? rh.PackSlug;
        }
        else return Fail("Nobody is hosting. Host first, then invite.");

        var reply = await Handoff.SendAsync(friend.Ip!, new JsonObject
        {
            ["type"] = "INVITE",
            ["fromName"] = _core.Settings.MinecraftName ?? _core.Tailscale.Hostname ?? "A friend",
            ["packSlug"] = slug, ["packTitle"] = title, ["address"] = address,
        });
        return (string?)reply?["type"] switch
        {
            "OK" => Ok("Invite sent."),
            null => Fail($"{friend.McName ?? friend.Name} didn't answer."),
            _ => Fail($"{friend.McName ?? friend.Name}'s MCserver is too old for invites. Ask them to update."),
        };
    }

    internal JsonObject Dismiss(JsonObject body)
    {
        var id = (string?)body["id"];
        lock (_invites) _invites.RemoveAll(i => i.Id == id);
        return Ok(null);
    }

    internal JsonObject HandOff(JsonObject body)
    {
        if (_core.Handoff.LocalHost is null) return Fail("You're not hosting.");
        var ip = (string?)body["ip"];
        var friend = _core.Friends.FirstOrDefault(f => f.Ip is not null && f.Ip == ip);
        if (friend is null || !friend.HasApp) return Fail("That friend doesn't have MCserver open.");
        // The handoff stops our server, so the player's game disconnects mid-request: run it detached.
        _ = Task.Run(async () =>
        {
            var (ok, reason) = await _core.HandOffToAsync(friend);
            if (ok) _note("Host passed", $"{friend.McName ?? friend.Name} is the host now.", "good");
            else _note("Couldn't pass the host", reason ?? "", "bad");
        });
        return Ok("Passing the host.");
    }

    static JsonObject Ok(string? message) => new() { ["ok"] = true, ["message"] = message };
    static JsonObject Fail(string message) => new() { ["ok"] = false, ["message"] = message };

    // ------------------------------------------------------------------ http

    async Task HandleAsync(TcpClient c)
    {
        using var _ = c;
        try
        {
            var s = c.GetStream();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (method, path, headers, body) = await ReadRequestAsync(s, cts.Token);
            if (method is null) return;
            var (code, reply) = await RouteAsync(method, path!, headers, body);
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            var type = "application/json; charset=utf-8";
            // A skin PNG for the game mod: the one route that isn't JSON (same safety checks, GET only).
            if (code == 200 && method == "GET" && SkinName(path!) is { } skinName)
            {
                if (Skins.PngFor(skinName, _core.Settings.MinecraftName) is { } png) { bytes = png; type = "image/png"; }
                else { code = 404; bytes = Encoding.UTF8.GetBytes(Fail("no custom skin").ToJsonString()); }
            }
            var head = $"HTTP/1.1 {code} {(code == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(head));
            await s.WriteAsync(bytes);
        }
        catch { }
    }

    async Task<(int, JsonObject)> RouteAsync(string method, string path, Dictionary<string, string> headers, string body)
    {
        // Refuse anything a web page could send: browsers always add Origin to cross-site
        // requests, and DNS rebinding shows up as a foreign Host header.
        if (headers.ContainsKey("origin")) return (403, Fail("forbidden"));
        if (!headers.TryGetValue("host", out var host) || (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}"))
            return (403, Fail("forbidden"));

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qi = path.IndexOf('?');
        if (qi >= 0)
        {
            foreach (var kv in path[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = kv.IndexOf('=');
                if (eq > 0) query[Uri.UnescapeDataString(kv[..eq])] = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
            }
            path = path[..qi];
        }

        // Custom skins (0.9.10), answered here so the game mod gets them whatever the UI is doing.
        if (path == "/v2/skins") return method == "GET" ? (200, Skins.StatusJson(_core.Settings.MinecraftName)) : (404, Fail("not found"));
        if (path.StartsWith("/v2/skins/")) return method == "GET" && SkinName(path) is not null ? (200, Ok(null)) : (404, Fail("not found"));

        if (path.StartsWith("/v2/"))
        {
            if (V2 is null) return (404, Fail("not found"));
            if (method == "POST" && (!headers.TryGetValue("x-mcserver-link", out var t2) || t2 != "1")) return (403, Fail("forbidden"));
            if (method is not ("GET" or "POST")) return (404, Fail("not found"));
            JsonObject body2;
            try { body2 = JsonNode.Parse(body.Length == 0 ? "{}" : body) as JsonObject ?? new JsonObject(); }
            catch { return (400, Fail("bad json")); }
            try { return await V2(method, path, query, body2); }
            catch (Exception e) { return (500, new JsonObject { ["ok"] = false, ["error"] = e.Message }); }
        }

        if (method == "GET" && path == "/v1/status") return (200, BuildStatus());
        if (method != "POST") return (404, Fail("not found"));
        if (!headers.TryGetValue("x-mcserver-link", out var tag) || tag != "1") return (403, Fail("forbidden"));

        JsonObject req;
        try { req = JsonNode.Parse(body.Length == 0 ? "{}" : body) as JsonObject ?? new JsonObject(); }
        catch { return (400, Fail("bad json")); }

        return path switch
        {
            "/v1/host" => (200, await HostAsync(req)),
            "/v1/invite" => (200, await InviteAsync(req)),
            "/v1/invite/dismiss" => (200, Dismiss(req)),
            "/v1/handoff" => (200, HandOff(req)),
            _ => (404, Fail("not found")),
        };
    }

    /// <summary>The player name in /v2/skins/&lt;name&gt; (query dropped, ".png" allowed), or null.</summary>
    internal static string? SkinName(string path)
    {
        var p = path.Split('?')[0];
        if (!p.StartsWith("/v2/skins/")) return null;
        var name = p["/v2/skins/".Length..];
        if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return Skins.IsValidName(name) ? name : null;
    }

    static async Task<(string? method, string? path, Dictionary<string, string> headers, string body)> ReadRequestAsync(Stream s, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buf = new List<byte>();
        var one = new byte[4096];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await s.ReadAsync(one, ct);
            if (n == 0) return (null, null, headers, "");
            buf.AddRange(one.AsSpan(0, n).ToArray());
            if (buf.Count > MaxRequest) return (null, null, headers, "");
            for (int i = 3; i < buf.Count; i++)
                if (buf[i - 3] == '\r' && buf[i - 2] == '\n' && buf[i - 1] == '\r' && buf[i] == '\n') { headerEnd = i + 1; break; }
        }
        var lines = Encoding.ASCII.GetString(buf.ToArray(), 0, headerEnd).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines[0].Split(' ');
        if (first.Length < 2) return (null, null, headers, "");
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }
        var len = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var l) ? l : 0;
        var maxBody = first[1].Split('?')[0] == "/v2/packs/create" ? MaxCreateRequest : MaxRequest;
        if (len < 0 || len > maxBody) return (null, null, headers, "");
        while (buf.Count - headerEnd < len)
        {
            var n = await s.ReadAsync(one, ct);
            if (n == 0) break;
            buf.AddRange(one.AsSpan(0, n).ToArray());
        }
        var body = Encoding.UTF8.GetString(buf.ToArray(), headerEnd, Math.Min(len, buf.Count - headerEnd));
        var path = first[1];
        return (first[0].ToUpperInvariant(), path, headers, body);
    }
}
