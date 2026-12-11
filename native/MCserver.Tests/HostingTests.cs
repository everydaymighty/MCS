using System.IO;
using MCserver.Core;

/// <summary>0.9.16 checks: safe mod updates, backups while hosting, TPS parsing, what's new.</summary>
static class HostingTests
{
    static ModVersionInfo V(string id, string number, string type, string date, string loader = "fabric", string project = "AANobbMI", List<ModDep>? deps = null) =>
        new(id, project, number, number, type, DateTimeOffset.Parse(date), new() { "1.21.1" }, new() { loader },
            new ModFileRef($"https://cdn.modrinth.com/data/{project}/versions/{id}/{id}.jar", $"{project}-{number}.jar", "0", null, 1), deps ?? new());

    static ModFix.Installed I(string title, ModVersionInfo v) =>
        new() { Entry = new ModEntry("mods/" + title + ".jar", title + ".jar", null, false, false) { Title = title, ProjectId = v.ProjectId }, Version = v };

    public static void Run(Action<string, bool> check, string tmp)
    {
        // ---------------------------------------------------------------- mod updates
        var cur = V("a1", "0.6.0", "release", "2026-01-01");
        check("updates: newer release is an upgrade", ModUpdates.IsUpgrade(cur, V("a2", "0.6.1", "release", "2026-02-01")));
        check("updates: a release never moves to a beta", !ModUpdates.IsUpgrade(cur, V("a3", "0.7.0-beta.1", "beta", "2026-03-01")));
        check("updates: a beta may move to a release", ModUpdates.IsUpgrade(V("b1", "0.7.0-beta.1", "beta", "2026-01-01"), V("b2", "0.7.0", "release", "2026-02-01")));
        check("updates: never a lower version number", !ModUpdates.IsUpgrade(cur, V("a4", "0.5.9", "release", "2026-04-01")));
        check("updates: never an older upload", !ModUpdates.IsUpgrade(cur, V("a5", "0.6.2", "release", "2025-12-01")));
        check("updates: same version isn't an upgrade", !ModUpdates.IsUpgrade(cur, cur));
        check("updates: a Fabric build on Connector stays Fabric",
            ModUpdates.LoadersFor(V("c1", "1.0", "release", "2026-01-01", "fabric"), new List<string> { "neoforge", "fabric" }).SequenceEqual(new[] { "fabric" }));
        check("updates: a NeoForge build stays NeoForge",
            ModUpdates.LoadersFor(V("c2", "1.0", "release", "2026-01-01", "neoforge"), new List<string> { "neoforge", "fabric" }).SequenceEqual(new[] { "neoforge" }));

        var sodium = V("s1", "0.6.0", "release", "2026-01-01", project: "sodium");
        var sodiumNew = V("s2", "0.7.0", "release", "2026-02-01", project: "sodium");
        var upd = new ModUpdate("Sodium.jar", "Sodium", "sodium", "0.6.0", "0.7.0", sodiumNew, new(), null);
        var iris = V("i1", "1.8", "release", "2026-01-01", project: "iris", deps: new() { new ModDep("sodium", "s1", "required") });
        check("updates: held back when another mod needs the exact version",
            ModUpdates.WhyHeldBack(upd, sodium, new[] { I("Sodium", sodium), I("Iris", iris) }) is { } why && why.Contains("Iris"));
        var irisLoose = V("i2", "1.8", "release", "2026-01-01", project: "iris", deps: new() { new ModDep("sodium", null, "required") });
        check("updates: fine when the other mod takes any version", ModUpdates.WhyHeldBack(upd, sodium, new[] { I("Sodium", sodium), I("Iris", irisLoose) }) is null);
        var clash = upd with { Target = V("s3", "0.7.0", "release", "2026-02-01", project: "sodium", deps: new() { new ModDep("optifine", null, "incompatible") }) };
        var optifine = V("o1", "1.0", "release", "2026-01-01", project: "optifine");
        check("updates: held back when the new version clashes with a mod in the pack",
            ModUpdates.WhyHeldBack(clash, sodium, new[] { I("Sodium", sodium), I("OptiFine", optifine) }) is { } w2 && w2.Contains("OptiFine"));
        var hater = V("h1", "1.0", "release", "2026-01-01", project: "hater", deps: new() { new ModDep("sodium", "s2", "incompatible") });
        check("updates: held back when a mod in the pack says it clashes with the new version",
            ModUpdates.WhyHeldBack(upd, sodium, new[] { I("Sodium", sodium), I("Hater", hater) }) is not null);
        check("updates: held-back ones can't be applied", !(upd with { HeldBack = "x" }).CanUpdate && upd.CanUpdate);

        // ---------------------------------------------------------------- backups while hosting
        var pack = Path.Combine(tmp, "packs", "hosting-test");
        Directory.CreateDirectory(Path.Combine(pack, "world"));
        File.WriteAllText(Path.Combine(pack, "world", "level.dat"), "w");
        var dir = Path.Combine(pack, "backups", "world");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(dir, $"2026010{i}-120000_after-hosting.zip"), "x");
        for (int i = 0; i < 9; i++) File.WriteAllText(Path.Combine(dir, $"2026020{i}-120000_while-hosting.zip"), "x");
        var b = History.BackupWorld(pack, History.WhileHostingLabel);
        var list = History.ListWorldBackups(pack);
        check("backups: a backup while hosting is labelled", b is not null && History.IsWhileHosting(b.Id) && b.Label == "while hosting");
        check("backups: timed ones keep their own 6", list.Count(x => History.IsWhileHosting(x.Id)) == History.KeepWhileHosting);
        check("backups: timed ones never push out the others", list.Count(x => !History.IsWhileHosting(x.Id)) == 5);
        History.BackupWorld(pack, "after hosting");
        list = History.ListWorldBackups(pack);
        check("backups: others still keep 5", list.Count(x => !History.IsWhileHosting(x.Id)) == History.Keep && list.Count(x => History.IsWhileHosting(x.Id)) == History.KeepWhileHosting);
        File.WriteAllText(Path.Combine(pack, "world", "level.dat"), "changed");
        History.RestoreWorld(pack, b!.Id);
        check("backups: restore puts the world back", File.ReadAllText(Path.Combine(pack, "world", "level.dat")) == "w");

        // ---------------------------------------------------------------- TPS
        check("tps: NeoForge command", ServerStats.TpsCommand("neoforge", "1.21.1") == "neoforge tps");
        check("tps: NeoForge 1.20.1 uses forge", ServerStats.TpsCommand("neoforge", "1.20.1") == "forge tps");
        check("tps: Forge command", ServerStats.TpsCommand("forge", "1.20.1") == "forge tps");
        check("tps: Fabric 1.21 uses tick query", ServerStats.TpsCommand("fabric", "1.21.1") == "tick query");
        check("tps: Fabric 1.20.1 has none", ServerStats.TpsCommand("fabric", "1.20.1") is null);
        check("tps: Forge answer", ServerStats.ParseTps("[12:00:00] [Server thread/INFO] [minecraft/MinecraftServer]: Overall: Mean tick time: 12.345 ms. Mean TPS: 19.500") == 19.5);
        check("tps: NeoForge answer", ServerStats.ParseTps("[12:00:00] [Server thread/INFO]: Overall: 20.000 TPS (3.210 ms/tick)") == 20);
        check("tps: vanilla answer (slow server)", ServerStats.ParseTps("Average time per tick: 100.0ms (Target: 50.0ms)") is { } t && Math.Abs(t - 10) < 0.01);
        check("tps: vanilla answer (fast server caps at 20)", ServerStats.ParseTps("Average time per tick: 2.5ms (Target: 50.0ms)") == 20);
        check("tps: ordinary lines aren't answers", ServerStats.ParseTps("[Server thread/INFO]: Steve joined the game") is null && !ServerStats.IsTpsReply("Steve joined the game"));
        check("tps: per-dimension lines are hidden too", ServerStats.IsTpsReply("Dim minecraft:overworld (minecraft:overworld): Mean tick time: 1.0 ms. Mean TPS: 20.000")
            && ServerStats.IsTpsReply("minecraft:the_nether: 20.000 TPS (0.100 ms/tick)") && ServerStats.IsTpsReply("Target tick rate: 20.0 per second."));
        var s = new Series(3);
        foreach (var x in new[] { 1.0, 2, 3, 4 }) s.Add(x);
        check("graph: keeps the last points, oldest first", s.ToArray().SequenceEqual(new[] { 2.0, 3, 4 }) && s.Last == 4);

        // ---------------------------------------------------------------- 0.9.17: forgiving mod search
        check("search: typo still close", FuzzySearch.Score("sodum", "Sodium", "sodium") >= 0.75);
        check("search: missing letter while typing", FuzzySearch.Score("jouneymap", "JourneyMap", "journeymap") >= 0.75);
        check("search: swapped letters", FuzzySearch.Score("sodiun", "Sodium") >= 0.75 && FuzzySearch.Score("idris", "Iris") >= 0.5);
        check("search: initials", FuzzySearch.Score("jei", "Just Enough Items", "jei") >= 0.9 && FuzzySearch.Score("jei", "Just Enough Items") >= 0.9);
        check("search: start of a name", FuzzySearch.Score("crea", "Create") >= 0.9);
        check("search: unrelated names score low", FuzzySearch.Score("sodium", "Biomes O' Plenty", "biomesoplenty") < 0.5);
        check("search: looser variants", FuzzySearch.Variants("journey map") is var vs && vs.Contains("journeymap") && vs.Contains("journey") && vs.All(v => v.Length >= 3));
        var hitA = new ModHit("a", "biomes", "Biomes O' Plenty", "", 9_000_000, null, "required", "required", new());
        var hitB = new ModHit("b", "sodium", "Sodium", "", 1000, null, "required", "required", new());
        check("search: closest name ranks first", FuzzySearch.Rank("sodum", new[] { hitA, hitB }).First().ProjectId == "b");

        // ---------------------------------------------------------------- what's new
        check("what's new: after an update, the versions since", WhatsNew.ToShow("0.9.14", "0.9.16", true).Select(n => n.Version).SequenceEqual(new[] { "0.9.16", "0.9.15" }));
        check("what's new: nothing when it's been seen", WhatsNew.ToShow("0.9.16", "0.9.16", true).Count == 0);
        check("what's new: existing user from before 0.9.16 sees this version", WhatsNew.ToShow(null, "0.9.16", true).Single().Version == "0.9.16");
        check("what's new: brand-new user sees nothing", WhatsNew.ToShow(null, "0.9.16", false).Count == 0);
        check("what's new: has a note for this version", WhatsNew.Notes.Any(n => n.Version == AppInfo.Version));
    }
}
