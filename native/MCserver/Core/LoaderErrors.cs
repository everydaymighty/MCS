using System.Text.RegularExpressions;

namespace MCserver.Core;

public enum ProblemKind
{
    /// <summary>The mod is for another Minecraft version.</summary>
    WrongMinecraft,
    /// <summary>The mod needs another version of a mod that's there.</summary>
    WrongDependency,
    /// <summary>The mod needs a mod that isn't there.</summary>
    MissingDependency,
    /// <summary>The mod needs another loader (or Java) version: a mod swap can't fix that by itself.</summary>
    WrongLoader,
    /// <summary>Two mods that can't run together.</summary>
    Incompatible,
    /// <summary>A jar for another loader or Minecraft version, named by file.</summary>
    WrongFile,
}

/// <summary>
/// One problem a loader reported. ModId/ModName is the mod that complains (or the file for WrongFile);
/// DepId/DepName what it needs, Range the version it wants (loader's own words), Present what's there.
/// </summary>
public record ModProblem(ProblemKind Kind, string ModId, string? ModName, string? ModVersion,
    string? DepId = null, string? DepName = null, string? Range = null, string? Present = null, string? File = null)
{
    public string Key => $"{Kind}|{ModId}|{DepId}|{Range}|{File}".ToLowerInvariant();
}

/// <summary>
/// 0.9.11: reads a server or game log (or crash report) for the loader's "this mod needs that version" errors.
/// Fabric/Quilt: "Mod 'Sodium' (sodium) 0.5.8 requires version 1.20.4 of 'Minecraft' (minecraft), but only the wrong version is present: 1.21.1!"
/// Forge/NeoForge: "Mod ID: 'sodium', Requested by: 'iris', Expected range: '[0.6,)', Actual version: '[MISSING]'",
/// "Mod Sodium requires neoforge 21.1.50 or above" (+ "Currently, neoforge is 21.1.10"), and jars for another loader or Minecraft.
/// </summary>
public static partial class LoaderErrors
{
    static readonly HashSet<string> MinecraftIds = new(StringComparer.OrdinalIgnoreCase) { "minecraft" };
    static readonly HashSet<string> LoaderIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fabricloader", "fabric-loader", "fabric_loader", "neoforge", "forge", "fml", "javafml", "java", "quilt_loader", "quilt-loader", "quiltloader",
    };

    // Fabric / Quilt "More details" lines.
    [GeneratedRegex(@"Mod '(?<name>[^']*)' \((?<id>[^)\s]+)\) (?<ver>\S+) (?<verb>requires|is incompatible with|breaks|conflicts with) (?<range>.+?) of (?:mod )?(?:'(?<dname>[^']*)' \((?<did>[^)\s]+)\)|(?<did2>[A-Za-z0-9_.\-]+)),?\s*(?:but only the wrong version is present: (?<present>.+?)!|which is missing!|but a matching version is present: (?<present2>.+?)!)", RegexOptions.IgnoreCase)]
    private static partial Regex FabricRx();

    // Forge / NeoForge 20.x "Missing or unsupported mandatory dependencies" lines.
    [GeneratedRegex(@"Mod ID: '(?<did>[^']+)', Requested by: '(?<id>[^']+)', Expected range: '(?<range>[^']*)', Actual version: '(?<present>[^']*)'", RegexOptions.IgnoreCase)]
    private static partial Regex ForgeRx();

    // NeoForge 21 (FML 4): "Mod Sodium requires neoforge 21.1.50 or above"
    [GeneratedRegex(@"(?:^|[\s:\]-])Mod (?<name>[^'\n]+?) (?<verb>requires|only supports|is incompatible with) (?<did>[A-Za-z0-9_.\-]+) (?<range>any version|\S+ or (?:above|newer|later)|\S+ or (?:below|older|earlier)|between \S+ and \S+|[\[(]\S*[\])]|\d\S*)\s*\.?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NeoRx();

    [GeneratedRegex(@"Currently,? (?<did>[A-Za-z0-9_.\-]+) (?:is not installed|is (?<present>\S+?))\.?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CurrentlyRx();

    // A jar for the wrong loader or Minecraft version, named by file.
    [GeneratedRegex(@"(?:mod )?file (?<file>[^\s'""]+?\.jar)'?\s.*?(?:is for a different Minecraft version|is (?:a|an) (?<other>Fabric|Forge|NeoForge|Quilt) mod and cannot be loaded|needs (?:language provider|Minecraft) \S+)", RegexOptions.IgnoreCase)]
    private static partial Regex FileRx();

    // Minecraft color codes in NeoForge's messages.
    [GeneratedRegex("§.")] private static partial Regex ColorRx();

    /// <summary>All problems in the text, once each, in the order they appear.</summary>
    public static List<ModProblem> Parse(string text) => Parse(text.Split('\n'));

    public static List<ModProblem> Parse(IEnumerable<string> lines)
    {
        var list = new List<ModProblem>();
        var seen = new HashSet<string>();
        void Add(ModProblem p) { if (seen.Add(p.Key)) list.Add(p); }

        var all = lines.Select(l => ColorRx().Replace(l.TrimEnd('\r'), "")).ToList();
        // With Sinytra Connector, NeoForge always logs "... is a Fabric mod and cannot be loaded" for the Fabric
        // mods Connector then loads itself: that's normal, not a problem.
        var connector = all.Any(l => l.Contains("org.sinytra.connector", StringComparison.OrdinalIgnoreCase));
        for (int i = 0; i < all.Count; i++)
        {
            var line = all[i];
            if (line.Length > 2000) continue;

            var f = FabricRx().Match(line);
            if (f.Success)
            {
                var did = f.Groups["did"].Success ? f.Groups["did"].Value : f.Groups["did2"].Value;
                var dname = f.Groups["dname"].Success ? f.Groups["dname"].Value : null;
                var verb = f.Groups["verb"].Value.ToLowerInvariant();
                var present = f.Groups["present"].Success ? f.Groups["present"].Value : f.Groups["present2"].Success ? f.Groups["present2"].Value : null;
                var missing = line.Contains("which is missing", StringComparison.OrdinalIgnoreCase);
                Add(Classify(verb == "requires" ? "requires" : "incompatible", f.Groups["id"].Value, f.Groups["name"].Value, f.Groups["ver"].Value,
                    did, dname, f.Groups["range"].Value, present, missing));
                continue;
            }

            var fg = ForgeRx().Match(line);
            if (fg.Success)
            {
                var present = fg.Groups["present"].Value;
                var missing = present.Contains("MISSING", StringComparison.OrdinalIgnoreCase) || present.Length == 0;
                Add(Classify("requires", fg.Groups["id"].Value, null, null, fg.Groups["did"].Value, null, fg.Groups["range"].Value, missing ? null : present, missing));
                continue;
            }

            var file = FileRx().Match(line);
            if (file.Success)
            {
                if (connector && file.Groups["other"].Value.Equals("Fabric", StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(file.Groups["file"].Value.Replace('\\', '/'));
                Add(new ModProblem(ProblemKind.WrongFile, name, null, null, File: name));
                continue;
            }

            var n = NeoRx().Match(line);
            if (n.Success && !line.Contains("Mod '", StringComparison.Ordinal))
            {
                var did = n.Groups["did"].Value;
                // The next lines may say what's there: "Currently, neoforge is 21.1.10" / "Currently, sodium is not installed".
                string? present = null; var missing = false;
                for (int j = i + 1; j < Math.Min(all.Count, i + 3); j++)
                {
                    var c = CurrentlyRx().Match(all[j]);
                    if (!c.Success || !c.Groups["did"].Value.Equals(did, StringComparison.OrdinalIgnoreCase)) continue;
                    if (c.Groups["present"].Success) present = c.Groups["present"].Value; else missing = true;
                    break;
                }
                var name = n.Groups["name"].Value.Trim().Trim('"', '\'');
                var verb = n.Groups["verb"].Value.ToLowerInvariant() == "is incompatible with" ? "incompatible" : "requires";
                var range = n.Groups["range"].Value;
                if (n.Groups["verb"].Value.Equals("only supports", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(range, @"^\d\S*$")) range = range + " or below";
                Add(Classify(verb, IdOf(name), name, null, did, null, range, present, missing));
            }
        }
        return list;
    }

    /// <summary>A display name to an id-looking key ("Fabric API" → "fabric-api").</summary>
    static string IdOf(string name)
    {
        var m = Regex.Match(name, @"\(([a-z0-9_.\-]+)\)\s*$");
        if (m.Success) return m.Groups[1].Value;
        return Regex.Replace(name.Trim().ToLowerInvariant(), @"[^a-z0-9_]+", "-").Trim('-');
    }

    static ModProblem Classify(string verb, string id, string? name, string? ver, string depId, string? depName, string? range, string? present, bool missing)
    {
        if (verb == "incompatible") return new ModProblem(ProblemKind.Incompatible, id, name, ver, depId, depName, range, present);
        if (MinecraftIds.Contains(depId)) return new ModProblem(ProblemKind.WrongMinecraft, id, name, ver, depId, depName ?? "Minecraft", range, present);
        if (LoaderIds.Contains(depId)) return new ModProblem(ProblemKind.WrongLoader, id, name, ver, depId, depName, range, present);
        return new ModProblem(missing ? ProblemKind.MissingDependency : ProblemKind.WrongDependency, id, name, ver, depId, depName, range, present);
    }

    /// <summary>A short fingerprint of a crash's problems, to tell "the same crash again" from a new one.</summary>
    public static string Signature(IEnumerable<ModProblem> problems) =>
        string.Join(";", problems.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));

    /// <summary>Text from the end of a log file (read while the game may still be writing it), at most maxBytes.</summary>
    public static string ReadTail(string path, int maxBytes = 2 * 1024 * 1024)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes) fs.Seek(-maxBytes, SeekOrigin.End);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }
}
