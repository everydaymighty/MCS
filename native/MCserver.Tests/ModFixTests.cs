using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using MCserver.Core;

/// <summary>0.9.11 checks: loader error parser, version ranges and filtering, snapshots and rollback, auto-fix planning.</summary>
static class ModFixTests
{
    // Real Fabric Loader 0.16 output for Sodium built for 1.20.4 in a 1.21.1 pack (plus Iris and Mod Menu problems).
    public const string FabricLog = """
[12:01:44] [main/INFO]: Loading Minecraft 1.21.1 with Fabric Loader 0.16.9
[12:01:44] [main/ERROR]: Incompatible mods found!
net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!
A potential solution has been determined, this may resolve your problem:
	 - Replace mod 'Sodium' (sodium) 0.5.8+mc1.20.4 with any version that is compatible with:
		 - minecraft 1.21.1
More details:
	 - Mod 'Sodium' (sodium) 0.5.8+mc1.20.4 requires version 1.20.4 of 'Minecraft' (minecraft), but only the wrong version is present: 1.21.1!
	 - Mod 'Iris' (iris) 1.8.1+mc1.21.1 requires any version between 0.6.0-beta.2 (inclusive) and 0.7 (exclusive) of mod 'Sodium' (sodium), but only the wrong version is present: 0.5.8+mc1.20.4!
	 - Mod 'Mod Menu' (modmenu) 11.0.3 requires any version of fabric-api, which is missing!
	 - Mod 'Lithium' (lithium) 0.14.3 requires version 0.16.0 or later of 'Fabric Loader' (fabricloader), but only the wrong version is present: 0.15.11!
	at net.fabricmc.loader.impl.FormattedException.ofLocalized(FormattedException.java:51)
""";

    public const string ForgeLog = """
[main/ERROR] [net.minecraftforge.fml.loading.ModSorter/LOADING]: Missing or unsupported mandatory dependencies:
	Mod ID: 'minecraft', Requested by: 'jei', Expected range: '[1.20.1,1.20.2)', Actual version: '1.21.1'
	Mod ID: 'cloth_config', Requested by: 'appleskin', Expected range: '[11.0,)', Actual version: '[MISSING]'
	Mod ID: 'sodium', Requested by: 'iris', Expected range: '[0.6.0,0.7)', Actual version: '0.5.8'
""";

    public const string NeoLog = """
[12:00:01] [main/ERROR] [net.neoforged.fml.ModLoader/LOADING]: Mod Sodium requires neoforge 21.1.50 or above
Currently, neoforge is 21.1.10
[12:00:01] [main/ERROR] [net.neoforged.fml.ModLoader/LOADING]: Mod Jade requires §6minecraft§r 1.21.4 or above
Currently, minecraft is 1.21.1
[12:00:01] [main/ERROR] [net.neoforged.fml.ModLoader/LOADING]: Mod Iris requires sodium 0.6.0 or above
Currently, sodium is not installed
[12:00:02] [main/ERROR] [net.neoforged.fml.loading.moddiscovery/SCAN]: File mods/xaeros-minimap-fabric-1.21.1.jar is a Fabric mod and cannot be loaded
""";

    static ModVersionInfo V(string id, string number, string type, string date, string mc = "1.21.1", string loader = "fabric", string project = "AANobbMI") =>
        new(id, project, number, number, type, DateTimeOffset.Parse(date), new() { mc }, new() { loader },
            new ModFileRef($"https://cdn.modrinth.com/data/{project}/versions/{id}/{id}.jar", $"{project}-{number}.jar", "0", null, 1), new());

    static void FakeJar(string path, string? fabricId = null, string? toml = null, string? version = "1.0")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var z = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        if (fabricId is not null) using (var w = new StreamWriter(z.CreateEntry("fabric.mod.json").Open())) w.Write($"{{\"schemaVersion\":1,\"id\":\"{fabricId}\",\"version\":\"{version}\",}}");
        if (toml is not null) using (var w = new StreamWriter(z.CreateEntry("META-INF/neoforge.mods.toml").Open())) w.Write(toml);
    }

    public static async Task RunAsync(Action<string, bool> check, string tmp)
    {
        // ---------------------------------------------------------------- parser
        var fp = LoaderErrors.Parse(FabricLog);
        check("modfix: Fabric Sodium wrong Minecraft", fp.Any(p => p is { Kind: ProblemKind.WrongMinecraft, ModId: "sodium", ModName: "Sodium", ModVersion: "0.5.8+mc1.20.4", Range: "version 1.20.4", Present: "1.21.1" }));
        check("modfix: Fabric Iris needs another Sodium (range kept)", fp.Any(p => p is { Kind: ProblemKind.WrongDependency, ModId: "iris", DepId: "sodium", DepName: "Sodium" }
            && VersionRange.Parse(p.Range) is { } r && r.Contains("0.6.13") && !r.Contains("0.5.8") && !r.Contains("0.7.0")));
        check("modfix: Fabric missing fabric-api", fp.Any(p => p is { Kind: ProblemKind.MissingDependency, ModId: "modmenu", DepId: "fabric-api" }));
        check("modfix: Fabric loader too old is a loader problem", fp.Any(p => p is { Kind: ProblemKind.WrongLoader, ModId: "lithium", DepId: "fabricloader" }));
        check("modfix: Fabric each problem once", fp.Count == 4);

        var gp = LoaderErrors.Parse(ForgeLog);
        check("modfix: Forge wrong Minecraft", gp.Any(p => p is { Kind: ProblemKind.WrongMinecraft, ModId: "jei", Range: "[1.20.1,1.20.2)", Present: "1.21.1" }));
        check("modfix: Forge missing", gp.Any(p => p is { Kind: ProblemKind.MissingDependency, ModId: "appleskin", DepId: "cloth_config" }));
        check("modfix: Forge wrong dependency", gp.Any(p => p is { Kind: ProblemKind.WrongDependency, ModId: "iris", DepId: "sodium", Present: "0.5.8" }));

        var np = LoaderErrors.Parse(NeoLog);
        check("modfix: NeoForge needs newer loader", np.Any(p => p is { Kind: ProblemKind.WrongLoader, ModName: "Sodium", DepId: "neoforge", Present: "21.1.10" }));
        check("modfix: NeoForge wrong Minecraft (color codes stripped)", np.Any(p => p is { Kind: ProblemKind.WrongMinecraft, ModName: "Jade", Range: "1.21.4 or above" }));
        check("modfix: NeoForge missing (Currently … is not installed)", np.Any(p => p is { Kind: ProblemKind.MissingDependency, ModName: "Iris", DepId: "sodium" }));
        check("modfix: NeoForge Fabric jar named by file", np.Any(p => p is { Kind: ProblemKind.WrongFile, File: "xaeros-minimap-fabric-1.21.1.jar" }));
        var connectorLog = "[main/INFO] [net.neoforged.fml.loading.moddiscovery.ModDiscoverer/SCAN]: Found library file \"~nonexistent\" [locator: org.sinytra.connector.locator.ConnectorEarlyLocatorBootstrap@34625ccd]\n"
            + "[main/WARN] [loading.moddiscovery.ModDiscoverer/SCAN]: Skipping jar. File C:\\p\\mods\\fabric-api-0.116.19+1.21.1.jar is a Fabric mod and cannot be loaded\n"
            + "[main/WARN] [loading.moddiscovery.ModDiscoverer/SCAN]: Skipping jar. File C:\\p\\mods\\bclib-21.0.13.jar is a Fabric mod and cannot be loaded\n";
        check("modfix: with Connector, Fabric jars skipped by NeoForge are normal", LoaderErrors.Parse(connectorLog).Count == 0);
        check("modfix: with Connector, real dependency errors still count", LoaderErrors.Parse(connectorLog + "Mod ID: 'yungsapi', Requested by: 'betterdungeons', Expected range: '[1.21.1-NeoForge-5.1.3,)', Actual version: '[MISSING]'")
            .Single() is { Kind: ProblemKind.MissingDependency, DepId: "yungsapi" });
        check("modfix: a clean log has no problems", LoaderErrors.Parse("[main/INFO]: Done (3.2s)! For help, type \"help\"\n[Server thread/INFO]: Steve joined the game").Count == 0);
        check("modfix: same crash, same signature", LoaderErrors.Signature(LoaderErrors.Parse(FabricLog)) == LoaderErrors.Signature(LoaderErrors.Parse(FabricLog.Replace("[12:01:44]", "[13:00:00]"))));

        // ---------------------------------------------------------------- versions and ranges
        check("modfix: core version from Modrinth numbers", ModVersions.CoreVersion("mc1.21.1-0.8.15-fabric", new[] { "1.21.1" }) == "0.8.15"
            && ModVersions.CoreVersion("mc1.21.1-0.8.14-beta.3-fabric") == "0.8.14-beta.3" && ModVersions.CoreVersion("0.6.13+mc1.21.1") == "0.6.13"
            && ModVersions.CoreVersion("1.21.1-21.1.5", new[] { "1.21.1" }) == "21.1.5" && ModVersions.CoreVersion("0.116.7+1.21.1") == "0.116.7");
        check("modfix: version order", ModVersions.Compare("0.6.13", "0.6.2") > 0 && ModVersions.Compare("0.6.0", "0.6.0-beta.2") > 0 && ModVersions.Compare("0.6.0-beta.10", "0.6.0-beta.2") > 0
            && ModVersions.Compare("1.2", "1.2.0") == 0);
        check("modfix: ranges", VersionRange.Parse("version 0.5.x")!.Contains("0.5.8") && !VersionRange.Parse("version 0.5.x")!.Contains("0.6.0")
            && VersionRange.Parse("version 1.2.0 or later")!.Contains("1.3") && !VersionRange.Parse("1.2.0 or later")!.Contains("1.1.9")
            && VersionRange.Parse("[0.6.0,0.7)")!.Contains("0.6.13") && !VersionRange.Parse("[0.6.0,0.7)")!.Contains("0.7.0")
            && VersionRange.Parse("[1.20.1]")!.Contains("1.20.1") && VersionRange.Parse(">=0.5.0 <0.6.0")!.Contains("0.5.11")
            && VersionRange.Parse("any version") is null && VersionRange.Parse("version 1.20.4")!.Contains("1.20.4+build.3")
            && VersionRange.Parse("1.21.4 or above")!.Contains("1.21.4") && VersionRange.Parse("^0.5.1")!.Contains("0.5.9") && !VersionRange.Parse("^0.5.1")!.Contains("0.6.0"));

        var list = new[]
        {
            V("old", "mc1.21.1-0.6.0-fabric", "release", "2024-08-01"),
            V("beta", "mc1.21.1-0.8.16-beta.1-fabric", "beta", "2026-12-08T20:00:00Z"),
            V("new", "mc1.21.1-0.8.15-fabric", "release", "2026-12-08T16:00:00Z"),
            V("mid", "mc1.21.1-0.6.13-fabric", "release", "2025-04-01"),
            V("wrongmc", "mc1.21.4-0.8.15-fabric", "release", "2026-12-09", mc: "1.21.4"),
            V("wrongloader", "mc1.21.1-0.8.15-neoforge", "release", "2026-12-09", loader: "neoforge"),
        };
        var fit = ModVersions.Fit(list, "1.21.1", new[] { "fabric" });
        check("modfix: versions filtered to pack Minecraft + loader, newest first", string.Join(",", fit.Select(v => v.Id)) == "beta,new,mid,old");
        var twins = new[] { V("fab", "0.8.15-fabric", "release", "2026-12-08T10:00:00Z", loader: "fabric"), V("neo", "0.8.15-neoforge", "release", "2026-12-08T09:00:00Z", loader: "neoforge"),
            V("neoold", "0.8.13-neoforge", "release", "2026-11-01T09:00:00Z", loader: "neoforge") };
        check("modfix: NeoForge + Connector: Fabric twins left out when there's a NeoForge build", string.Join(",", ModVersions.Fit(twins, "1.21.1", new[] { "neoforge", "fabric" }).Select(v => v.Id)) == "neo,neoold");
        check("modfix: NeoForge + Connector: Fabric-only mods still listed", ModVersions.Fit(twins.Take(1), "1.21.1", new[] { "neoforge", "fabric" }).Single().Id == "fab");
        check("modfix: pick prefers the newest release", ModVersions.Pick(fit)!.Id == "new");
        check("modfix: pick honours the range", ModVersions.Pick(fit, VersionRange.Parse("any version between 0.6.0-beta.2 (inclusive) and 0.7 (exclusive)"))!.Id == "mid");
        check("modfix: nothing in range, nothing picked", ModVersions.Pick(fit, VersionRange.Parse("version 0.5.x")) is null);
        var parsed = ModVersions.Parse(JsonNode.Parse("""{"id":"P6SEPTir","project_id":"AANobbMI","version_number":"mc1.21.1-0.8.15-fabric","version_type":"release","date_published":"2026-12-08T16:07:21Z","game_versions":["1.21.1"],"loaders":["fabric"],"files":[{"primary":false,"filename":"src.jar","url":"https://cdn.modrinth.com/x","hashes":{"sha1":"a","sha512":"b"}},{"primary":true,"filename":"sodium-fabric-0.8.15+mc1.21.1.jar","url":"https://cdn.modrinth.com/y","hashes":{"sha1":"c","sha512":"d"},"size":5}],"dependencies":[{"project_id":"P7dR8mSH","dependency_type":"required"}]}""")!);
        check("modfix: Modrinth version parsed (primary file, deps)", parsed.File!.FileName == "sodium-fabric-0.8.15+mc1.21.1.jar" && parsed.File.Sha512 == "d" && parsed.Short == "0.8.15" && parsed.Deps.Single().Type == "required");

        // ---------------------------------------------------------------- jars
        var jd = Path.Combine(tmp, "modfix-jars");
        FakeJar(Path.Combine(jd, "a.jar"), fabricId: "sodium", version: "0.5.8+mc1.20.4");
        FakeJar(Path.Combine(jd, "b.jar"), toml: "modLoader=\"javafml\"\n[[mods]]\nmodId=\"jade\"\nversion=\"15.0.1\"\n[[dependencies.jade]]\nmodId=\"minecraft\"\n");
        check("modfix: jar ids from fabric.mod.json", ModFix.ReadJar(Path.Combine(jd, "a.jar")) is { ids: ["sodium"], version: "0.5.8+mc1.20.4" });
        check("modfix: jar ids from neoforge.mods.toml (not the dependency blocks)", ModFix.ReadJar(Path.Combine(jd, "b.jar")) is { ids: ["jade"], version: "15.0.1" });

        // ---------------------------------------------------------------- snapshots
        var pd = Path.Combine(Paths.Packs, "modfix-pack");
        var meta = new PackMeta { Slug = "modfix-pack", Title = "Fix Pack", McVersion = "1.21.1", Loader = "fabric", LoaderVersion = "0.16.9", InstalledAt = "2026-01-01T00:00:00Z" };
        Directory.CreateDirectory(pd);
        Packs.WriteMeta(pd, meta);
        FakeJar(Path.Combine(pd, "mods", "sodium-fabric-0.5.8+mc1.20.4.jar"), fabricId: "sodium", version: "0.5.8+mc1.20.4");
        FakeJar(Path.Combine(pd, "mods", "iris-fabric-1.8.1+mc1.21.1.jar"), fabricId: "iris");
        FakeJar(Path.Combine(pd, "mods", "modmenu-11.0.3.jar"), fabricId: "modmenu");
        ModBrowser.WriteChanges(pd, new ModBrowser.Changes { LastChange = "before" });
        var pack = new InstalledPack("modfix-pack", pd, true, meta);
        var oldBytes = File.ReadAllBytes(Path.Combine(pd, "mods", "sodium-fabric-0.5.8+mc1.20.4.jar"));

        var draft = ModSnapshots.Begin(pack, "Sodium 0.5.8 → 0.8.15");
        draft.Save("mods/sodium-fabric-0.5.8+mc1.20.4.jar");
        File.Delete(Path.Combine(pd, "mods", "sodium-fabric-0.5.8+mc1.20.4.jar"));
        File.WriteAllText(Path.Combine(pd, "mods", "sodium-fabric-0.8.15+mc1.21.1.jar"), "new");
        draft.Added("mods/sodium-fabric-0.8.15+mc1.21.1.jar");
        ModBrowser.WriteChanges(pd, new ModBrowser.Changes { LastChange = "after" });
        draft.Info.Changes.Add(new ModChange("Sodium", "0.5.8", "0.8.15"));
        draft.Commit();
        var snaps = ModSnapshots.List(pd);
        check("modfix: snapshot listed with what changed", snaps.Count == 1 && snaps[0].Changes[0].To == "0.8.15" && snaps[0].Saved.Single() == "mods/sodium-fabric-0.5.8+mc1.20.4.jar");
        ModSnapshots.Rollback(pack, snaps[0].Id);
        check("modfix: rollback puts the old jar and mod list back", File.ReadAllBytes(Path.Combine(pd, "mods", "sodium-fabric-0.5.8+mc1.20.4.jar")).SequenceEqual(oldBytes)
            && !File.Exists(Path.Combine(pd, "mods", "sodium-fabric-0.8.15+mc1.21.1.jar")) && ModBrowser.ReadChanges(pd).LastChange == "before");
        check("modfix: rollback bumps the pack for friends", Packs.ReadMeta(pd)!.Revision > DateTimeOffset.Parse("2026-01-02"));
        check("modfix: a snapshot is undone once", ModSnapshots.List(pd)[0].Undone && Throws(() => ModSnapshots.Rollback(pack, snaps[0].Id)) && Throws(() => ModSnapshots.Rollback(pack, "../x")));
        for (int i = 0; i < 12; i++) { var d = ModSnapshots.Begin(pack, "x" + i); d.Commit(); }
        check("modfix: last 10 snapshots kept", ModSnapshots.List(pd).Count == ModSnapshots.Keep);
        check("modfix: snapshots never go to friends", PackSync.IsPersonal(".mcserver-snapshots/20261209-120000-000/snapshot.json") && !PackSync.IsPersonal("mods/x.jar"));

        // Turn off and back on.
        var offInfo = ModFix.TurnOff(pack, "modmenu-11.0.3.jar", "Tester");
        check("modfix: turn off moves the jar out, kept aside", !File.Exists(Path.Combine(pd, "mods", "modmenu-11.0.3.jar")) && File.Exists(Path.Combine(pd, ".mcserver-snapshots", "disabled", "modmenu-11.0.3.jar"))
            && ModBrowser.ReadChanges(pd).LastChange!.StartsWith("Tester turned"));
        ModSnapshots.Rollback(pack, offInfo.Id);
        check("modfix: undo turns it back on", File.Exists(Path.Combine(pd, "mods", "modmenu-11.0.3.jar")));

        // ---------------------------------------------------------------- planning (Modrinth faked)
        pack = new InstalledPack("modfix-pack", pd, true, Packs.ReadMeta(pd));
        var installed = ModBrowser.ListMods(pack).Select(m =>
        {
            var (ids, v) = ModFix.ReadJar(Path.Combine(pd, m.Path));
            return new ModFix.Installed { Entry = m, Ids = ids, JarVersion = v };
        }).ToList();
        installed.First(i => i.Ids.Contains("sodium")).Version = V("4GyXKCLd", "mc1.20.4-0.5.8", "release", "2024-01-01", mc: "1.20.4");
        installed.First(i => i.Ids.Contains("iris")).Version = V("iris181", "1.8.1+1.21.1-fabric", "release", "2024-09-01", project: "YL57xq9U");
        check("modfix: find by id, by name, by file", ModFix.Find(installed, "sodium")?.Entry.FileName == "sodium-fabric-0.5.8+mc1.20.4.jar"
            && ModFix.Find(installed, "x", file: "modmenu-11.0.3.jar") is not null && ModFix.Find(installed, "nothing-here") is null);
        ModFix.VersionsOf fake = id => Task.FromResult(id == "AANobbMI" ? fit : new List<ModVersionInfo>());
        ModFix.FindProject none = (id, name) => Task.FromResult<(string, string, string, string)?>(id == "fabric-api" ? ("P7dR8mSH", "Fabric API", "required", "fabric-api") : null);
        ModFix.VersionsOf fakeWithApi = id => Task.FromResult(id == "AANobbMI" ? fit : id == "P7dR8mSH" ? new List<ModVersionInfo> { V("api1", "0.116.7+1.21.1", "release", "2026-11-01", project: "P7dR8mSH") } : new List<ModVersionInfo>());
        var plan = await ModFix.PlanAsync(pack, LoaderErrors.Parse(FabricLog), installed, fakeWithApi, none);
        var sodiumStep = plan.Steps.FirstOrDefault(s => s.Mod?.Ids.Contains("sodium") == true);
        check("modfix: plan swaps Sodium once, to the newest 1.21.1 release Iris can use", sodiumStep?.Version.Id == "mid" && plan.Steps.Count(s => s.Mod?.Ids.Contains("sodium") == true) == 1);
        var planS = await ModFix.PlanAsync(pack, LoaderErrors.Parse(FabricLog.Split('\n').Where(l => !l.Contains("'Iris'")).ToArray()), installed, fakeWithApi, none);
        check("modfix: Sodium alone: newest release for 1.21.1", planS.Steps.FirstOrDefault(s => s.Mod?.Ids.Contains("sodium") == true) is { Version.Id: "new", Reason: "needed for Minecraft 1.21.1" });
        check("modfix: plan adds the missing Fabric API", plan.Steps.Any(s => s is { Kind: "add", Title: "Fabric API" } && s.Version.Id == "api1"));
        check("modfix: plan doesn't guess for a loader problem: offers turning it off", plan.Cannot.Any(c => c.File is null && c.Title == "Lithium") || plan.Cannot.Any(c => c.Title == "Lithium"));
        var plan2 = await ModFix.PlanAsync(pack, LoaderErrors.Parse("Mod 'Sodium' (sodium) 0.5.8 requires version 1.20.4 of 'Minecraft' (minecraft), but only the wrong version is present: 1.21.1!"), installed, _ => Task.FromResult(new List<ModVersionInfo>()), none);
        check("modfix: no version fits: offer Turn Sodium off, no swap", plan2.Steps.Count == 0 && plan2.Cannot.Single() is { CanTurnOff: true, File: "sodium-fabric-0.5.8+mc1.20.4.jar" });

        // Repeat: the same crash after a fix only asks.
        ModFix.WriteLastFix(pd, new LastFix { Pack = pack.Slug, Signature = LoaderErrors.Signature(LoaderErrors.Parse(FabricLog)), Snapshot = "20261209-120000-000", At = DateTimeOffset.Now });
        var again = await ModFix.AutoFixAsync(pack, FabricLog.Split('\n'), "server", versionsOf: fake, findProject: none);
        check("modfix: same crash again: no second fix, asks instead", again is { Status: "repeat", Fixed.Count: 0 } && again.CannotFix.Any(c => c.CanTurnOff) && again.Message.Contains("still stops"));
        check("modfix: no mod errors: nothing done", await ModFix.AutoFixAsync(pack, new[] { "Done (2.0s)!" }, "server") is null);
    }

    static bool Throws(Action a) { try { a(); return false; } catch { return true; } }

    /// <summary>`dotnet run -- modfix-live`: real Modrinth. A scratch Fabric 1.21.1 pack gets Sodium 0.5.8 (for 1.20.4), a simulated crash log, the auto-fix, then Undo.</summary>
    public static async Task<int> LiveAsync(string tmp)
    {
        int bad = 0;
        void Say(string name, bool ok) { if (!ok) bad++; Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}"); }
        var versions = await ModVersions.ListAsync("sodium", "1.21.1", new[] { "fabric" });
        Console.WriteLine($"Sodium for Fabric 1.21.1 on Modrinth: {versions.Count} versions, newest first:");
        foreach (var v in versions.Take(6)) Console.WriteLine($"  {v.Id}  {v.Number,-34} {v.Type,-7} {v.Published:yyyy-MM-dd}  {v.File?.FileName}");
        Say("live: all listed versions are for 1.21.1 + fabric", versions.Count > 0 && versions.All(v => v.GameVersions.Contains("1.21.1") && v.Loaders.Contains("fabric")));
        var expect = ModVersions.Pick(versions)!;

        var pd = Path.Combine(Paths.Packs, "scratch-fabric");
        var meta = new PackMeta { Slug = "scratch-fabric", Title = "Scratch Fabric", McVersion = "1.21.1", Loader = "fabric", LoaderVersion = "0.16.9", InstalledAt = "2026-01-01T00:00:00Z" };
        Directory.CreateDirectory(pd);
        Packs.WriteMeta(pd, meta);
        var old = await ModVersions.GetAsync("4GyXKCLd");   // Sodium mc1.20.4-0.5.8
        await ModFix.DownloadVerifiedAsync(old.File!, Path.Combine(pd, "mods", old.File!.FileName));
        var pack = new InstalledPack("scratch-fabric", pd, true, meta);
        var byHash = await ModVersions.ByHashAsync(Http.Sha1Of(Path.Combine(pd, "mods", old.File.FileName)));
        Say("live: installed jar identified by SHA-1", byHash?.Id == "4GyXKCLd" && byHash.ProjectId == "AANobbMI");

        var crash = FabricLog.Split('\n').Where(l => !l.Contains("Iris") && !l.Contains("Mod Menu") && !l.Contains("Lithium")).ToList();
        var fix = await ModFix.AutoFixAsync(pack, crash, "server", onProgress: p => Console.WriteLine($"  {p.Detail}"));
        Console.WriteLine("  note: " + fix?.Message);
        Say($"live: auto-fix picked Sodium {expect.Short} ({expect.Id})", fix is { Status: "fixed" } && fix.Fixed.Single().To == expect.Short && fix.Fixed[0].From == "0.5.8");
        Say("live: new jar in, old jar out, hash checked", File.Exists(Path.Combine(pd, "mods", expect.File!.FileName)) && !File.Exists(Path.Combine(pd, "mods", old.File.FileName))
            && Http.Sha1Of(Path.Combine(pd, "mods", expect.File.FileName)) == expect.File.Sha1);
        Say("live: last fix saved for FM", ModFix.ReadLastFix(pd) is { Snapshot: not null } lf && lf.Message.StartsWith("Fixed it: Sodium 0.5.8 → "));

        var again = await ModFix.AutoFixAsync(pack, crash, "server");
        Say("live: same crash again only asks", again is { Status: "repeat", Fixed.Count: 0 });

        ModSnapshots.Rollback(pack, fix!.Snapshot!);
        ModFix.NoteRollback(pd, fix.Snapshot!);
        Say("live: Undo restores Sodium 0.5.8", File.Exists(Path.Combine(pd, "mods", old.File.FileName)) && !File.Exists(Path.Combine(pd, "mods", expect.File.FileName))
            && Http.Sha1Of(Path.Combine(pd, "mods", old.File.FileName)) == old.File.Sha1 && ModFix.ReadLastFix(pd)!.Undone);

        // Picked by hand: an older 1.21.1 build, then back.
        var older = versions.First(v => v.Type == "release" && v.Id != expect.Id);
        var r = await ModFix.SetVersionAsync(pack, old.File.FileName, older.Id, "Tester");
        Say($"live: switch by hand to {older.Short}", r.To == older.Short && File.Exists(Path.Combine(pd, "mods", older.File!.FileName)));
        ModSnapshots.Rollback(pack, r.SnapshotId);
        Say("live: and undo it", File.Exists(Path.Combine(pd, "mods", old.File.FileName)) && !File.Exists(Path.Combine(pd, "mods", older.File.FileName)));
        Console.WriteLine($"\nlive: {(bad == 0 ? "all ok" : bad + " failed")}");
        return bad;
    }
}
