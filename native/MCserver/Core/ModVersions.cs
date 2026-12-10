using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>One downloadable file of a Modrinth version.</summary>
public record ModFileRef(string Url, string FileName, string? Sha1, string? Sha512, long Size);

/// <summary>A dependency of a Modrinth version. Type is required, optional, incompatible or embedded.</summary>
public record ModDep(string? ProjectId, string? VersionId, string Type);

/// <summary>One version of a mod on Modrinth.</summary>
public record ModVersionInfo(string Id, string ProjectId, string Number, string Name, string Type, DateTimeOffset Published,
    List<string> GameVersions, List<string> Loaders, ModFileRef? File, List<ModDep> Deps)
{
    /// <summary>The mod's own version without the Minecraft or loader parts ("mc1.21.1-0.6.13-fabric" → "0.6.13").</summary>
    public string Short => ModVersions.CoreVersion(Number, GameVersions);
}

/// <summary>
/// 0.9.11: Modrinth versions of a mod for a pack (its Minecraft version and loaders), newest first,
/// and the version ranges loaders print when a mod needs another version ("0.5.x", "[1.20.4,1.20.5)", "1.2.0 or later").
/// </summary>
public static partial class ModVersions
{
    const string Api = "https://api.modrinth.com/v2";

    static string JsonList(IEnumerable<string> items) => new JsonArray(items.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()).ToJsonString();

    public static string ListUrl(string projectId, string mcVersion, IEnumerable<string> loaders) =>
        $"{Api}/project/{Uri.EscapeDataString(projectId)}/version?game_versions={Uri.EscapeDataString(JsonList(new[] { mcVersion }))}&loaders={Uri.EscapeDataString(JsonList(loaders))}";

    public static ModVersionInfo Parse(JsonNode v)
    {
        var files = v["files"]?.AsArray().OfType<JsonNode>().ToList() ?? new();
        var f = files.FirstOrDefault(x => (bool?)x["primary"] == true) ?? files.FirstOrDefault(x => ((string?)x["filename"])?.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) == true) ?? files.FirstOrDefault();
        ModFileRef? file = f is null ? null : new ModFileRef((string?)f["url"] ?? "", (string?)f["filename"] ?? "", (string?)f["hashes"]?["sha1"], (string?)f["hashes"]?["sha512"], (long?)f["size"] ?? 0);
        return new ModVersionInfo(
            (string?)v["id"] ?? "", (string?)v["project_id"] ?? "", (string?)v["version_number"] ?? "", (string?)v["name"] ?? "",
            (string?)v["version_type"] ?? "release",
            DateTimeOffset.TryParse((string?)v["date_published"], out var d) ? d : DateTimeOffset.MinValue,
            v["game_versions"]?.AsArray().Select(x => (string?)x).OfType<string>().ToList() ?? new(),
            v["loaders"]?.AsArray().Select(x => (string?)x).OfType<string>().ToList() ?? new(),
            file,
            v["dependencies"]?.AsArray().OfType<JsonNode>().Select(x => new ModDep((string?)x["project_id"], (string?)x["version_id"], (string?)x["dependency_type"] ?? "optional")).ToList() ?? new());
    }

    /// <summary>Only versions for this Minecraft version and one of these loaders, with a file, newest first.
    /// On NeoForge with Connector, Fabric builds only count for mods that have no NeoForge build at all:
    /// a Fabric twin of a NeoForge mod (Sodium, YUNG's API) doesn't load there.</summary>
    public static List<ModVersionInfo> Fit(IEnumerable<ModVersionInfo> versions, string mcVersion, IList<string> loaders)
    {
        var fit = versions.Where(v => v.File is { Url.Length: > 0, FileName.Length: > 0 } && v.GameVersions.Contains(mcVersion) && v.Loaders.Any(loaders.Contains))
            .OrderByDescending(v => v.Published).ToList();
        if (loaders.Count > 1 && loaders[0] == "neoforge" && fit.Any(v => v.Loaders.Contains("neoforge")))
            fit = fit.Where(v => v.Loaders.Contains("neoforge")).ToList();
        return fit;
    }

    public static bool Fits(ModVersionInfo v, string mcVersion, IList<string> loaders) => Fit(new[] { v }, mcVersion, loaders).Count == 1;

    /// <summary>Modrinth's versions of a project that fit the pack, newest first.</summary>
    public static async Task<List<ModVersionInfo>> ListAsync(string projectId, string mcVersion, IList<string> loaders, CancellationToken ct = default)
    {
        var arr = (await Http.GetJsonAsync(ListUrl(projectId, mcVersion, loaders), ct)).AsArray();
        return Fit(arr.OfType<JsonNode>().Select(Parse), mcVersion, loaders);
    }

    public static async Task<ModVersionInfo> GetAsync(string versionId, CancellationToken ct = default) =>
        Parse(await Http.GetJsonAsync($"{Api}/version/{Uri.EscapeDataString(versionId)}", ct));

    /// <summary>Which Modrinth version a jar is, by its SHA-1. Null when Modrinth doesn't know the file.</summary>
    public static async Task<ModVersionInfo?> ByHashAsync(string sha1, CancellationToken ct = default)
    {
        using var res = await Http.Client.GetAsync($"{Api}/version_file/{Uri.EscapeDataString(sha1)}?algorithm=sha1", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Modrinth answered {(int)res.StatusCode}");
        return Parse(JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!);
    }

    /// <summary>Many jars at once (POST /version_files). Keys are the SHA-1s Modrinth knows.</summary>
    public static async Task<Dictionary<string, ModVersionInfo>> ByHashesAsync(IEnumerable<string> sha1s, CancellationToken ct = default)
    {
        var list = sha1s.Distinct().ToList();
        var result = new Dictionary<string, ModVersionInfo>();
        if (list.Count == 0) return result;
        var body = new JsonObject { ["hashes"] = new JsonArray(list.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()), ["algorithm"] = "sha1" };
        using var res = await Http.Client.PostAsync($"{Api}/version_files", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Modrinth answered {(int)res.StatusCode}");
        foreach (var (hash, v) in JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsObject())
            if (v is not null) result[hash] = Parse(v);
        return result;
    }

    /// <summary>The project's id, title and server side, by id or slug. Null when Modrinth has no such project.</summary>
    public static async Task<(string id, string title, string serverSide, string slug)?> ProjectAsync(string idOrSlug, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(idOrSlug, "^[A-Za-z0-9_.-]{1,64}$")) return null;
        using var res = await Http.Client.GetAsync($"{Api}/project/{Uri.EscapeDataString(idOrSlug)}", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Modrinth answered {(int)res.StatusCode}");
        var p = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        if ((string?)p["project_type"] is { } t && t != "mod") return null;
        return ((string)p["id"]!, (string?)p["title"] ?? idOrSlug, (string?)p["server_side"] ?? "required", (string?)p["slug"] ?? idOrSlug);
    }

    /// <summary>The newest version that's in the range (any when null), releases before betas and alphas.</summary>
    public static ModVersionInfo? Pick(IReadOnlyList<ModVersionInfo> newestFirst, VersionRange? range = null)
    {
        var ok = newestFirst.Where(v => range is null || range.Contains(v.Short)).ToList();
        return ok.FirstOrDefault(v => v.Type == "release") ?? ok.FirstOrDefault(v => v.Type == "beta") ?? ok.FirstOrDefault();
    }

    // ------------------------------------------------------------------ version text

    [GeneratedRegex(@"\d+(?:\.\d+)*(?:-(?:alpha|beta|rc|pre)(?:[.\-]?\d+)*)?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionToken();

    /// <summary>
    /// The mod's own version inside a Modrinth version number or a jar's version: the first version-looking
    /// part that isn't the Minecraft version ("mc1.21.1-0.6.13-fabric" → "0.6.13", "0.6.13+mc1.21.1" → "0.6.13").
    /// </summary>
    public static string CoreVersion(string number, IEnumerable<string>? gameVersions = null)
    {
        var mc = gameVersions?.ToHashSet() ?? new HashSet<string>();
        var plus = number.IndexOf('+');
        foreach (Match m in VersionToken().Matches(number))
        {
            var before = m.Index >= 2 ? number.Substring(m.Index - 2, 2) : "";
            if (before.Equals("mc", StringComparison.OrdinalIgnoreCase)) continue;
            if (mc.Contains(m.Value)) continue;
            if (plus >= 0 && m.Index > plus && m.Index != 0) continue;   // build metadata
            if (!m.Value.Contains('.') && number.Length > m.Value.Length) continue;   // "v2" in a longer name
            return m.Value;
        }
        return number;
    }

    /// <summary>Loose version order: numbers part by part, then a release is newer than its betas.</summary>
    public static int Compare(string a, string b)
    {
        static (List<long> nums, string pre) Split(string v)
        {
            v = v.Trim().TrimStart('v', 'V');
            var plus = v.IndexOf('+');
            if (plus >= 0) v = v[..plus];
            var dash = v.IndexOf('-');
            var main = dash >= 0 ? v[..dash] : v;
            var pre = dash >= 0 ? v[(dash + 1)..] : "";
            var nums = main.Split('.').Select(p => long.TryParse(new string(p.TakeWhile(char.IsAsciiDigit).ToArray()), out var n) ? n : 0).ToList();
            return (nums, pre);
        }
        var (an, ap) = Split(a);
        var (bn, bp) = Split(b);
        for (int i = 0; i < Math.Max(an.Count, bn.Count); i++)
        {
            var x = i < an.Count ? an[i] : 0;
            var y = i < bn.Count ? bn[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (ap.Length == 0 && bp.Length == 0) return 0;
        if (ap.Length == 0) return 1;
        if (bp.Length == 0) return -1;
        var at = Regex.Split(ap, @"[.\-]"); var bt = Regex.Split(bp, @"[.\-]");
        for (int i = 0; i < Math.Max(at.Length, bt.Length); i++)
        {
            var x = i < at.Length ? at[i] : ""; var y = i < bt.Length ? bt[i] : "";
            var c = long.TryParse(x, out var xn) && long.TryParse(y, out var yn) ? xn.CompareTo(yn) : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return 0;
    }
}

/// <summary>
/// A version range from a loader's error: Fabric's words ("version 0.5.x", "version 1.2.0 or later",
/// "any version between 0.5.0 (inclusive) and 0.6.0 (exclusive)", "&gt;=1.2") or a Maven range ("[1.20.4,1.20.5)").
/// </summary>
public record VersionRange(string Text, string? Min, bool MinInclusive, string? Max, bool MaxInclusive, string? Prefix = null, IReadOnlyList<string>? AnyOf = null)
{
    public bool Contains(string version)
    {
        var v = version.Trim();
        if (v.IndexOf('+') is var p and >= 0) v = v[..p];
        if (AnyOf is { Count: > 0 })
            return AnyOf.Any(x => x.EndsWith(".x") || x.EndsWith(".*") ? StartsWithPrefix(v, x[..^2]) : ModVersions.Compare(v, x) == 0);
        if (Prefix is not null) return StartsWithPrefix(v, Prefix);
        if (Min is not null) { var c = ModVersions.Compare(v, Min); if (c < 0 || (c == 0 && !MinInclusive)) return false; }
        if (Max is not null) { var c = ModVersions.Compare(v, Max); if (c > 0 || (c == 0 && !MaxInclusive)) return false; }
        return true;
    }

    static bool StartsWithPrefix(string v, string prefix) => v == prefix || v.StartsWith(prefix + ".") || v.StartsWith(prefix + "-");

    /// <summary>Null when the text means any version (or isn't understood).</summary>
    public static VersionRange? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = Regex.Replace(text.Trim(), @"\s+", " ").Trim('\'', '"', '.', ' ');
        var orig = t;
        if (t.Equals("any version", StringComparison.OrdinalIgnoreCase) || t is "*" or "[0,)" or "any") return null;
        if (t.StartsWith("any version ", StringComparison.OrdinalIgnoreCase)) t = t[12..];
        if (t.StartsWith("version ", StringComparison.OrdinalIgnoreCase)) t = t[8..];
        t = t.Trim();

        // Maven: [a,b) (a,] [a] …  (the first range when there are several)
        var mv = Regex.Match(t, @"^([\[(])\s*([^,\])]*)\s*(?:,\s*([^\])]*)\s*)?([\])])");
        if (mv.Success)
        {
            var lo = mv.Groups[2].Value.Trim(); var hi = mv.Groups[3].Success ? mv.Groups[3].Value.Trim() : null;
            if (hi is null) return lo.Length == 0 ? null : new VersionRange(orig, lo, true, lo, true);   // [a]
            return new VersionRange(orig, lo.Length == 0 ? null : lo, mv.Groups[1].Value == "[", hi.Length == 0 ? null : hi, mv.Groups[4].Value == "]");
        }
        var between = Regex.Match(t, @"^between (\S+) \((inclusive|exclusive)\) and (\S+) \((inclusive|exclusive)\)$", RegexOptions.IgnoreCase);
        if (between.Success)
            return new VersionRange(orig, between.Groups[1].Value, between.Groups[2].Value == "inclusive", between.Groups[3].Value, between.Groups[4].Value == "inclusive");
        var between2 = Regex.Match(t, @"^between (\S+) and (\S+)$", RegexOptions.IgnoreCase);
        if (between2.Success) return new VersionRange(orig, between2.Groups[1].Value, true, between2.Groups[2].Value, false);
        var word = Regex.Match(t, @"^(\S+) or (later|above|newer|higher)$", RegexOptions.IgnoreCase);
        if (word.Success) return new VersionRange(orig, word.Groups[1].Value, true, null, false);
        word = Regex.Match(t, @"^(\S+) or (earlier|below|older|lower)$", RegexOptions.IgnoreCase);
        if (word.Success) return new VersionRange(orig, null, false, word.Groups[1].Value, true);
        word = Regex.Match(t, @"^(?:before|older than) (\S+)$", RegexOptions.IgnoreCase);
        if (word.Success) return new VersionRange(orig, null, false, word.Groups[1].Value, false);
        word = Regex.Match(t, @"^(?:after|newer than) (\S+)$", RegexOptions.IgnoreCase);
        if (word.Success) return new VersionRange(orig, word.Groups[1].Value, false, null, false);

        // Operators, possibly two: ">=0.5.0 <0.6.0"
        var ops = Regex.Matches(t, @"(>=|<=|>|<|=|\^|~)\s*([0-9][^\s,]*)");
        if (ops.Count > 0 && Regex.Replace(t, @"(>=|<=|>|<|=|\^|~)\s*([0-9][^\s,]*)", "").Trim(' ', ',').Length == 0)
        {
            string? min = null, max = null; bool minIn = false, maxIn = false;
            foreach (Match o in ops)
            {
                var v = o.Groups[2].Value;
                switch (o.Groups[1].Value)
                {
                    case ">=": min = v; minIn = true; break;
                    case ">": min = v; minIn = false; break;
                    case "<=": max = v; maxIn = true; break;
                    case "<": max = v; maxIn = false; break;
                    case "=": min = max = v; minIn = maxIn = true; break;
                    case "^": case "~":
                        var parts = v.Split('.', '-', '+').Select(x => long.TryParse(x, out var n) ? n : 0).ToList();
                        while (parts.Count < 3) parts.Add(0);
                        min = v; minIn = true; maxIn = false;
                        max = o.Groups[1].Value == "~" || parts[0] == 0 ? $"{parts[0]}.{parts[1] + 1}.0" : $"{parts[0] + 1}.0.0";
                        break;
                }
            }
            return new VersionRange(orig, min, minIn, max, maxIn);
        }

        // "1.20.4 or 1.20.5", "0.5.x", or one exact version.
        var options = Regex.Split(t, @"\s*(?:,| or |\|\|)\s*").Where(x => x.Length > 0).ToList();
        if (options.All(o => Regex.IsMatch(o, @"^\d[\w.\-]*$")))
        {
            if (options.Count == 1 && (options[0].EndsWith(".x") || options[0].EndsWith(".*"))) return new VersionRange(orig, null, false, null, false, options[0][..^2]);
            return new VersionRange(orig, null, false, null, false, null, options);
        }
        return null;
    }
}
