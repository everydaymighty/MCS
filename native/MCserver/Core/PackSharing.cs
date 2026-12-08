using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>A friend a pack is shared with: their Tailscale address and the name shown for them.</summary>
public class ShareTarget
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
}

/// <summary>Who may see and copy one pack. Everyone on my network (the default) or only the friends listed.</summary>
public class PackShare
{
    public bool Everyone { get; set; } = true;
    public List<ShareTarget> With { get; set; } = new();
}

/// <summary>What a friend's PRESENCE answer says, read the same way for every MCserver version.</summary>
public record PlayingInfo(string PackSlug, string? HostIp);
public record FriendPresence(string? McName, IReadOnlyList<string> Packs, PlayingInfo? Playing, string? HostingSlug, string? HostingTitle, bool Legacy);

/// <summary>
/// Per-pack sharing. A pack shared with chosen friends is only listed in the presence those
/// friends get, and PackSync only serves its files to them (checked by the asker's address).
/// </summary>
public static class PackSharing
{
    public static readonly PackShare EveryoneShare = new();

    public static PackShare Of(Settings s, string slug) =>
        s.PackShares.TryGetValue(slug, out var p) && p is not null ? p : EveryoneShare;

    public static bool IsPrivate(Settings s, string slug) => !Of(s, slug).Everyone;

    /// <summary>
    /// May the PC at <paramref name="ip"/> see and copy this pack? This PC itself always may.
    /// A stored friend also matches by Tailscale name when their address changed (a re-added PC).
    /// </summary>
    public static bool Allows(PackShare share, string? ip, IEnumerable<Peer>? peers = null)
    {
        if (share.Everyone) return true;
        var norm = SafePath.NormalizeIp(ip);
        if (norm.Length == 0) return false;
        if (System.Net.IPAddress.TryParse(norm, out var a) && System.Net.IPAddress.IsLoopback(a)) return true;
        foreach (var t in share.With)
        {
            if (string.Equals(SafePath.NormalizeIp(t.Ip), norm, StringComparison.OrdinalIgnoreCase)) return true;
            // Only Tailscale's own list (not hand-typed entries) can vouch for a name.
            if (peers is not null && t.Name.Length > 0 && peers.Any(p => !p.Manual && p.Ip == norm && string.Equals(p.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public static bool Allows(Settings s, string slug, string? ip, IEnumerable<Peer>? peers = null) => Allows(Of(s, slug), ip, peers);

    /// <summary>Set who a pack is shared with. Everyone drops the stored list.</summary>
    public static void Set(Settings s, string slug, bool everyone, IEnumerable<ShareTarget> with)
    {
        if (everyone) { s.PackShares.Remove(slug); return; }
        var list = with
            .Where(t => SafePath.IsTrustedPeer(t.Ip))
            .GroupBy(t => SafePath.NormalizeIp(t.Ip))
            .Select(g => new ShareTarget { Ip = g.Key, Name = g.First().Name.Trim() is { Length: > 0 } n ? n : g.Key })
            .ToList();
        s.PackShares[slug] = new PackShare { Everyone = false, With = list };
    }

    /// <summary>"everyone", or the names it's shared with.</summary>
    public static string Describe(PackShare share) =>
        share.Everyone ? "Everyone on your network"
        : share.With.Count == 0 ? "Only you"
        : "Only " + string.Join(", ", share.With.Select(w => w.Name));

    /// <summary>
    /// Read a PRESENCE answer. 0.9.4/0.9.5 send packs as objects and no "playing" (a host is then
    /// playing their own pack); newer ones may also send packs as plain slugs. Null or a
    /// {"legacy":true} marker (an MCserver that only answers WHO_IS_HOST) reads as legacy.
    /// </summary>
    public static FriendPresence? ParsePresence(JsonNode? pres, string? fromIp = null)
    {
        if (pres is not JsonObject o) return null;
        var legacy = Safe(() => (bool?)o["legacy"]) == true;
        var packs = new List<string>();
        if (o["packs"] is JsonArray arr)
            foreach (var n in arr)
            {
                var slug = n switch
                {
                    JsonValue v when v.TryGetValue<string>(out var s) => s,
                    JsonObject po => Safe(() => (string?)po["slug"]),
                    _ => null,
                };
                if (SafePath.IsSafeSlug(slug) && !packs.Contains(slug!)) packs.Add(slug!);
            }
        string? hostingSlug = null, hostingTitle = null;
        if (o["hosting"] is JsonObject h)
        {
            hostingSlug = Safe(() => (string?)h["packSlug"]);
            hostingTitle = Safe(() => (string?)h["packTitle"]);
            if (!SafePath.IsSafeSlug(hostingSlug)) hostingSlug = null;
        }
        PlayingInfo? playing = null;
        if (o["playing"] is JsonObject pl && Safe(() => (string?)pl["packSlug"]) is { } ps && SafePath.IsSafeSlug(ps))
        {
            var hostIp = Safe(() => (string?)pl["hostIp"]);
            playing = new PlayingInfo(ps, SafePath.IsTrustedPeer(hostIp) ? SafePath.NormalizeIp(hostIp) : null);
        }
        else if (hostingSlug is not null) playing = new PlayingInfo(hostingSlug, fromIp);
        var mc = Safe(() => (string?)o["mcName"]);
        return new FriendPresence(mc, packs, playing, hostingSlug, hostingTitle, legacy);
    }

    static T? Safe<T>(Func<T?> f) { try { return f(); } catch { return default; } }
}
