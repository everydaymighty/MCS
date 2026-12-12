using System.Text.Json.Nodes;

namespace MCserver.Core;

public enum ActivityKind { Offline, NoApp, Online, InGame, Playing, Hosting }

/// <summary>A pack a friend has that we don't (IsUpdate=false), or a newer copy of one we have.</summary>
public record PackOffer(string Slug, string Title, string? McVersion, string? Loader, string FromIp, string FromName, bool IsUpdate, DateTimeOffset Revision);

public record FriendInfo(
    string Name, string? Ip, bool Online, bool HasApp, string? McName,
    string Activity, ActivityKind Kind, bool IsHost, string? Os,
    /// <summary>The pack they're on right now (hosting it or on a server with it), and the host's address.</summary>
    string? PlayingSlug = null, string? PlayingHostIp = null);

/// <summary>
/// The glue between the modules: claiming host, handing it off, receiving a
/// world, and keeping an eye on friends. The UI only talks to this class.
/// </summary>
public class AppCore
{
    public Handoff Handoff { get; } = new();
    public WorldSync WorldSync { get; } = new();
    public MinecraftServer Server { get; } = new();
    public Settings Settings { get; } = Settings.Load();
    public PackSync PackSync { get; } = new();
    /// <summary>Local API for the Mono game mod (127.0.0.1:25583).</summary>
    public LocalLink? Link { get; private set; }
    public List<PackOffer> PackOffers { get; private set; } = new();
    public event Action? PacksChanged;
    public event Action<string, int?, string?>? PackProgress;
    string? _fetching;

    public TailscaleStatus Tailscale { get; private set; } = new(false, false, null, null);
    /// <summary>Tailscale's files, service, tray app and CLI, from the last poll (for the Tailscale check).</summary>
    public TsFacts? TailscaleFacts { get; private set; }
    public List<FriendInfo> Friends { get; private set; } = new();
    public string? GameTitle { get; private set; }
    /// <summary>Players on whichever server is being hosted right now (ours or a friend's).</summary>
    public IReadOnlyList<string> HostPlayers { get; private set; } = Array.Empty<string>();
    public string? HostPackTitle { get; private set; }

    public event Action? NetworkChanged;      // tailscale, friends, host
    public event Action<string>? Notice;       // short messages for a toast: "title|body|kind"
    public event Action<string>? HandoffPhase;
    public event Action<string, int?, string?>? WorldProgress;

    List<Peer> _peers = new();
    readonly Dictionary<string, JsonNode?> _presence = new();

    public async Task StartAsync()
    {
        Paths.Ensure();
        if (string.IsNullOrEmpty(Settings.MinecraftName) && MinecraftClient.DetectLauncherName() is { } n)
        {
            Settings.MinecraftName = n;
            Settings.Save();
        }

        Handoff.PeerProvider = async () => await WithManualAsync((await Core.Tailscale.QueryAsync()).peers);
        Handoff.IncomingHandoff = OnIncomingHandoffAsync;
        Handoff.PresenceProvider = BuildPresence;
        Handoff.ProfileProvider = ip => Task.Run(() => BuildProfile(ip));
        PackSync.MayServe = (slug, ip) => PackSharing.Allows(Settings, slug, ip, _peers);
        Handoff.HostChanged += () => NetworkChanged?.Invoke();
        // A window snapshot (--snapshot) only renders; it never takes the network ports.
        var listen = !NoListeners;
        // Ports held by another MCserver aren't worth a warning: that copy does the work.
        bool OtherIsUs() => LocalLink.OtherMCserverRunning();
        try { if (listen) Handoff.Start(); }
        catch (Exception e) when (!OtherIsUs()) { Note("Handoff unavailable", $"Port {Handoff.CoordPort} is in use by another program. Close any other copy of MCserver (or the old MCS app) and reopen this one.", "bad"); }
        catch { }
        try { if (listen) WorldSync.StartReceiver(); }
        catch (Exception e) when (!OtherIsUs()) { Note("World sync unavailable", $"Port {WorldSync.Port} is in use by another program. Close any other copy of MCserver (or the old MCS app) and reopen this one.", "bad"); }
        catch { }

        PackSync.CanReplace = slug => Server.CurrentSlug != slug;
        PackSync.ProgressChanged += (s, p, d) => PackProgress?.Invoke(s, p, d);
        try { if (listen) PackSync.Start(); }
        catch (Exception e) when (!OtherIsUs()) { Note("Pack sharing unavailable", $"Port {PackSync.Port} is in use by another program. Close any other copy of MCserver (or the old MCS app) and reopen this one.", "bad"); }
        catch { }

        Link = new LocalLink(this, Note);
        Handoff.ExtraMessage = msg => Link.HandlePeerMessage(msg) ?? HandleWaypointsMessage(msg) ?? Skins.HandlePeerMessage(msg, Settings.MinecraftName);
        try { if (listen) Link.Start(); }
        catch when (!OtherIsUs()) { Note("Game link unavailable", $"Port {LocalLink.Port} is in use by another program, so the Mono mod can't reach this app.", "bad"); }
        catch { }

        WorldSync.Received += slug => _ = OnWorldReceivedAsync(slug);
        WorldSync.ProgressChanged += (s, p, d) => WorldProgress?.Invoke(s, p, d);

        Server.Exited += (code, intentional) =>
        {
            if (!intentional && Handoff.LocalHost is not null)
            {
                Handoff.ReleaseLocal();
                Note("Server stopped", $"The server process died (code {code}). You are no longer hosting.", "bad");
            }
        };
        Server.PlayersChanged += () => { RebuildFriends(); NetworkChanged?.Invoke(); };

        await PollAsync();
        _ = PollLoop();
    }

    /// <summary>True once friends have been asked at least once (before that the list is empty, not "nobody").</summary>
    public bool Polled { get; private set; }

    /// <summary>Set for --snapshot: don't open any network port.</summary>
    public static bool NoListeners;

    void Note(string title, string body, string kind = "info") => Notice?.Invoke($"{title}|{body}|{kind}");

    // ------------------------------------------------------------------ polling

    async Task PollLoop()
    {
        while (true)
        {
            await Task.Delay(4000);
            try { await PollAsync(); } catch { }
        }
    }

    public async Task PollAsync()
    {
        var (status, tsPeers) = await Core.Tailscale.QueryAsync();
        Tailscale = status;
        TailscaleFacts = Core.Tailscale.Facts(status);
        Handoff.SelfIp = status.Ip;
        var peers = await WithManualAsync(tsPeers);
        GameTitle = MinecraftClient.RunningGameTitle();

        var online = peers.Where(p => p.Online && p.Ip is not null).ToList();
        var results = await Task.WhenAll(online.Select(async p =>
        {
            var who = Handoff.AskWhoIsHostAsync(p.Ip!);
            var pres = Handoff.AskPresenceAsync(p.Ip!);
            return (peer: p, who: await who, pres: await pres);
        }));

        // A hand-added friend counts as online when their MCserver answered.
        peers = peers.Select(p => p.Manual ? p with { Online = results.Any(r => r.peer.Ip == p.Ip && (r.pres is not null || r.who is not null)) } : p).ToList();
        _peers = peers;
        lock (_presence)
        {
            _presence.Clear();
            foreach (var r in results) _presence[r.peer.Ip!] = r.pres ?? (r.who is not null ? new JsonObject { ["legacy"] = true } : null);
        }
        Handoff.ApplyPoll(results.Select(r => (r.peer, r.who)));
        RebuildFriends();
        RebuildPackOffers();
        Polled = true;
        await RefreshMapAsync();
        NetworkChanged?.Invoke();
        _ = AutoUpdatePacksAsync();
        // 0.9.10: fetch friends' custom skins whose hash changed (for the game mod's /v2/skins).
        _ = Skins.SyncFriendsAsync(results.Where(r => r.pres is not null).Select(r => (r.peer.Ip!, r.pres)));
        // 0.9.21: keep friends' profiles fresh while they're online, so they still open when they're not.
        _ = PrefetchProfilesAsync(results.Where(r => r.pres is not null && (bool?)r.pres["legacy"] != true).Select(r => r.peer).ToList());
    }

    // ------------------------------------------------------------------ friend profiles (0.9.21)

    /// <summary>Names and pictures of the mods in my packs, for my profile.</summary>
    public PackModNames ModNames { get; } = new();
    /// <summary>A friend's profile was fetched (their PC name). Badges friends gave me may have changed too.</summary>
    public event Action<string>? ProfileFetched;
    readonly Dictionary<string, DateTimeOffset> _profileAsked = new();
    int _prefetching;
    static readonly TimeSpan ProfileRefresh = TimeSpan.FromMinutes(10);

    /// <summary>My PROFILE answer for the PC at <paramref name="askerIp"/>: only packs shared with it.</summary>
    internal JsonObject BuildProfile(string? askerIp)
    {
        var norm = SafePath.NormalizeIp(askerIp);
        var asker = _peers.FirstOrDefault(p => p.Ip is not null && SafePath.NormalizeIp(p.Ip) == norm);
        var packs = Packs.ListInstalled()
            .Where(p => p.Ready && PackSharing.Allows(Settings, p.Slug, askerIp, _peers))
            .Select(p =>
            {
                var mods = ModNames.ModsOf(p);
                return new ProfilePack
                {
                    Slug = p.Slug, Title = p.Title, McVersion = p.Meta!.McVersion, Loader = p.Meta.Loader, Version = p.Meta.VersionNumber,
                    Made = p.Meta.Source == "created", ModCount = mods.Count, Mods = mods,
                };
            }).ToList();
        return Profiles.BuildAnswer(Settings, packs, asker?.Name);
    }

    /// <summary>A friend's profile: fresh from their MCserver when it answers, else the last one we kept. Live tells which.</summary>
    public async Task<(FriendProfile? profile, bool live)> FetchProfileAsync(FriendInfo f)
    {
        if (f.Online && f.Ip is not null && await AskProfileAsync(f.Name, f.Ip, f.McName ?? f.Name) is { } fresh)
            return (fresh, true);
        return (Profiles.LoadFriend(f.Name), false);
    }

    async Task<FriendProfile?> AskProfileAsync(string pcName, string ip, string displayName)
    {
        lock (_profileAsked) _profileAsked[Profiles.Key(pcName)] = DateTimeOffset.UtcNow;
        var parsed = Profiles.ParseAnswer(await Handoff.AskProfileAsync(ip));
        if (parsed is not { } p) return null;
        Profiles.SaveFriend(pcName, p.profile);
        if (Profiles.Receive(Settings, pcName, p.profile.McName ?? displayName, p.forMe)) Settings.Save();
        ProfileFetched?.Invoke(pcName);
        return p.profile;
    }

    async Task PrefetchProfilesAsync(List<Peer> peers)
    {
        if (Interlocked.Exchange(ref _prefetching, 1) == 1) return;
        try
        {
            foreach (var p in peers)
            {
                if (p.Ip is null) continue;
                DateTimeOffset last;
                lock (_profileAsked) _profileAsked.TryGetValue(Profiles.Key(p.Name), out last);
                if (DateTimeOffset.UtcNow - last < ProfileRefresh) continue;
                JsonNode? pres;
                lock (_presence) _presence.TryGetValue(p.Ip, out pres);
                try { await AskProfileAsync(p.Name, p.Ip, (string?)pres?["mcName"] ?? p.Name); } catch { }
            }
        }
        finally { Interlocked.Exchange(ref _prefetching, 0); }
    }

    /// <summary>Give a friend a badge (kept here; their MCserver picks it up the next time it asks for my profile).</summary>
    public string? GiveBadge(string friendPc, string label, string? icon = null, string? color = null)
    {
        var why = Profiles.Give(Settings, friendPc, label, icon, color);
        if (why is null) Settings.Save();
        return why;
    }

    public void TakeBadge(string friendPc, string label)
    {
        if (Profiles.Take(Settings, friendPc, label)) Settings.Save();
    }

    // ------------------------------------------------------------------ live map (BlueMap)

    /// <summary>The live map of the pack I'm hosting, or null (not hosting, or no BlueMap in it).</summary>
    public MapState? Map { get; private set; }
    readonly Dictionary<int, string> _firewall = new();

    async Task RefreshMapAsync()
    {
        if (Handoff.LocalHost is not { } lh || !Server.Running) { Map = null; return; }
        var dir = Path.Combine(Paths.Packs, lh.PackSlug);
        if (!BlueMap.IsInstalled(dir)) { Map = null; return; }
        var port = BlueMap.ReadPort(dir);
        var ready = Server.Ready && await BlueMap.ProbeAsync(port);
        if (!_firewall.TryGetValue(port, out var fw))
        {
            fw = await BlueMap.RuleExistsAsync(port) switch { true => "ok", false => "missing", null => "unknown" };
            _firewall[port] = fw;
        }
        var was = Map;
        Map = new MapState(port, ready, fw);
        if (ready && was is not { Ready: true })
            Note("Live map is up", $"You and your friends can open it in FM, or at http://localhost:{port}/ on this PC.", "good");
    }

    /// <summary>Add the Windows firewall rule for the map port (asks for an admin's OK).</summary>
    public async Task<(bool ok, string message)> AllowMapThroughFirewallAsync()
    {
        if (Map is not { } m) return (false, "No live map right now. Host a pack that has BlueMap.");
        var r = await BlueMap.AddRuleAsync(m.Port);
        _firewall.Remove(m.Port);
        await RefreshMapAsync();
        return r;
    }

    /// <summary>The map as this PC should open it: our own, or the host's over Tailscale. Null when there's none.</summary>
    public JsonObject? MapFor(bool local, string? hostIp, JsonNode? presenceMap)
    {
        if (local)
            return Map is { } m ? new JsonObject { ["url"] = $"http://127.0.0.1:{m.Port}/", ["port"] = m.Port, ["ready"] = m.Ready, ["firewall"] = m.Firewall } : null;
        if (presenceMap is not JsonObject pm || hostIp is null || !SafePath.IsTrustedPeer(hostIp)) return null;
        int port; bool ready;
        try { port = (int?)pm["port"] ?? 0; ready = (bool?)pm["ready"] ?? false; } catch { return null; }
        if (port is <= 0 or > 65535) return null;
        var ip = SafePath.NormalizeIp(hostIp);
        return new JsonObject { ["url"] = $"http://{(ip.Contains(':') ? $"[{ip}]" : ip)}:{port}/", ["port"] = port, ["ready"] = ready };
    }

    /// <summary>The live map of whoever is hosting, as this PC opens it (same as status host.map).</summary>
    public JsonObject? CurrentMap()
    {
        if (Handoff.LocalHost is not null) return MapFor(local: true, null, null);
        if (Handoff.RemoteHost is { } rh) return MapFor(local: false, rh.Ip, PresenceOf(rh.Ip)?["hosting"]?["map"]);
        return null;
    }

    /// <summary>Open the live map in the browser. Null when opened, else why not.</summary>
    public string? OpenMap()
    {
        if (CurrentMap() is not { } m) return "No live map right now. The host's pack needs BlueMap.";
        if ((bool?)m["ready"] != true) return "The map is still starting. Try again in a minute.";
        // Deps.OpenUrl is https only; this http URL is built here from loopback or a checked Tailscale address.
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo((string)m["url"]!) { UseShellExecute = true }); return null; }
        catch (Exception e) { return "Couldn't open the browser: " + e.Message; }
    }

    // ------------------------------------------------------------------ shared waypoints

    /// <summary>Where the host's coordination port is (tests move it when a real MCserver holds 25580).</summary>
    internal static int PeerPort = Handoff.CoordPort;

    /// <summary>The last list a host sent us, kept for when they don't answer.</summary>
    (string slug, long rev, JsonArray list)? _waypointCache;

    /// <summary>
    /// List, add or remove waypoints (op "list" | "add" | "remove") on the world being played:
    /// mine when I host it, the host's over the coordination port when a friend does, or the copy
    /// on this PC when nobody is hosting that pack.
    /// </summary>
    public async Task<JsonObject> WaypointsAsync(string? slug, string op, JsonObject? waypoint = null, string? id = null)
    {
        if (slug is not null && !SafePath.IsSafeSlug(slug)) return WpFail("No pack with that name.");
        if (Handoff.LocalHost is { } lh && (slug is null || slug == lh.PackSlug))
            return WaypointsHere(lh.PackSlug, op, waypoint, id, Settings.MinecraftName, "here");

        if (Handoff.RemoteHost is { PackSlug: { } rs } rh && (slug is null || slug == rs))
        {
            var reply = await Handoff.SendAsync(rh.Ip, new JsonObject
            {
                ["type"] = "WAYPOINTS", ["op"] = op, ["packSlug"] = rs, ["author"] = Settings.MinecraftName,
                ["waypoint"] = waypoint?.DeepClone(), ["id"] = id,
            }, timeoutMs: 4000, port: PeerPort);
            var host = FriendlyName(rh.Ip, rh.Name);
            if (reply is JsonObject r && r["type"] is JsonValue t && t.TryGetValue<string>(out var ts) && ts == "WAYPOINTS_RESP")
            {
                // The friend's answer is checked again, field by field, before FM sees it.
                if (!(r["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && ok))
                    return WpFail(r["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es[..Math.Min(es.Length, 200)] : "The host said no.");
                var list = Waypoints.ToJson(Waypoints.FromJson(r["waypoints"]));
                var rev = Waypoints.Rev(r["rev"]);
                _waypointCache = (rs, rev, (JsonArray)list.DeepClone());
                var o = new JsonObject { ["ok"] = true, ["pack"] = rs, ["source"] = "host", ["hostName"] = host, ["rev"] = rev, ["waypoints"] = list };
                if (op == "add" && r["waypoint"] is JsonObject added && Waypoints.FromJson(new JsonArray(added.DeepClone())).FirstOrDefault() is { } aw)
                    o["waypoint"] = aw.ToJson();
                return o;
            }
            if (op == "list" && _waypointCache is { } c && c.slug == rs)
                return new JsonObject { ["ok"] = true, ["pack"] = rs, ["source"] = "host", ["hostName"] = host, ["stale"] = true, ["rev"] = c.rev, ["waypoints"] = c.list.DeepClone() };
            return WpFail(reply is null ? $"{host}'s MCserver didn't answer." : $"{host}'s MCserver is too old for shared waypoints. Ask them to update.");
        }

        if (slug is null) return WpFail("Nobody is hosting. Waypoints live with the world, so say which pack (pack).");
        if (!Packs.ListInstalled().Any(p => p.Slug == slug)) return WpFail("No pack with that name.");
        if (Handoff.RemoteHost is not null || Handoff.LocalHost is not null)
            return WpFail("Someone is hosting another pack right now. Waypoints of this one can change when it's hosted.");
        return WaypointsHere(slug, op, waypoint, id, Settings.MinecraftName, "saved");
    }

    static JsonObject WpFail(string error) => new() { ["ok"] = false, ["error"] = error };

    static JsonObject WaypointsHere(string slug, string op, JsonObject? waypoint, string? id, string? author, string source)
    {
        var dir = Path.Combine(Paths.Packs, slug);
        JsonObject Done(JsonObject o)
        {
            var (list, rev) = Waypoints.Load(dir);
            o["ok"] = true; o["pack"] = slug; o["source"] = source; o["rev"] = rev; o["waypoints"] = Waypoints.ToJson(list);
            return o;
        }
        switch (op)
        {
            case "list": return Done(new JsonObject());
            case "add":
                if (waypoint is null) return WpFail("Send the waypoint: { name, x, y, z, dimension?, color? }.");
                var (w, _, error) = Waypoints.Add(dir, waypoint, author);
                return w is null ? WpFail(error ?? "Couldn't add it.") : Done(new JsonObject { ["waypoint"] = w.ToJson() });
            case "remove":
                var (removed, _) = Waypoints.Remove(dir, id);
                return removed ? Done(new JsonObject()) : WpFail("That waypoint isn't there any more.");
            default: return WpFail("op is list, add or remove.");
        }
    }

    /// <summary>A friend's WAYPOINTS message: only the host answers, and only friends the pack is shared with.</summary>
    internal JsonObject? HandleWaypointsMessage(JsonObject msg)
    {
        if ((string?)msg["type"] != "WAYPOINTS") return null;
        JsonObject Resp(JsonObject o) { o["type"] = "WAYPOINTS_RESP"; return o; }
        try
        {
            var slug = (string?)msg["packSlug"];
            var from = (string?)msg["remoteIp"];
            if (Handoff.LocalHost is not { } lh || lh.PackSlug != slug) return Resp(WpFail("I'm not hosting that pack."));
            if (!PackSharing.Allows(Settings, lh.PackSlug, from, _peers)) return Resp(WpFail("That pack isn't shared with you."));
            var op = (string?)msg["op"] ?? "list";
            var wp = msg["waypoint"] as JsonObject;
            var r = WaypointsHere(lh.PackSlug, op, wp, (string?)msg["id"], (string?)msg["author"], "host");
            r.Remove("source");
            return Resp(r);
        }
        catch { return Resp(WpFail("Bad waypoint message.")); }
    }

    /// <summary>The change counter of the world being hosted here, so friends know when to ask again.</summary>
    public long HostWaypointsRev => Handoff.LocalHost is { } lh ? Waypoints.Load(Path.Combine(Paths.Packs, lh.PackSlug)).rev : 0;

    /// <summary>
    /// Tailscale's peers plus the friends added by hand that Tailscale doesn't list
    /// (a shared machine, say). Hand-added ones start as online so they get asked for presence.
    /// </summary>
    async Task<List<Peer>> WithManualAsync(List<Peer> peers)
    {
        var list = new List<Peer>(peers);
        foreach (var entry in Settings.ManualFriends.ToList())
        {
            if (Core.Tailscale.MatchPeer(entry, peers) is not null) continue;   // listed anyway
            var ip = await ResolveFriendAsync(entry);
            if (ip is null || ip == Tailscale.Ip || list.Any(p => p.Ip == ip)) continue;
            list.Add(new Peer(entry, ip, true, null, null, Manual: true));
        }
        return list;
    }

    /// <summary>A Tailscale address for what was typed: the IP itself, or a name MagicDNS knows. Only 100.64/10 and Tailscale's IPv6 count.</summary>
    public static async Task<string?> ResolveFriendAsync(string typed)
    {
        typed = typed.Trim().TrimEnd('.');
        if (typed.Length is 0 or > 253) return null;
        if (System.Net.IPAddress.TryParse(typed, out var a))
            return SafePath.IsTrustedPeer(typed) && !System.Net.IPAddress.IsLoopback(a) ? a.ToString() : null;
        if (!System.Text.RegularExpressions.Regex.IsMatch(typed, @"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$")) return null;
        try
        {
            using var cts = new CancellationTokenSource(3000);
            var addrs = await System.Net.Dns.GetHostAddressesAsync(typed, cts.Token);
            return addrs.Select(x => x.IsIPv4MappedToIPv6 ? x.MapToIPv4() : x)
                .FirstOrDefault(x => !System.Net.IPAddress.IsLoopback(x) && SafePath.IsTrustedPeer(x.ToString()))?.ToString();
        }
        catch { return null; }
    }

    /// <summary>Add a friend by Tailscale IP or name. Returns null when added, else why not.</summary>
    public async Task<string?> AddManualFriendAsync(string typed)
    {
        typed = typed.Trim().TrimEnd('.');
        if (typed.Length == 0) return "Type their Tailscale IP (100.x.y.z) or PC name.";
        if (Core.Tailscale.MatchPeer(typed, _peers.Where(p => !p.Manual)) is { } known)
            return $"{known.Name} is already on your network, so they're in your list already.";
        var ip = await ResolveFriendAsync(typed);
        if (ip is null)
            return "That isn't a Tailscale address MCserver can reach. Ask them for the 100.x.y.z address shown at the bottom of Add a friend in their MCserver.";
        if (ip == Tailscale.Ip) return "That's this PC.";
        if (Settings.ManualFriends.Any(f => string.Equals(f, typed, StringComparison.OrdinalIgnoreCase)))
            return "They're in your list already.";
        Settings.ManualFriends.Add(typed);
        Settings.Save();
        await PollAsync();
        return null;
    }

    public void RemoveManualFriend(string entry)
    {
        Settings.ManualFriends.RemoveAll(f => string.Equals(f, entry, StringComparison.OrdinalIgnoreCase));
        Settings.Save();
        _peers = _peers.Where(p => !(p.Manual && string.Equals(p.Name, entry, StringComparison.OrdinalIgnoreCase))).ToList();
        RebuildFriends(); NetworkChanged?.Invoke();
    }

    void RebuildFriends()
    {
        // Who is on the server right now?
        if (Handoff.LocalHost is not null)
        {
            HostPlayers = Server.Players;
            HostPackTitle = Server.CurrentTitle ?? PackTitle(Handoff.LocalHost.PackSlug);
        }
        else if (Handoff.RemoteHost is { } rh)
        {
            JsonNode? hp;
            lock (_presence) _presence.TryGetValue(rh.Ip, out hp);
            HostPlayers = hp?["hosting"]?["players"]?.AsArray().Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();
            HostPackTitle = (string?)hp?["hosting"]?["packTitle"] ?? PackTitle(rh.PackSlug);
        }
        else { HostPlayers = Array.Empty<string>(); HostPackTitle = null; }

        var hostName = Handoff.LocalHost is not null ? "your" : Handoff.RemoteHost is { } r ? FriendlyName(r.Ip, r.Name) + "'s" : null;
        var list = new List<FriendInfo>();
        foreach (var p in _peers)
        {
            JsonNode? pres = null;
            if (p.Ip is not null) lock (_presence) _presence.TryGetValue(p.Ip, out pres);
            var isHost = Handoff.RemoteHost?.Ip == p.Ip && p.Ip is not null;
            var mcName = (string?)pres?["mcName"];
            var parsed = PackSharing.ParsePresence(pres, p.Ip);
            var playing = parsed?.Playing;
            // Older MCserver doesn't say what it's playing: being on the server we see counts.
            if (playing is null && mcName is not null && HostPlayers.Contains(mcName, StringComparer.OrdinalIgnoreCase))
            {
                var hs = Handoff.LocalHost?.PackSlug ?? Handoff.RemoteHost?.PackSlug;
                if (hs is not null) playing = new PlayingInfo(hs, Handoff.LocalHost is not null ? Tailscale.Ip : Handoff.RemoteHost?.Ip);
            }
            string activity; ActivityKind kind;
            if (!p.Online) { activity = "Offline"; kind = ActivityKind.Offline; }
            else if (pres is null) { activity = "Online · MCserver isn't open"; kind = ActivityKind.NoApp; }
            else if (pres["hosting"] is JsonObject h)
            {
                var count = h["players"]?.AsArray().Count ?? 0;
                activity = $"Hosting {(string?)h["packTitle"] ?? (string?)h["packSlug"]}" + (count > 0 ? $" · {count} playing" : "");
                kind = ActivityKind.Hosting;
            }
            else if (mcName is not null && HostPlayers.Contains(mcName, StringComparer.OrdinalIgnoreCase) && hostName is not null)
            {
                activity = $"Playing {HostPackTitle} on {hostName} server"; kind = ActivityKind.Playing;
            }
            else if (playing is not null)
            {
                var host = playing.HostIp is { } hip && hip == Tailscale.Ip ? "your" : playing.HostIp is { } hip2 ? FriendlyName(hip2, hip2) + "'s" : null;
                activity = $"Playing {PackTitle(playing.PackSlug)}" + (host is not null ? $" on {host} server" : "");
                kind = ActivityKind.Playing;
            }
            else if ((string?)pres["game"] is { } g) { activity = g; kind = ActivityKind.InGame; }
            else if ((bool?)pres["legacy"] == true) { activity = "Online · older MCserver"; kind = ActivityKind.Online; }
            else { activity = "Online"; kind = ActivityKind.Online; }
            list.Add(new FriendInfo(p.Name, p.Ip, p.Online, pres is not null, mcName, activity, kind, isHost, p.Os,
                p.Online ? playing?.PackSlug : null, p.Online ? playing?.HostIp : null));
        }
        Friends = list
            .OrderByDescending(f => f.Kind)
            .ThenBy(f => f.McName ?? f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The last PRESENCE answer from a peer, or null.</summary>
    public JsonNode? PresenceOf(string ip)
    {
        lock (_presence) return _presence.TryGetValue(ip, out var p) ? p : null;
    }

    string FriendlyName(string ip, string fallback)
    {
        JsonNode? pres;
        lock (_presence) _presence.TryGetValue(ip, out pres);
        return (string?)pres?["mcName"] ?? _peers.FirstOrDefault(p => p.Ip == ip)?.Name ?? fallback;
    }

    static string? PackTitle(string? slug) =>
        slug is null ? null : Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug)?.Title ?? slug;

    /// <summary>A pack's name as best known: ours, or what the friend at <paramref name="ip"/> calls it.</summary>
    public string PackTitleFrom(string slug, string? ip)
    {
        if (Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug)?.Title is { } mine) return mine;
        var pres = ip is null ? null : PresenceOf(ip);
        try
        {
            if ((string?)pres?["hosting"]?["packSlug"] == slug && (string?)pres?["hosting"]?["packTitle"] is { Length: > 0 } ht) return Clip(ht);
            if (pres?["packs"] is JsonArray arr && arr.OfType<JsonObject>().FirstOrDefault(n => (string?)n["slug"] == slug) is { } po
                && (string?)po["title"] is { Length: > 0 } pt) return Clip(pt);
        }
        catch { }
        return slug;
        static string Clip(string s) => s.Length > 64 ? s[..64] : s;
    }

    /// <summary>
    /// One Steam-style line for a friend (or me): "Playing in &lt;pack&gt;" while on a pack, "In Minecraft",
    /// "In MCserver" with the app open, else "Offline" (MCserver closed counts as offline).
    /// </summary>
    public static string PresenceLine(bool appOpen, string? playingTitle, bool inGame) =>
        !appOpen ? "Offline" : playingTitle is not null ? $"Playing in {playingTitle}" : inGame ? "In Minecraft" : "In MCserver";

    void RebuildPackOffers()
    {
        var mine = Packs.ListInstalled().Where(p => p.Ready).ToDictionary(p => p.Slug, p => p.Meta!);
        var best = new Dictionary<string, PackOffer>();
        List<(string ip, JsonNode? pres)> snapshot;
        lock (_presence) snapshot = _presence.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var (ip, pres) in snapshot)
        {
            if (pres?["packs"] is not JsonArray arr) continue;
            var from = (string?)pres["mcName"] ?? _peers.FirstOrDefault(p => p.Ip == ip)?.Name ?? ip;
            foreach (var n in arr)
            {
                var slug = (string?)n?["slug"];
                if (!SafePath.IsSafeSlug(slug)) continue;
                var rev = DateTimeOffset.TryParse((string?)n!["installedAt"], out var d) ? d : DateTimeOffset.MinValue;
                var have = mine.TryGetValue(slug!, out var m);
                if (have && rev <= m!.Revision) continue;
                if (best.TryGetValue(slug!, out var cur) && cur.Revision >= rev) continue;
                best[slug!] = new PackOffer(slug!, (string?)n["title"] ?? slug!, (string?)n["mcVersion"], (string?)n["loader"], ip, from, have, rev);
            }
        }
        PackOffers = best.Values.OrderBy(o => o.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>When a friend has a newer copy of a pack we have, pull it (unless we're running it).</summary>
    async Task AutoUpdatePacksAsync()
    {
        if (!Settings.AutoUpdatePacks || _fetching is not null) return;
        var offer = PackOffers.FirstOrDefault(o => o.IsUpdate && Server.CurrentSlug != o.Slug);
        if (offer is null) return;
        var (ok, reason) = await GetPackAsync(offer);
        if (ok) Note("Pack updated", $"{offer.Title} was updated from {offer.FromName}'s copy.", "good");
        else Note("Couldn't update " + offer.Title, reason ?? "", "bad");
    }

    public async Task<(bool ok, string? reason)> GetPackAsync(PackOffer offer)
    {
        if (_fetching is not null) return (false, "Another pack is already downloading.");
        _fetching = offer.Slug;
        try
        {
            await PackSync.FetchAsync(offer.FromIp, offer.Slug, offer.FromName);
            RebuildPackOffers();
            PacksChanged?.Invoke();
            _ = ResyncLinkedAsync(offer.Slug);
            return (true, null);
        }
        catch (Exception e) { return (false, e.Message); }
        finally { _fetching = null; }
    }

    public bool IsFetching(string slug) => _fetching == slug;

    /// <summary>After a pack changes, refresh the mods in every launcher instance that MCserver set up with it.</summary>
    public async Task<int> ResyncLinkedAsync(string slug)
    {
        if (!Settings.AutoUpdatePacks) return 0;
        var pack = Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug && p.Ready);
        if (pack?.Meta is null) return 0;
        int n = 0;
        try
        {
            var linked = await Task.Run(() => Launchers.LinkedTo(slug).ToList());
            foreach (var inst in linked)
            {
                if (inst.Linked?.installedAt == pack.Meta.InstalledAt) continue;
                try { await Task.Run(() => Launchers.InstallPackAsync(pack, inst.GameDir)); n++; }
                catch (Exception e) { Note("Couldn't update your game's mods", $"{Launchers.DisplayName(inst.Launcher)} · {inst.Name}: {e.Message} Close Minecraft and use Put the mods in on the Launchers tab.", "bad"); }
            }
        }
        catch { }
        if (n > 0) Note("Your game is updated too", $"{pack.Title}'s mods were refreshed in {n} launcher {(n == 1 ? "instance" : "instances")}.", "good");
        return n;
    }

    /// <summary>The pack I'm on right now: the one I host, or the one on the friend's server I'm a player on.</summary>
    public PlayingInfo? MyPlaying
    {
        get
        {
            if (Handoff.LocalHost is { } lh) return new PlayingInfo(lh.PackSlug, Tailscale.Ip);
            var me = Settings.MinecraftName;
            if (Handoff.RemoteHost is { PackSlug: { } rs } rh && me is not null && HostPlayers.Contains(me, StringComparer.OrdinalIgnoreCase))
                return new PlayingInfo(rs, rh.Ip);
            return null;
        }
    }

    /// <summary>Who a pack is shared with, and saving a change (friends see it at their next poll).</summary>
    public PackShare ShareOf(string slug) => PackSharing.Of(Settings, slug);

    public void SetShare(string slug, bool everyone, IEnumerable<ShareTarget> with)
    {
        PackSharing.Set(Settings, slug, everyone, with);
        Settings.Save();
        PacksChanged?.Invoke();
    }

    /// <summary>Our PRESENCE answer for the PC at <paramref name="askerIp"/>: packs not shared with it are left out.</summary>
    internal JsonObject BuildPresence(string? askerIp)
    {
        bool Shared(string slug) => PackSharing.Allows(Settings, slug, askerIp, _peers);
        var o = new JsonObject
        {
            ["app"] = "MCserver",
            ["version"] = AppInfo.Version,
            ["mcName"] = Settings.MinecraftName,
            ["game"] = GameTitle is null ? null : MinecraftClient.DescribeGame(GameTitle),
            // So friends can pass the host to the strongest PC when the host leaves.
            ["pc"] = new JsonObject
            {
                ["ramGb"] = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0, 1),
                ["cores"] = Environment.ProcessorCount,
            },
            ["packs"] = new JsonArray(Packs.ListInstalled().Where(p => p.Ready && Shared(p.Slug)).Select(p => (JsonNode)new JsonObject
            {
                ["slug"] = p.Slug, ["title"] = p.Title, ["installedAt"] = p.Meta!.InstalledAt,
                ["mcVersion"] = p.Meta.McVersion, ["loader"] = p.Meta.Loader, ["version"] = p.Meta.VersionNumber,
            }).ToArray()),
        };
        // 0.9.10: the skin I made in the editor, {hash, slim}; friends fetch the PNG with SKIN when the hash changes.
        if (Skins.PresenceField() is { } skin) o["skin"] = skin;
        // What I'm playing, for friends allowed to see that pack (older apps ignore it).
        if (MyPlaying is { } mp && Shared(mp.PackSlug))
            o["playing"] = new JsonObject { ["packSlug"] = mp.PackSlug, ["hostIp"] = mp.HostIp };
        if (Handoff.LocalHost is { } lh)
        {
            // WHO_IS_HOST still names the pack (one host at a time needs it), but a private pack's title stays private.
            var shared = Shared(lh.PackSlug);
            o["hosting"] = new JsonObject
            {
                ["packSlug"] = lh.PackSlug,
                ["packTitle"] = shared ? Server.CurrentTitle ?? PackTitle(lh.PackSlug) : "a private pack",
                ["ready"] = Server.Ready,
                ["players"] = new JsonArray(Server.Players.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            };
            if (shared)
            {
                // 0.9.8: the live map's port and whether it's up, and the waypoints' change counter.
                if (Map is { } m) o["hosting"]!["map"] = new JsonObject { ["port"] = m.Port, ["ready"] = m.Ready };
                o["hosting"]!["waypointsRev"] = HostWaypointsRev;
            }
        }
        return o;
    }

    // ------------------------------------------------------------------ host flows

    async Task<(bool, JsonObject)> OnIncomingHandoffAsync(JsonObject msg)
    {
        var slug = (string?)msg["packSlug"] ?? "";
        var remoteIp = (string?)msg["remoteIp"] ?? "";
        if (Handoff.LocalHost is not null || Server.Running)
            return (false, new JsonObject { ["reason"] = "I am already hosting" });
        if (!Packs.ListInstalled().Any(p => p.Slug == slug && p.Ready))
            return (false, new JsonObject { ["reason"] = $"pack \"{slug}\" not installed on receiver" });
        Note("Incoming handoff", $"{(string?)msg["fromName"] ?? remoteIp} is passing you the host for {PackTitle(slug)}.");
        WorldSync.ExpectWorld(remoteIp, slug);
        await Task.CompletedTask;
        return (true, new JsonObject { ["worldSyncPort"] = WorldSync.Port });
    }

    async Task OnWorldReceivedAsync(string slug)
    {
        if (Server.Running)
        {
            Note("Not starting", "A world arrived while a server was already running.", "bad");
            return;
        }
        // Claim before the async start: HANDOFF_DONE can arrive before StartAsync returns.
        Handoff.SetLocalHost(slug);
        try
        {
            await Server.StartAsync(slug, Settings.MemoryMb);
            Handoff.RaiseHostChanged();
            Note("You're the host now", $"{PackTitle(slug)} is starting on your PC.", "good");
        }
        catch (Exception e)
        {
            Handoff.ReleaseLocal();
            Note("Couldn't start the server", e.Message, "bad");
        }
        NetworkChanged?.Invoke();
    }

    public async Task<(bool ok, string? reason)> ClaimHostAsync(string slug)
    {
        if (!Packs.ListInstalled().Any(p => p.Slug == slug && p.Ready)) return (false, "That pack isn't fully installed.");
        var (ok, reason) = await Handoff.ClaimHostAsync(slug);
        if (!ok) return (false, reason);
        try
        {
            await Server.StartAsync(slug, Settings.MemoryMb);
            Settings.LastPack = slug; Settings.Save();
            RebuildFriends(); NetworkChanged?.Invoke();
            return (true, null);
        }
        catch (Exception e)
        {
            Handoff.ReleaseLocal();
            return (false, "The server failed to start: " + e.Message);
        }
    }

    public async Task StopHostingAsync()
    {
        await Server.StopAsync();
        Handoff.ReleaseLocal();
        RebuildFriends(); NetworkChanged?.Invoke();
    }

    /// <summary>Ask a friend to take over, stop our server, send the world, finish.</summary>
    public async Task<(bool ok, string? reason)> HandOffToAsync(FriendInfo friend)
    {
        if (Handoff.LocalHost is not { } lh) return (false, "You're not hosting.");
        if (friend.Ip is null) return (false, "That friend has no Tailscale address.");
        var label = friend.McName ?? friend.Name;

        HandoffPhase?.Invoke($"Asking {label} to take over…");
        var ack = await Handoff.RequestHandoffAsync(friend.Ip, lh.PackSlug, Tailscale.Hostname ?? Settings.MinecraftName ?? "a friend", Tailscale.Ip ?? "");
        if ((bool?)ack?["accepted"] != true)
            return (false, (string?)ack?["reason"] ?? $"{label} didn't answer. Is MCserver open on their PC?");

        HandoffPhase?.Invoke("Saving and stopping your server…");
        await Server.StopAsync();

        HandoffPhase?.Invoke($"Sending the world to {label}…");
        try
        {
            await WorldSync.SendToAsync(friend.Ip, lh.PackSlug);
        }
        catch (Exception e)
        {
            var reason = "The world transfer failed: " + e.Message;
            try
            {
                await Server.StartAsync(lh.PackSlug, Settings.MemoryMb);
                return (false, reason + " You're still hosting; your server was restarted.");
            }
            catch (Exception e2)
            {
                Handoff.ReleaseLocal();
                return (false, reason + $" And your server couldn't restart ({e2.Message}). Nobody is hosting now.");
            }
        }

        HandoffPhase?.Invoke("Finishing up…");
        await Handoff.SendHandoffDoneAsync(friend.Ip, friend.Ip, lh.PackSlug);
        Handoff.MarkRemoteHost(friend.Ip, friend.Name, lh.PackSlug);
        RebuildFriends(); NetworkChanged?.Invoke();
        return (true, null);
    }

    // ------------------------------------------------------------------ updates

    const string ReleasesApi = "https://api.github.com/repos/everydaymighty/MCS/releases/latest";

    public static bool IsNewer(string a, string b)
    {
        int[] P(string s) => s.TrimStart('v').Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).Concat(new[] { 0, 0, 0 }).Take(3).ToArray();
        var (pa, pb) = (P(a), P(b));
        for (int i = 0; i < 3; i++) if (pa[i] != pb[i]) return pa[i] > pb[i];
        return false;
    }

    public async Task<(bool newer, string message, string? url)> CheckForUpdateAsync()
    {
        try
        {
            var rel = await Http.GetJsonAsync(ReleasesApi);
            var tag = (string?)rel["tag_name"] ?? "";
            if (!IsNewer(tag, AppInfo.Version)) return (false, $"You're on the latest version ({AppInfo.Version}).", null);
            return (true, $"Version {tag} is out.", (string?)rel["html_url"]);
        }
        catch (HttpRequestException e) when (e.Message.Contains("404"))
        {
            return (false, "No releases published yet.", null);
        }
        catch (Exception e)
        {
            return (false, "Couldn't check for updates: " + e.Message, null);
        }
    }
}


