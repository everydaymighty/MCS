using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

public record Waypoint(string Id, string Name, int X, int Y, int Z, string Dimension, string Color, string? Author, long CreatedAt)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["name"] = Name, ["x"] = X, ["y"] = Y, ["z"] = Z,
        ["dimension"] = Dimension, ["color"] = Color, ["author"] = Author, ["createdAt"] = CreatedAt,
    };
}

/// <summary>
/// Waypoints shared by everyone on a world. They're kept inside the world folder
/// (world/mcserver-waypoints.json), so they travel with the world when the host is passed on,
/// and land in its backups. The host's copy is the real one: friends read and change it over
/// the coordination port (WAYPOINTS), see AppCore.
/// </summary>
public static partial class Waypoints
{
    public const string FileName = "mcserver-waypoints.json";
    public const int Max = 500;
    const int MaxCoord = 30_000_000;
    static readonly string[] Palette = { "#e74c3c", "#3498db", "#2ecc71", "#f1c40f", "#9b59b6", "#e67e22", "#1abc9c", "#ecf0f1" };
    static readonly object Gate = new();

    public static string FileFor(string packDir) => Path.Combine(packDir, "world", FileName);

    [GeneratedRegex(@"^[a-z0-9_.-]{1,64}:[a-z0-9_./-]{1,64}$")] private static partial Regex DimRx();
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")] private static partial Regex ColorRx();
    [GeneratedRegex(@"^[A-Za-z0-9_]{2,16}$")] private static partial Regex NameRx();

    /// <summary>A Minecraft name, or null.</summary>
    public static string? CleanAuthor(string? s) => s is not null && NameRx().IsMatch(s) ? s : null;

    public static (List<Waypoint> list, long rev) Load(string packDir)
    {
        lock (Gate) return Read(FileFor(packDir));
    }

    static (List<Waypoint>, long) Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return (new(), 0);
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return (new(), 0);
            return (FromJson(o["waypoints"]), Rev(o["rev"]));
        }
        catch { return (new(), 0); }
    }

    public static long Rev(JsonNode? n) => Num(n) is { } d && d >= 0 ? (long)d : 0;

    /// <summary>Waypoints from a file or a friend's answer, each checked again; bad ones are dropped.</summary>
    public static List<Waypoint> FromJson(JsonNode? node)
    {
        var list = new List<Waypoint>();
        if (node is not JsonArray arr) return list;
        foreach (var n in arr.OfType<JsonObject>().Take(Max))
        {
            var id = Str(n["id"]);
            if (id is null || id.Length is 0 or > 32 || !id.All(char.IsAsciiLetterOrDigit)) continue;
            var (w, _) = Parse(n, Str(n["author"]), Num(n["createdAt"]) is { } ca && ca >= 0 ? (long)ca : 0, id);
            if (w is not null) list.Add(w.Color.Length > 0 ? w : w with { Color = Palette[list.Count % Palette.Length] });
        }
        return list;
    }

    static void Write(string path, List<Waypoint> list, long rev)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var o = new JsonObject { ["rev"] = rev, ["waypoints"] = new JsonArray(list.Select(w => (JsonNode)w.ToJson()).ToArray()) };
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

    /// <summary>Check what someone sent: { name, x, y, z, dimension?, color? }. The waypoint, or why not.</summary>
    public static (Waypoint? w, string? error) Parse(JsonObject b, string? author, long createdAt = 0, string? id = null)
    {
        var name = Str(b["name"])?.Trim();
        if (string.IsNullOrEmpty(name)) return (null, "Give the waypoint a name.");
        if (name.Length > 32) return (null, "Keep the name to 32 letters.");
        if (name.Any(char.IsControl)) return (null, "That name has odd characters.");
        if (Num(b["x"]) is not { } x || Num(b["y"]) is not { } y || Num(b["z"]) is not { } z) return (null, "x, y and z are numbers.");
        if (Math.Abs(x) > MaxCoord || Math.Abs(z) > MaxCoord || y < -2048 || y > 4096) return (null, "Those coordinates are outside the world.");
        var dim = b["dimension"] is null ? "minecraft:overworld" : Str(b["dimension"])?.Trim().ToLowerInvariant();
        if (dim is null || !DimRx().IsMatch(dim)) return (null, "dimension is like minecraft:overworld, minecraft:the_nether or minecraft:the_end.");
        string? color = null;
        if (b["color"] is not null)
        {
            color = Str(b["color"])?.Trim().ToLowerInvariant();
            if (color is null || !ColorRx().IsMatch(color)) return (null, "color is #rrggbb.");
        }
        return (new Waypoint(id ?? Guid.NewGuid().ToString("N")[..12], name, (int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z),
            dim, color ?? "", CleanAuthor(author), createdAt), null);
    }

    /// <summary>Add a waypoint to a pack's world. A missing colour gets the next one of the palette.</summary>
    public static (Waypoint? w, long rev, string? error) Add(string packDir, JsonObject b, string? author)
    {
        var (w, error) = Parse(b, author, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (w is null) return (null, 0, error);
        lock (Gate)
        {
            var path = FileFor(packDir);
            var (list, rev) = Read(path);
            if (list.Count >= Max) return (null, rev, $"That's {Max} waypoints already. Remove some first.");
            if (w.Color.Length == 0) w = w with { Color = Palette[list.Count % Palette.Length] };
            list.Add(w);
            Write(path, list, ++rev);
            return (w, rev, null);
        }
    }

    /// <summary>Remove one by id. False when it isn't there.</summary>
    public static (bool removed, long rev) Remove(string packDir, string? id)
    {
        lock (Gate)
        {
            var path = FileFor(packDir);
            var (list, rev) = Read(path);
            if (id is null || list.RemoveAll(w => w.Id == id) == 0) return (false, rev);
            Write(path, list, ++rev);
            return (true, rev);
        }
    }

    public static JsonArray ToJson(IEnumerable<Waypoint> list) => new(list.Select(w => (JsonNode)w.ToJson()).ToArray());
}
