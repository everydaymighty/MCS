using System.IO;
using System.IO.Compression;
using MCserver.Core;

/// <summary>0.9.18 checks: reading jars, compatibility, bringing mods over, the hosting check.</summary>
static class TransferTests
{
    static void Jar(string path, string? fabric = null, string? toml = null, string? nested = null, bool neoToml = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var z = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        if (fabric is not null) using (var w = new StreamWriter(z.CreateEntry("fabric.mod.json").Open())) w.Write(fabric);
        if (toml is not null) using (var w = new StreamWriter(z.CreateEntry(neoToml ? "META-INF/neoforge.mods.toml" : "META-INF/mods.toml").Open())) w.Write(toml);
        if (nested is not null)
        {
            using var ms = new MemoryStream();
            using (var inner = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var w = new StreamWriter(inner.CreateEntry("fabric.mod.json").Open())) w.Write($"{{\"schemaVersion\":1,\"id\":\"{nested}\",\"version\":\"1\"}}");
            using var e = z.CreateEntry($"META-INF/jars/{nested}.jar").Open();
            ms.Position = 0; ms.CopyTo(e);
        }
    }

    const string NeoToml = """
modLoader="javafml"
loaderVersion="[4,)"
[[mods]]
modId="jei"
version="19.21.0"
displayName="Just Enough Items"
[[dependencies.jei]]
modId="neoforge"
type="required"
versionRange="[21.1,)"
[[dependencies.jei]]
modId="minecraft"
type="required"
versionRange="[1.21.1,1.21.2)"
[[dependencies.jei]]
modId="architectury"
type="required"
versionRange="*"
side="BOTH"
[[dependencies.jei]]
modId="jade"
type="optional"
""";

    public static async Task RunAsync(Action<string, bool> check, string tmp)
    {
        // ---------------------------------------------------------------- reading
        var t = ModTransfer.ParseToml(NeoToml);
        check("transfer: toml ids, name, version", t.ids.SequenceEqual(new[] { "jei" }) && t.name == "Just Enough Items" && t.version == "19.21.0");
        check("transfer: toml Minecraft range", t.mc == "[1.21.1,1.21.2)");
        check("transfer: toml needs only required, not the loader", t.needs.Contains("architectury") && !t.needs.Contains("jade") && !t.needs.Contains("minecraft"));
        check("transfer: old Forge 'mandatory' style", ModTransfer.ParseToml("[[mods]]\nmodId=\"x\"\n[[dependencies.x]]\nmodId=\"geckolib\"\nmandatory=true\nside=\"BOTH\"\n[[dependencies.x]]\nmodId=\"jei\"\nmandatory=false\n").needs.SequenceEqual(new[] { "geckolib" }));

        check("transfer: Minecraft ranges", ModTransfer.McFits("[1.21.1,1.21.2)", "1.21.1") && !ModTransfer.McFits("[1.20.1,1.20.2)", "1.21.1")
            && ModTransfer.McFits(">=1.21 <1.21.2", "1.21.1") && !ModTransfer.McFits("~1.20.4", "1.21.1") && ModTransfer.McFits("1.21.1", "1.21.1")
            && !ModTransfer.McFits("1.20.1", "1.21.1") && ModTransfer.McFits("1.20.1 || 1.21.1", "1.21.1") && ModTransfer.McFits(null, "1.21.1") && ModTransfer.McFits("*", "1.21.1"));
        check("transfer: loaders", ModTransfer.LoaderFits(new[] { "fabric" }, new List<string> { "neoforge", "fabric" }, "1.21.1")
            && !ModTransfer.LoaderFits(new[] { "fabric" }, new List<string> { "neoforge" }, "1.21.1")
            && ModTransfer.LoaderFits(new[] { "forge" }, new List<string> { "neoforge" }, "1.20.1")
            && !ModTransfer.LoaderFits(new[] { "forge" }, new List<string> { "neoforge" }, "1.21.1"));

        var src = Path.Combine(tmp, "launcher-instance");
        Jar(Path.Combine(src, "mods", "jei.jar"), toml: NeoToml);
        Jar(Path.Combine(src, "mods", "architectury.jar"), toml: "[[mods]]\nmodId=\"architectury\"\n[[dependencies.architectury]]\nmodId=\"minecraft\"\ntype=\"required\"\nversionRange=\"[1.21,1.22)\"\n");
        Jar(Path.Combine(src, "mods", "oldmod.jar"), toml: "[[mods]]\nmodId=\"oldmod\"\n[[dependencies.oldmod]]\nmodId=\"minecraft\"\ntype=\"required\"\nversionRange=\"[1.20.1,1.20.2)\"\n");
        Jar(Path.Combine(src, "mods", "zoom.jar"), fabric: "{\"schemaVersion\":1,\"id\":\"zoomy\",\"name\":\"Zoomy\",\"environment\":\"client\",\"depends\":{\"minecraft\":\"~1.21\",\"fabric-api\":\"*\",\"bundledlib\":\"*\"}}", nested: "bundledlib");
        Jar(Path.Combine(src, "mods", "sodium.jar"), toml: "[[mods]]\nmodId=\"sodium\"\n");
        Directory.CreateDirectory(Path.Combine(src, "config"));
        File.WriteAllText(Path.Combine(src, "config", "jei-client.toml"), "x=1");
        File.WriteAllText(Path.Combine(src, "config", "other.toml"), "y=1");

        var zf = ModTransfer.ReadFacts(Path.Combine(src, "mods", "zoom.jar"));
        check("transfer: fabric jar facts", zf.Ids.SequenceEqual(new[] { "zoomy" }) && zf.Side == "client" && zf.McRange == "~1.21" && zf.Loaders.SequenceEqual(new[] { "fabric" }));
        check("transfer: bundled libraries count as there", zf.Bundled.Contains("bundledlib") && zf.Needs.Count == 0);

        // ---------------------------------------------------------------- checking against a pack
        var pd = Path.Combine(Paths.Packs, "transfer-pack");
        var meta = new PackMeta { Slug = "transfer-pack", Title = "Transfer Pack", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" };
        Directory.CreateDirectory(pd);
        Packs.WriteMeta(pd, meta);
        Jar(Path.Combine(pd, "mods", "sodium-neoforge.jar"), toml: "[[mods]]\nmodId=\"sodium\"\n");
        ModBrowser.WriteChanges(pd, new ModBrowser.Changes { LastChange = "before" });
        var pack = new InstalledPack("transfer-pack", pd, true, meta);
        var source = new ModSource("instance", "ATM10", "Prism · NeoForge 1.21.1", src, "1.21.1", "neoforge", "21.1.77");
        var mods = await ModTransfer.CheckAsync(source, pack);
        TransferMod M(string file) => mods.First(m => m.FileName == file);
        check("transfer: a fitting mod can come", M("jei.jar") is { Status: "ok", CanCopy: true } && M("architectury.jar").CanCopy);
        check("transfer: wrong Minecraft can't", M("oldmod.jar") is { Status: "wrong", CanCopy: false } && M("oldmod.jar").Note.Contains("1.21.1"));
        check("transfer: Fabric mod without Connector can't", M("zoom.jar") is { Status: "wrong", CanCopy: false } && M("zoom.jar").Note.Contains("Fabric"));
        check("transfer: already in the pack", M("sodium.jar") is { Status: "inpack", CanCopy: false });

        var r = await ModTransfer.CopyAsync(pack, source, new[] { M("jei.jar"), M("architectury.jar") }, true, "Tester");
        check("transfer: copied, nothing failed", r.Copied.Count == 2 && r.Failed.Count == 0 && File.Exists(Path.Combine(pd, "mods", "jei.jar")));
        check("transfer: its settings came, others didn't", File.Exists(Path.Combine(pd, "config", "jei-client.toml")) && !File.Exists(Path.Combine(pd, "config", "other.toml")));
        check("transfer: the change is noted", ModBrowser.ReadChanges(pd).LastChange?.Contains("from ATM10") == true);
        check("transfer: ready to host", (await ModTransfer.CheckHostingAsync(pack)).Count == 0);
        ModSnapshots.Rollback(pack, r.SnapshotId);
        check("transfer: Undo takes them back out", !File.Exists(Path.Combine(pd, "mods", "jei.jar")) && !File.Exists(Path.Combine(pd, "config", "jei-client.toml")) && File.Exists(Path.Combine(pd, "mods", "sodium-neoforge.jar")));

        // ---------------------------------------------------------------- hosting check
        File.Copy(Path.Combine(src, "mods", "jei.jar"), Path.Combine(pd, "mods", "jei.jar"));
        Jar(Path.Combine(pd, "mods", "zoom.jar"), fabric: "{\"schemaVersion\":1,\"id\":\"zoomy\",\"environment\":\"client\"}");
        var issues = await ModTransfer.CheckHostingAsync(pack);
        check("hosting: a missing needed mod", issues.Any(i => i.Kind == "missing" && i.NeedsId == "architectury"));
        check("hosting: a players-only mod on the server", issues.Any(i => i.Kind == "client" && i.File == "zoom.jar"));
        ModTransfer.MoveToPlayers(pack, new[] { "zoom.jar" });
        check("hosting: moved to players' PCs", !File.Exists(Path.Combine(pd, "mods", "zoom.jar")) && File.Exists(Path.Combine(pd, ModBrowser.ClientModsFolder, "zoom.jar"))
            && !(await ModTransfer.CheckHostingAsync(pack)).Any(i => i.Kind == "client"));
    }
}
