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
        Handoff.ExtraMessage = Link.HandlePeerMessage;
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
        NetworkChanged?.Invoke();
        _ = AutoUpdatePacksAsync();
    }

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
                try { await Task.Run(() => ClientPack.InstallIntoAsync(pack, inst.GameDir)); n++; }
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


