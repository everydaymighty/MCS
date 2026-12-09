using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MCserver.Core;

/// <summary>A box of the player model and where its six faces sit on the 64x64 skin texture.</summary>
public record SkinPart(string Name, bool Outer, int U, int V, int W, int H, int D, string Group)
{
    /// <summary>The six faces as (name, x, y, w, h) on the texture, in Minecraft's layout.</summary>
    public IEnumerable<(string face, int x, int y, int w, int h)> Faces()
    {
        yield return ("top", U + D, V, W, D);
        yield return ("bottom", U + D + W, V, W, D);
        yield return ("right side", U, V + D, D, H);
        yield return ("front", U + D, V + D, W, H);
        yield return ("left side", U + D + W, V + D, D, H);
        yield return ("back", U + 2 * D + W, V + D, W, H);
    }
}

/// <summary>
/// The skin texture's layout: which pixels belong to which body part, the mirror of a pixel
/// (other arm/leg, or the other half of the head/body), and texture coordinates to pixels.
/// </summary>
public static class SkinLayout
{
    public const int Size = 64;

    static readonly SkinPart[] Classic = Build(4);
    static readonly SkinPart[] Slim = Build(3);
    static readonly int[][] PartIndexClassic = IndexOf(Classic);
    static readonly int[][] PartIndexSlim = IndexOf(Slim);

    public static IReadOnlyList<SkinPart> Parts(bool slim) => slim ? Slim : Classic;

    static SkinPart[] Build(int aw) => new[]
    {
        new SkinPart("Head", false, 0, 0, 8, 8, 8, "Head"),
        new SkinPart("Body", false, 16, 16, 8, 12, 4, "Body"),
        new SkinPart("Right arm", false, 40, 16, aw, 12, 4, "Right arm"),
        new SkinPart("Left arm", false, 32, 48, aw, 12, 4, "Left arm"),
        new SkinPart("Right leg", false, 0, 16, 4, 12, 4, "Right leg"),
        new SkinPart("Left leg", false, 16, 48, 4, 12, 4, "Left leg"),
        new SkinPart("Hat", true, 32, 0, 8, 8, 8, "Head"),
        new SkinPart("Jacket", true, 16, 32, 8, 12, 4, "Body"),
        new SkinPart("Right sleeve", true, 40, 32, aw, 12, 4, "Right arm"),
        new SkinPart("Left sleeve", true, 48, 48, aw, 12, 4, "Left arm"),
        new SkinPart("Right pants", true, 0, 32, 4, 12, 4, "Right leg"),
        new SkinPart("Left pants", true, 0, 48, 4, 12, 4, "Left leg"),
    };

    /// <summary>For each pixel, the index of its part (or -1 for texture space the game never shows).</summary>
    static int[][] IndexOf(SkinPart[] parts)
    {
        var idx = new int[Size][];
        for (int y = 0; y < Size; y++) { idx[y] = new int[Size]; Array.Fill(idx[y], -1); }
        for (int p = 0; p < parts.Length; p++)
            foreach (var (_, x, y, w, h) in parts[p].Faces())
                for (int j = y; j < y + h; j++)
                    for (int i = x; i < x + w; i++) idx[j][i] = p;
        return idx;
    }

    static bool In(int x, int y) => x >= 0 && y >= 0 && x < Size && y < Size;

    public static SkinPart? PartAt(int x, int y, bool slim) =>
        In(x, y) && (slim ? PartIndexSlim : PartIndexClassic)[y][x] is var i and >= 0 ? Parts(slim)[i] : null;

    public static bool IsUsed(int x, int y, bool slim) => PartAt(x, y, slim) is not null;

    /// <summary>The face a pixel is on: its part, the face's name and rectangle. Null for unused pixels.</summary>
    public static (SkinPart part, string face, int x, int y, int w, int h)? FaceAt(int x, int y, bool slim)
    {
        if (PartAt(x, y, slim) is not { } p) return null;
        foreach (var (face, fx, fy, fw, fh) in p.Faces())
            if (x >= fx && x < fx + fw && y >= fy && y < fy + fh) return (p, face, fx, fy, fw, fh);
        return null;
    }

    /// <summary>
    /// The pixel that mirrors this one across the body's middle: the same spot on the other arm or leg,
    /// or the other half of the head, hat, body or jacket. Null for unused pixels and for the centre column.
    /// </summary>
    public static (int x, int y)? Mirror(int x, int y, bool slim)
    {
        if (FaceAt(x, y, slim) is not { } f) return null;
        var parts = Parts(slim);
        var twinName = f.part.Name switch
        {
            "Right arm" => "Left arm", "Left arm" => "Right arm",
            "Right leg" => "Left leg", "Left leg" => "Right leg",
            "Right sleeve" => "Left sleeve", "Left sleeve" => "Right sleeve",
            "Right pants" => "Left pants", "Left pants" => "Right pants",
            var same => same,
        };
        var twin = parts.First(p => p.Name == twinName);
        int lx = x - f.x, ly = y - f.y;
        // Mirroring in X swaps the two sides and reverses columns; front, back, top and bottom just reverse columns.
        var (face, col) = f.face switch
        {
            "right side" => ("left side", f.w - 1 - lx),
            "left side" => ("right side", f.w - 1 - lx),
            _ => (f.face, f.w - 1 - lx),
        };
        var tf = twin.Faces().First(t => t.face == face);
        var m = (tf.x + col, tf.y + ly);
        return m == (x, y) ? null : m;
    }

    /// <summary>A texture coordinate (0..1 across the 64x64 texture) to the pixel it falls in.</summary>
    public static (int x, int y) UvToPixel(double u, double v) =>
        (Math.Clamp((int)Math.Floor(u * Size), 0, Size - 1), Math.Clamp((int)Math.Floor(v * Size), 0, Size - 1));

    /// <summary>The barycentric mix of a triangle's three texture coordinates, then the pixel.</summary>
    public static (int x, int y) HitToPixel((double u, double v) a, (double u, double v) b, (double u, double v) c, double wa, double wb, double wc) =>
        UvToPixel(a.u * wa + b.u * wb + c.u * wc, a.v * wa + b.v * wb + c.v * wc);
}

/// <summary>Skin PNGs: checking, decoding to 64x64 BGRA pixels (old 64x32 skins converted like Minecraft does), encoding.</summary>
public static class SkinImage
{
    public const int MaxPngBytes = 64 * 1024;

    public static string Sha1(byte[] data) => Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    /// <summary>Decode a 64x64 or 64x32 PNG to 64x64 BGRA (unpremultiplied). Null when it isn't a skin.</summary>
    public static byte[]? Decode(byte[]? png) => Decode(png, out _);

    public static byte[]? Decode(byte[]? png, out bool legacy)
    {
        legacy = false;
        if (png is null || png.Length < 8 || png.Length > MaxPngBytes) return null;
        if (png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G') return null;
        try
        {
            var dec = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = dec.Frames[0];
            int w = frame.PixelWidth, h = frame.PixelHeight;
            if (w != 64 || (h != 64 && h != 32)) return null;
            var src = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var px = new byte[64 * 64 * 4];
            src.CopyPixels(new System.Windows.Int32Rect(0, 0, 64, h), px, 64 * 4, 0);
            if (h == 32) { legacy = true; ConvertLegacy(px); }
            return px;
        }
        catch { return null; }
    }

    /// <summary>Is this a skin PNG we accept from a friend or a file (size, format, 64x64 or 64x32)?</summary>
    public static bool IsValidPng(byte[]? png) => Decode(png) is not null;

    /// <summary>
    /// Turn an old 64x32 skin (top half of <paramref name="px"/>) into the 64x64 layout the way Minecraft
    /// does: the left arm and leg are mirror copies of the right ones, and an all-opaque hat is made clear.
    /// </summary>
    public static void ConvertLegacy(byte[] px)
    {
        Array.Clear(px, 64 * 32 * 4, 64 * 32 * 4);
        void Copy(int x, int y, int dx, int dy, int w, int h)
        {
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    int s = ((y + j) * 64 + x + i) * 4;
                    int t = ((y + dy + j) * 64 + x + dx + (w - 1 - i)) * 4;   // mirrored in x
                    Buffer.BlockCopy(px, s, px, t, 4);
                }
        }
        Copy(4, 16, 16, 32, 4, 4); Copy(8, 16, 16, 32, 4, 4);
        Copy(0, 20, 24, 32, 4, 12); Copy(4, 20, 16, 32, 4, 12); Copy(8, 20, 8, 32, 4, 12); Copy(12, 20, 16, 32, 4, 12);
        Copy(44, 16, -8, 32, 4, 4); Copy(48, 16, -8, 32, 4, 4);
        Copy(40, 20, 0, 32, 4, 12); Copy(44, 20, -8, 32, 4, 12); Copy(48, 20, -16, 32, 4, 12); Copy(52, 20, -8, 32, 4, 12);

        // The base layer has no see-through pixels.
        void Opaque(int x0, int y0, int x1, int y1)
        {
            for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) px[(y * 64 + x) * 4 + 3] = 255;
        }
        Opaque(0, 0, 32, 16); Opaque(0, 16, 64, 32); Opaque(16, 48, 48, 64);

        // Notch's hack: a hat with no clear pixel at all was never meant to show.
        for (int y = 0; y < 32; y++) for (int x = 32; x < 64; x++) if (px[(y * 64 + x) * 4 + 3] < 128) return;
        for (int y = 0; y < 32; y++) for (int x = 32; x < 64; x++) px[(y * 64 + x) * 4 + 3] = 0;
    }

    public static byte[] Encode(byte[] px)
    {
        var bmp = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, px, 64 * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>A flat 16x32 picture of the character from the front (both layers), for thumbnails.</summary>
    public static byte[] FrontView(byte[] px, bool slim)
    {
        var o = new byte[16 * 32 * 4];
        int aw = slim ? 3 : 4;
        void Blit(int sx, int sy, int w, int h, int dx, int dy)
        {
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    int s = ((sy + j) * 64 + sx + i) * 4, t = ((dy + j) * 16 + dx + i) * 4;
                    if (px[s + 3] < 16) continue;
                    o[t] = px[s]; o[t + 1] = px[s + 1]; o[t + 2] = px[s + 2]; o[t + 3] = 255;
                }
        }
        Blit(8, 8, 8, 8, 4, 0); Blit(40, 8, 8, 8, 4, 0);                    // head, hat
        Blit(20, 20, 8, 12, 4, 8); Blit(20, 36, 8, 12, 4, 8);               // body, jacket
        Blit(44, 20, aw, 12, 4 - aw, 8); Blit(44, 36, aw, 12, 4 - aw, 8);   // right arm (on the viewer's left)
        Blit(36, 52, aw, 12, 12, 8); Blit(52, 52, aw, 12, 12, 8);           // left arm
        Blit(4, 20, 4, 12, 4, 20); Blit(4, 36, 4, 12, 4, 20);               // right leg
        Blit(20, 52, 4, 12, 8, 20); Blit(4, 52, 4, 12, 8, 20);              // left leg
        return o;
    }
}

public record SavedSkin(string Id, string Name, bool Slim, DateTimeOffset Created);

/// <summary>
/// Skins made in the editor, in the data folder: skins/saved/&lt;id&gt;.png plus skins/saved/skins.json
/// (name, slim, created, and which one is in use). Mojang's cache keeps skins/&lt;name&gt;.png, so
/// these live in their own folder. Friends' skins are cached in skins/friends/&lt;sha1&gt;.png.
/// </summary>
public static partial class Skins
{
    [GeneratedRegex("^[a-f0-9]{40}$")] private static partial Regex HashRx();
    [GeneratedRegex("^[A-Za-z0-9_]{1,16}$")] private static partial Regex NameRx();
    [GeneratedRegex("^[a-z0-9]{8}$")] private static partial Regex IdRx();

    public static string SavedDir => Path.Combine(Paths.Skins, "saved");
    public static string FriendsDir => Path.Combine(Paths.Skins, "friends");
    static string IndexFile => Path.Combine(SavedDir, "skins.json");

    static readonly object Gate = new();
    static (string dir, byte[] png, bool slim, string hash)? _current;

    public static bool IsValidName(string? n) => n is not null && NameRx().IsMatch(n);
    public static bool IsValidHash(string? h) => h is not null && HashRx().IsMatch(h);

    /// <summary>Fires after a skin is saved, deleted or chosen (any thread).</summary>
    public static event Action? Changed;

    // ------------------------------------------------------------------ saved skins

    class Index
    {
        public string? Using { get; set; }
        public List<SavedSkin> Skins { get; set; } = new();
    }

    static Index Load()
    {
        try { if (File.Exists(IndexFile)) return JsonSerializer.Deserialize<Index>(File.ReadAllText(IndexFile), Http.JsonOpts) ?? new(); }
        catch { }
        return new();
    }

    static void Store(Index i)
    {
        Directory.CreateDirectory(SavedDir);
        var tmp = IndexFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(i, Http.JsonOpts));
        File.Move(tmp, IndexFile, true);
        _current = null;
    }

    static string PngOf(string id) => Path.Combine(SavedDir, id + ".png");

    public static List<SavedSkin> List()
    {
        lock (Gate) return Load().Skins.Where(s => IdRx().IsMatch(s.Id) && File.Exists(PngOf(s.Id))).OrderBy(s => s.Created).ToList();
    }

    public static string? UsingId { get { lock (Gate) return Load().Using; } }

    public static byte[]? ReadPng(string id)
    {
        if (!IdRx().IsMatch(id)) return null;
        try { return File.ReadAllBytes(PngOf(id)); } catch { return null; }
    }

    /// <summary>Save a skin (new when <paramref name="id"/> is null). Returns its id.</summary>
    public static string Save(string? id, string name, byte[] png, bool slim)
    {
        if (!SkinImage.IsValidPng(png)) throw new InvalidDataException("That isn't a 64x64 skin.");
        name = CleanName(name);
        lock (Gate)
        {
            var idx = Load();
            var existing = id is null ? null : idx.Skins.FirstOrDefault(s => s.Id == id);
            id = existing?.Id ?? NewId(idx);
            Directory.CreateDirectory(SavedDir);
            File.WriteAllBytes(PngOf(id), png);
            idx.Skins.RemoveAll(s => s.Id == id);
            idx.Skins.Add(new SavedSkin(id, name, slim, existing?.Created ?? DateTimeOffset.UtcNow));
            Store(idx);
        }
        Changed?.Invoke();
        return id;
    }

    public static void Rename(string id, string name)
    {
        lock (Gate)
        {
            var idx = Load();
            var i = idx.Skins.FindIndex(s => s.Id == id);
            if (i < 0) return;
            idx.Skins[i] = idx.Skins[i] with { Name = CleanName(name) };
            Store(idx);
        }
        Changed?.Invoke();
    }

    public static string? Duplicate(string id)
    {
        var s = List().FirstOrDefault(x => x.Id == id);
        if (s is null || ReadPng(id) is not { } png) return null;
        return Save(null, s.Name + " copy", png, s.Slim);
    }

    public static void Delete(string id)
    {
        lock (Gate)
        {
            var idx = Load();
            idx.Skins.RemoveAll(s => s.Id == id);
            if (idx.Using == id) idx.Using = null;
            Store(idx);
            try { if (IdRx().IsMatch(id)) File.Delete(PngOf(id)); } catch { }
        }
        Changed?.Invoke();
    }

    /// <summary>Wear a saved skin, or (null) go back to the Minecraft account's skin.</summary>
    public static void Use(string? id)
    {
        lock (Gate)
        {
            var idx = Load();
            idx.Using = id is not null && idx.Skins.Any(s => s.Id == id) ? id : null;
            Store(idx);
        }
        Changed?.Invoke();
    }

    /// <summary>The skin I'm wearing from the editor, or null for the account's (Mojang) skin.</summary>
    public static (byte[] png, bool slim, string hash)? Current()
    {
        lock (Gate)
        {
            if (_current is { } c && c.dir == Paths.Data) return (c.png, c.slim, c.hash);
            var idx = Load();
            var s = idx.Using is { } u ? idx.Skins.FirstOrDefault(x => x.Id == u) : null;
            if (s is null || ReadPng(s.Id) is not { } png) return null;
            _current = (Paths.Data, png, s.Slim, SkinImage.Sha1(png));
            return (png, s.Slim, _current.Value.hash);
        }
    }

    static string CleanName(string? n)
    {
        n = (n ?? "").Trim();
        if (n.Length == 0) n = "My skin";
        return n.Length > 40 ? n[..40] : n;
    }

    static string NewId(Index idx)
    {
        while (true)
        {
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            if (!idx.Skins.Any(s => s.Id == id)) return id;
        }
    }

    // ------------------------------------------------------------------ sharing with friends

    /// <summary>Coordination port friends are asked on (tests move it).</summary>
    public static int PeerPort { get; set; } = Handoff.CoordPort;

    /// <summary>What goes in my PRESENCE answer: {hash, slim}, or null when I wear my account skin.</summary>
    public static JsonObject? PresenceField() =>
        Current() is { } c ? new JsonObject { ["hash"] = c.hash, ["slim"] = c.slim } : null;

    /// <summary>
    /// SKIN {name} from a friend's MCserver: answer SKIN_RESP {ok, png (base64), slim, hash} with my custom skin.
    /// Only Tailscale or loopback peers, and only my own name. Returns null for other message types.
    /// </summary>
    public static JsonObject? HandlePeerMessage(JsonObject msg, string? myName)
    {
        if ((string?)msg["type"] != "SKIN") return null;
        static JsonObject No(string e) => new() { ["type"] = "SKIN_RESP", ["ok"] = false, ["error"] = e };
        if (!SafePath.IsTrustedPeer((string?)msg["remoteIp"])) return No("not allowed");
        string? name;
        try { name = (string?)msg["name"]; } catch { return No("bad name"); }
        if (name is not null && (myName is null || !string.Equals(name, myName, StringComparison.OrdinalIgnoreCase))) return No("not my name");
        if (Current() is not { } c) return No("no custom skin");
        return new JsonObject { ["type"] = "SKIN_RESP", ["ok"] = true, ["png"] = Convert.ToBase64String(c.png), ["slim"] = c.slim, ["hash"] = c.hash };
    }

    /// <summary>Check a SKIN_RESP: a real skin PNG, small enough, matching the hash the friend announced.</summary>
    public static byte[]? ValidateReply(JsonNode? reply, string expectHash)
    {
        try
        {
            if (reply is not JsonObject r || (string?)r["type"] != "SKIN_RESP" || (bool?)r["ok"] != true) return null;
            var b64 = (string?)r["png"];
            if (b64 is null || b64.Length > (SkinImage.MaxPngBytes + 2) / 3 * 4) return null;
            var png = Convert.FromBase64String(b64);
            if (!SkinImage.IsValidPng(png) || SkinImage.Sha1(png) != expectHash) return null;
            return png;
        }
        catch { return null; }
    }

    static readonly Dictionary<string, (string name, string hash, bool slim)> _friends = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, DateTimeOffset> _failed = new();
    static readonly HashSet<string> _fetching = new();

    /// <summary>Friends' custom skins I have cached: Minecraft name → (hash, slim).</summary>
    public static Dictionary<string, (string hash, bool slim)> FriendSkins()
    {
        lock (_friends) return _friends.Values.ToDictionary(v => v.name, v => (v.hash, v.slim), StringComparer.OrdinalIgnoreCase);
    }

    public static string FriendPng(string hash) => Path.Combine(FriendsDir, hash + ".png");

    /// <summary>
    /// After each presence round: note each friend's announced skin, and fetch the PNG from them
    /// when the hash is new to us (once per hash; a failed fetch waits a minute).
    /// </summary>
    public static async Task SyncFriendsAsync(IEnumerable<(string ip, JsonNode? presence)> friends)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jobs = new List<Task>();
        foreach (var (ip, pres) in friends)
        {
            string? name, hash; bool slim;
            try
            {
                name = (string?)pres?["mcName"];
                hash = (string?)pres?["skin"]?["hash"];
                slim = (bool?)pres?["skin"]?["slim"] ?? false;
            }
            catch { continue; }
            if (!IsValidName(name)) continue;
            seen.Add(name!);
            if (!IsValidHash(hash) || !SafePath.IsTrustedPeer(ip)) { lock (_friends) _friends.Remove(name!); continue; }
            if (File.Exists(FriendPng(hash!))) { lock (_friends) _friends[name!] = (name!, hash!, slim); continue; }
            lock (_friends)
            {
                if (_fetching.Contains(hash!) || (_failed.TryGetValue(hash!, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(1))) continue;
                _fetching.Add(hash!);
            }
            jobs.Add(FetchAsync(ip, name!, hash!, slim));
        }
        lock (_friends) foreach (var gone in _friends.Keys.Where(k => !seen.Contains(k)).ToList()) _friends.Remove(gone);
        await Task.WhenAll(jobs);
    }

    static async Task FetchAsync(string ip, string name, string hash, bool slim)
    {
        try
        {
            var reply = await Handoff.SendAsync(ip, new JsonObject { ["type"] = "SKIN", ["name"] = name }, 4000, PeerPort);
            if (ValidateReply(reply, hash) is { } png)
            {
                Directory.CreateDirectory(FriendsDir);
                var tmp = FriendPng(hash) + ".tmp";
                await File.WriteAllBytesAsync(tmp, png);
                File.Move(tmp, FriendPng(hash), true);
                lock (_friends) { _friends[name] = (name, hash, slim); _failed.Remove(hash); }
            }
            else lock (_friends) _failed[hash] = DateTimeOffset.UtcNow;
        }
        catch { lock (_friends) _failed[hash] = DateTimeOffset.UtcNow; }
        finally { lock (_friends) _fetching.Remove(hash); }
    }

    /// <summary>GET /v2/skins for the game mod: me (when I wear a custom skin) and every friend whose skin I have.</summary>
    public static JsonObject StatusJson(string? myName)
    {
        var o = new JsonObject();
        foreach (var (name, (hash, slim)) in FriendSkins()) o[name] = new JsonObject { ["hash"] = hash, ["slim"] = slim };
        if (IsValidName(myName) && Current() is { } c) o[myName!] = new JsonObject { ["hash"] = c.hash, ["slim"] = c.slim };
        return new JsonObject { ["ok"] = true, ["skins"] = o };
    }

    /// <summary>GET /v2/skins/&lt;name&gt;: the PNG, or null (404).</summary>
    public static byte[]? PngFor(string name, string? myName)
    {
        if (!IsValidName(name)) return null;
        if (myName is not null && string.Equals(name, myName, StringComparison.OrdinalIgnoreCase) && Current() is { } c) return c.png;
        string? hash;
        lock (_friends) hash = _friends.TryGetValue(name, out var f) ? f.hash : null;
        try { return hash is not null ? File.ReadAllBytes(FriendPng(hash)) : null; } catch { return null; }
    }

    internal static void ResetForTests() { lock (_friends) { _friends.Clear(); _failed.Clear(); _fetching.Clear(); } _current = null; }
}
