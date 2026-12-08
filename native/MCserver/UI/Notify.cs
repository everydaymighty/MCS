using MCserver.Core;

namespace MCserver.UI;

public enum FriendEventKind { StartedPlaying, StartedHosting, JoinedMyServer }

/// <summary>Something a friend just did that's worth a Steam-style pop-up.</summary>
public record FriendEvent(FriendEventKind Kind, string FriendKey, string Name, string? PackSlug, string Title, string Body);

/// <summary>At most one pop-up per friend per kind of event in a window (2 minutes).</summary>
public class NotifyThrottle
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    readonly Dictionary<string, DateTimeOffset> _last = new();

    public bool Allow(string friendKey, FriendEventKind kind, DateTimeOffset now)
    {
        var key = friendKey.ToLowerInvariant() + "|" + kind;
        lock (_last)
        {
            if (_last.TryGetValue(key, out var t) && now - t < Window) return false;
            _last[key] = now;
            // Keep the table small.
            if (_last.Count > 500)
                foreach (var old in _last.Where(kv => now - kv.Value >= Window).Select(kv => kv.Key).ToList()) _last.Remove(old);
            return true;
        }
    }
}

/// <summary>
/// Compares friends between polls and says who started playing, started hosting, or joined
/// the server I'm on. The first look only learns the state, so opening MCserver doesn't pop
/// up everything that's already going on. Never about myself.
/// </summary>
public class FriendWatch
{
    record Seen(string? Playing, bool Hosting, bool OnMyServer);

    readonly Dictionary<string, Seen> _seen = new();
    readonly NotifyThrottle _throttle = new();
    bool _primed;

    /// <param name="friends">Friends as AppCore sees them now.</param>
    /// <param name="myName">My Minecraft name (friends with it are me on another PC).</param>
    /// <param name="selfIp">This PC's Tailscale address.</param>
    /// <param name="myServerPlayers">Players on the server I'm on (hosting or playing), or empty when I'm on none.</param>
    /// <param name="myServerTitle">That server's pack, for the text.</param>
    /// <param name="iHost">I'm the host of that server.</param>
    /// <param name="packTitle">Pack title for a slug.</param>
    public List<FriendEvent> Update(IEnumerable<FriendInfo> friends, string? myName, string? selfIp,
        IReadOnlyCollection<string> myServerPlayers, string? myServerTitle, bool iHost, Func<string, string> packTitle, DateTimeOffset now)
    {
        var events = new List<FriendEvent>();
        var present = new HashSet<string>();
        foreach (var f in friends)
        {
            var key = f.Ip ?? f.Name;
            if (f.Ip is not null && f.Ip == selfIp) continue;
            if (myName is { Length: > 0 } && string.Equals(f.McName, myName, StringComparison.OrdinalIgnoreCase)) continue;
            present.Add(key);
            var name = f.McName ?? f.Name;
            var hosting = f.Online && f.Kind == ActivityKind.Hosting;
            var onMine = f.Online && f.McName is not null && myServerPlayers.Contains(f.McName, StringComparer.OrdinalIgnoreCase);
            var now1 = new Seen(f.Online ? f.PlayingSlug : null, hosting, onMine);
            _seen.TryGetValue(key, out var was);
            _seen[key] = now1;
            if (!_primed) continue;
            was ??= new Seen(null, false, false);

            // One pop-up per friend per change, the most telling one: hosting, then joining me, then playing.
            FriendEvent? e = null;
            if (hosting && !was.Hosting)
            {
                var t = f.PlayingSlug is { } hs ? packTitle(hs) : "a server";
                e = new FriendEvent(FriendEventKind.StartedHosting, key, name, f.PlayingSlug, $"{name} started hosting {t}", "Click to join them.");
            }
            else if (onMine && !was.OnMyServer)
            {
                var where = iHost ? "your server" : myServerTitle ?? "your server";
                e = new FriendEvent(FriendEventKind.JoinedMyServer, key, name, f.PlayingSlug, $"{name} joined {where}", iHost ? "They're on your world now." : "You're on the same world.");
            }
            else if (now1.Playing is { } ps && ps != was.Playing && !hosting)
            {
                e = new FriendEvent(FriendEventKind.StartedPlaying, key, name, ps, $"{name} started playing {packTitle(ps)}", "Click to play with them.");
            }
            if (e is not null && _throttle.Allow(key, e.Kind, now)) events.Add(e);
        }
        // Someone who left and comes back later counts as new again.
        foreach (var gone in _seen.Keys.Where(k => !present.Contains(k)).ToList()) _seen.Remove(gone);
        _primed = true;
        return events;
    }
}

/// <summary>
/// Shows a friend pop-up: a snackbar when MCserver's window is up, else a Windows
/// notification from the tray icon. Clicking it opens MCserver on that pack.
/// </summary>
public sealed class Notifier : IDisposable
{
    readonly Func<bool> _windowShowing;
    readonly Action<string, string, string> _snack;
    readonly Action<string?> _open;
    readonly Action _quit;
    Tray? _own;

    public Notifier(Func<bool> windowShowing, Action<string, string, string> snack, Action<string?> open, Action quit)
    {
        _windowShowing = windowShowing;
        _snack = snack;
        _open = open;
        _quit = quit;
    }

    public void Show(FriendEvent e)
    {
        if (_windowShowing()) { _snack(e.Title, e.Body, "good"); return; }
        // FM mode has a tray icon already; otherwise make one just for notifications.
        var tray = Tray.Current ?? (_own ??= new Tray(() => _open(null), _quit, forNotifications: true));
        tray.ShowBalloon(e.Title, e.Body, () => _open(e.PackSlug));
    }

    public void Dispose() => _own?.Dispose();
}
