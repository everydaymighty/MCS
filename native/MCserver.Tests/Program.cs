using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using MCserver.Core;

// Small self-checking test runner for the engine (no test framework needed).
// `dotnet run`                       → unit checks
// `dotnet run -- send <ip> <slug>`   → hand off a test world to an app listening at <ip>

int failed = 0, passed = 0;
void Check(string name, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
}
bool Throws(Action a) { try { a(); return false; } catch { return true; } }

var tmp = Path.Combine(Path.GetTempPath(), "mcserver-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmp);
Paths.Data = tmp;
Paths.Packs = Path.Combine(tmp, "packs");
Directory.CreateDirectory(Paths.Packs);

if (args.Length >= 3 && args[0] == "send")
{
    var (ip, slug) = (args[1], args[2]);
    var world = Path.Combine(Paths.Packs, slug, "world", "region");
    Directory.CreateDirectory(world);
    File.WriteAllText(Path.Combine(Paths.Packs, slug, "world", "level.dat"), "from C#");
    File.WriteAllBytes(Path.Combine(world, "r.0.0.mca"), new byte[2_000_000]);
    var h = new Handoff();
    var sendAck = await h.RequestHandoffAsync(ip, slug, "csharp-test", ip);
    Console.WriteLine("ack: " + sendAck?.ToJsonString());
    var ws = new WorldSync();
    await ws.SendToAsync(ip, slug);
    Console.WriteLine("world sent");
    Console.WriteLine("done: " + (await h.SendHandoffDoneAsync(ip, ip, slug))?.ToJsonString());
    return 0;
}

if (args.Length >= 3 && args[0] == "fetch")
{
    // Pretend we already have an older copy with our own world and settings.
    var dir = Path.Combine(Paths.Packs, args[2]);
    Directory.CreateDirectory(Path.Combine(dir, "world"));
    Directory.CreateDirectory(Path.Combine(dir, "mods"));
    File.WriteAllText(Path.Combine(dir, "world", "level.dat"), "my world");
    File.WriteAllText(Path.Combine(dir, "server.properties"), "motd=mine");
    File.WriteAllText(Path.Combine(dir, "mods", "old-removed-mod.jar"), "old");
    var ps = new PackSync();
    ps.ProgressChanged += (s, p, d) => { if (s != "download" || p == 100) Console.WriteLine($"  {s} {p} {d}"); };
    var meta = await ps.FetchAsync(args[1], args[2], "test");
    Console.WriteLine($"got {meta.Title} {meta.InstalledAt}");
    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        Console.WriteLine("  " + Path.GetRelativePath(dir, f) + " = " + (new FileInfo(f).Length < 100 ? File.ReadAllText(f).Trim() : new FileInfo(f).Length + " bytes"));
    return 0;
}

if (args.Length >= 2 && args[0] == "play")
{
    // Real end-to-end check: install a Modrinth pack, set it up in Prism, start the game.
    var meta = await Packs.InstallPackAsync(args[1], p => { if (p.Pct is null or 100) Console.WriteLine($"  {p.Stage} {p.Detail}"); });
    var pack = Packs.ListInstalled().First(p => p.Slug == meta.Slug);
    var prism = Launchers.Detect().First(l => l.Kind == LauncherKind.Prism);
    var inst = await Launchers.CreateMmcInstanceAsync(prism, pack, p => { if (p.Stage == "done") Console.WriteLine("  client files done"); });
    Console.WriteLine($"instance: {inst.GameDir}, mods: {Directory.GetFiles(Path.Combine(inst.GameDir, "mods")).Length}");
    var linked = Launchers.LinkedTo(pack.Slug).First(Launchers.CanLaunchDirectly);
    Console.WriteLine("launched directly: " + Launchers.Launch(linked, args.Length >= 3 ? args[2] : null));
    return 0;
}

if (args.Length >= 1 && args[0] == "modfix-live") return await ModFixTests.LiveAsync(tmp) == 0 ? 0 : 1;

if (args.Length >= 2 && args[0] == "makemono")
{
    // Build the group's "Mono" pack in the real app data folder: NeoForge 1.21.1 + Connector and friends,
    // make a Prism instance for it, and test-start the server once.
    Paths.Data = args[1];
    Paths.Packs = Path.Combine(args[1], "packs");
    void P(Progress p) { if (p.Pct is null or 100) Console.WriteLine($"  {p.Stage} {p.Detail}"); }
    if (!Packs.ListInstalled().Any(p => p.Slug == "mono" && p.Ready))
    {
        var neo = (string)(await Http.GetJsonAsync("https://maven.neoforged.net/api/maven/latest/version/releases/net/neoforged/neoforge?filter=21.1."))["version"]!;
        Console.WriteLine("neoforge " + neo);
        var mrDir = Path.Combine(tmp, "mr");
        Directory.CreateDirectory(mrDir);
        var mr = Path.Combine(mrDir, "Mono.mrpack");
        using (var z = ZipFile.Open(mr, ZipArchiveMode.Create))
        using (var w = new StreamWriter(z.CreateEntry("modrinth.index.json").Open()))
            w.Write(new System.Text.Json.Nodes.JsonObject
            {
                ["formatVersion"] = 1, ["game"] = "minecraft", ["versionId"] = "1", ["name"] = "Mono",
                ["files"] = new System.Text.Json.Nodes.JsonArray(),
                ["dependencies"] = new System.Text.Json.Nodes.JsonObject { ["minecraft"] = "1.21.1", ["neoforge"] = neo },
            }.ToJsonString());
        var m = await Packs.InstallFromFileAsync(mr, P);
        Console.WriteLine($"installed {m.Slug} {m.Loader} {m.LoaderVersion}");
    }
    var pack = Packs.ListInstalled().First(p => p.Slug == "mono");
    foreach (var id in new[] { "connector", "forgified-fabric-api", "sodium", "iris", "distanthorizons" })
    {
        try { Console.WriteLine($"{id}: " + string.Join(", ", await ModBrowser.AddAsync(pack, id))); }
        catch (Exception e) { Console.WriteLine($"{id}: FAILED {e.Message}"); }
        pack = Packs.ListInstalled().First(p => p.Slug == "mono");
    }
    foreach (var mod in ModBrowser.ListMods(pack)) Console.WriteLine("  " + mod.Path);

    var prism = Launchers.Detect().First(l => l.Kind == LauncherKind.Prism);
    var inst = await Launchers.CreateMmcInstanceAsync(prism, pack);
    Console.WriteLine($"prism instance: {inst.GameDir}");
    Console.WriteLine("  client mods: " + string.Join(", ", Directory.GetFiles(Path.Combine(inst.GameDir, "mods")).Select(Path.GetFileName)));

    var host = new MinecraftServer();
    var done = new TaskCompletionSource<bool>();
    host.LogLine += l => { if (l.Contains("Done (") || l.Contains("ERROR") || l.Contains("Exception")) Console.WriteLine("  srv: " + l); if (l.Contains("Done (")) done.TrySetResult(true); };
    host.Exited += (code, _) => done.TrySetResult(false);
    await host.StartAsync("mono", 4096);
    var ok = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(12))) == done.Task && done.Task.Result;
    Console.WriteLine("server started: " + ok);
    await host.StopAsync();
    return ok ? 0 : 1;
}

if (args.Length >= 2 && args[0] == "newpack")
{
    // Real end-to-end New pack: NeoForge 1.21.1 + the starter set, in the given data folder.
    Paths.Data = args[1];
    Paths.Packs = Path.Combine(args[1], "packs");
    Directory.CreateDirectory(Paths.Packs);
    var (plan, error) = await PackCreator.CheckAsync(new NewPackRequest(args.Length >= 3 ? args[2] : "New pack test", null, null, null, true, null));
    if (plan is null) { Console.WriteLine("refused: " + error); return 1; }
    Console.WriteLine($"plan: {plan.Slug} {plan.Loader} {plan.LoaderVersion} mc {plan.McVersion} starter {plan.Starter}");
    PackCreator.Reserve(plan);
    var meta = await PackCreator.CreateAsync(plan, p => { if (p.Pct is null or 100) Console.WriteLine($"  {p.Stage} {p.Detail}"); }, "Tester");
    var pack = Packs.ListInstalled().First(p => p.Slug == plan.Slug);
    Console.WriteLine($"listed: {pack.Title} ready={pack.Ready} source={meta.Source} modrinth={meta.ModrinthProject ?? "none"} launch={meta.Launch?.Kind}:{meta.Launch?.Base ?? meta.Launch?.Jar}");
    var mods = ModBrowser.ListMods(pack);
    await ModBrowser.DescribeAsync(pack, mods);
    foreach (var m in mods) Console.WriteLine($"  {m.Path} -> {m.Title}{(m.ClientOnly ? " (client only)" : "")}");
    Console.WriteLine($"mods: {mods.Count}, loaders: {string.Join(",", ModBrowser.LoadersFor(pack))}");
    Console.WriteLine("last change: " + ModBrowser.ReadChanges(pack.Dir).LastChange);
    Console.WriteLine("snapshots: " + History.ListModSnapshots(pack.Dir).Count);
    Console.WriteLine("icon: " + (PackCreator.IconDataUrl(pack.Dir)?.Length ?? 0) + " chars");
    var game = Path.Combine(tmp, "newpack-game");
    await ClientPack.InstallIntoAsync(pack, game);
    Console.WriteLine("client mods: " + string.Join(", ", Directory.GetFiles(Path.Combine(game, "mods")).Select(Path.GetFileName)));
    Console.WriteLine("shared files: " + Directory.GetFiles(pack.Dir, "*", SearchOption.AllDirectories).Count(f => !PackSync.IsPersonal(Path.GetRelativePath(pack.Dir, f))));
    var five = new[] { "Sinytra Connector", "Forgified Fabric API", "Sodium", "Iris", "Distant Horizons" };
    var missing = five.Where(t => !mods.Any(m => m.Title.StartsWith(t))).ToList();
    Console.WriteLine(missing.Count == 0 ? "all five starter mods in" : "MISSING: " + string.Join(", ", missing));
    return missing.Count == 0 && mods.Count >= 5 && pack.Ready ? 0 : 1;
}

if (args.Length >= 1 && args[0] == "versions")
{
    foreach (var (l, mc) in new[] { ("neoforge", "1.21.1"), ("fabric", "1.21.1"), ("forge", "1.20.1"), ("quilt", "1.20.1") })
    {
        var vs = await Packs.LoaderVersionsAsync(new PackMeta { Loader = l, McVersion = mc });
        Console.WriteLine($"{l} {mc}: {vs.Count} versions, newest {string.Join(", ", vs.Take(3))}");
    }
    return 0;
}

if (args.Length >= 1 && args[0] == "appinfo")
{
    // Ask the running app (on this PC) for its build, then download its exe like a friend would.
    using (var c = new System.Net.Sockets.TcpClient())
    {
        await c.ConnectAsync("127.0.0.1", PackSync.Port);
        var s = c.GetStream();
        await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"type\":\"APP_INFO\"}\n"));
        Console.WriteLine("info: " + await Handoff.ReadLineAsync(s, 4096, TimeSpan.FromSeconds(5)));
    }
    using (var c = new System.Net.Sockets.TcpClient())
    {
        await c.ConnectAsync("127.0.0.1", PackSync.Port);
        var s = c.GetStream();
        await s.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"type\":\"GET_APP\"}\n"));
        var (line, rest) = (await PackSync.ReadHeaderAsync(s, TimeSpan.FromSeconds(10), CancellationToken.None))!.Value;
        var size = System.Text.Json.Nodes.JsonNode.Parse(line)!["sizeBytes"]!.GetValue<long>();
        var ms = new MemoryStream(); ms.Write(rest);
        await s.CopyToAsync(ms);
        var b = ms.ToArray();
        Console.WriteLine($"exe: header says {size}, got {b.Length}, starts MZ: {b.Length > 1 && b[0] == 'M' && b[1] == 'Z'}");
    }
    return 0;
}

if (args.Length >= 1 && args[0] == "mods")
{
    // Real Modrinth check: list, add and remove mods in a NeoForge 1.21.1 pack with Connector.
    var dir = Path.Combine(Paths.Packs, "modtest");
    Directory.CreateDirectory(Path.Combine(dir, "mods"));
    var meta = new PackMeta { Slug = "modtest", Title = "Mod test", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" };
    File.WriteAllText(Path.Combine(dir, "pack-meta.json"), System.Text.Json.JsonSerializer.Serialize(meta, Http.JsonOpts));
    File.WriteAllText(Path.Combine(dir, "mods", "connector-2.0.0-beta.jar"), "x");
    var pack = Packs.ListInstalled().First(p => p.Slug == "modtest");
    Console.WriteLine("loaders: " + string.Join(",", ModBrowser.LoadersFor(pack)));
    var popular = await ModBrowser.SearchAsync(pack, "");
    Console.WriteLine($"popular: {popular.Count} e.g. {string.Join(", ", popular.Take(5).Select(h => h.Title))}");
    var hits = await ModBrowser.SearchAsync(pack, "xaero's minimap");
    var mm = hits.First();
    Console.WriteLine($"search: {mm.Title} client={mm.ClientSide} server={mm.ServerSide}");
    var added = await ModBrowser.AddAsync(pack, mm.ProjectId);
    Console.WriteLine("added: " + string.Join(", ", added));
    var jei = (await ModBrowser.SearchAsync(pack, "jei")).First();
    Console.WriteLine("added: " + string.Join(", ", await ModBrowser.AddAsync(pack, jei.ProjectId)));
    var list = ModBrowser.ListMods(pack);
    await ModBrowser.DescribeAsync(pack, list);
    foreach (var m in list) Console.WriteLine($"  {m.Path} -> {m.Title} {(m.ClientOnly ? "(client only)" : "")}");
    var newMeta = Packs.ReadMeta(dir)!;
    Console.WriteLine($"revision bumped: {newMeta.InstalledAt != "2026-01-01T00:00:00Z"}");
    pack = Packs.ListInstalled().First(p => p.Slug == "modtest");
    var game = Path.Combine(tmp, "modgame");
    await ClientPack.InstallIntoAsync(pack, game);
    Console.WriteLine("client mods: " + string.Join(", ", Directory.GetFiles(Path.Combine(game, "mods")).Select(Path.GetFileName)));
    ModBrowser.Remove(pack, list.First(m => m.Title.StartsWith("Just Enough")));
    await ClientPack.InstallIntoAsync(Packs.ListInstalled().First(p => p.Slug == "modtest"), game);
    Console.WriteLine("after remove: " + string.Join(", ", Directory.GetFiles(Path.Combine(game, "mods")).Select(Path.GetFileName)));
    return 0;
}

// Pack sharing never sends or replaces personal files
Check("personal: world", PackSync.IsPersonal("world/level.dat"));
Check("personal: world.previous", PackSync.IsPersonal("world.previous"));
Check("personal: server.properties", PackSync.IsPersonal("server.properties"));
Check("personal: logs", PackSync.IsPersonal("logs/latest.log"));
Check("not personal: mods", !PackSync.IsPersonal("mods/create.jar"));
Check("not personal: config", !PackSync.IsPersonal("config/world-gen.toml"));

// Java versions
Check("java 1.16.5 → 8", Deps.RequiredJavaFor("1.16.5") == 8);
Check("java 1.18.2 → 17", Deps.RequiredJavaFor("1.18.2") == 17);
Check("java 1.20.4 → 17", Deps.RequiredJavaFor("1.20.4") == 17);
Check("java 1.20.5 → 21", Deps.RequiredJavaFor("1.20.5") == 21);
Check("java 1.21.1 → 21", Deps.RequiredJavaFor("1.21.1") == 21);
Check("java 26.1 → 25", Deps.RequiredJavaFor("26.1") == 25);
Check("parse openjdk 21", Deps.ParseJavaMajor("openjdk version \"21.0.4\" 2024-07-16") == 21);
Check("parse java 1.8", Deps.ParseJavaMajor("java version \"1.8.0_421\"") == 8);
Check("parse nonsense", Deps.ParseJavaMajor("nonsense") is null);

// Paths and peers
Check("safeJoin keeps normal paths", SafePath.SafeJoin(tmp, "mods/a.jar").StartsWith(tmp));
Check("safeJoin refuses ../", Throws(() => SafePath.SafeJoin(tmp, "../evil.txt")));
Check("safeJoin refuses absolute", Throws(() => SafePath.SafeJoin(tmp, "C:/Windows/evil.txt")));
Check("safeJoin refuses root", Throws(() => SafePath.SafeJoin(tmp, ".")));
Check("slug ok", SafePath.IsSafeSlug("all-the-mods-10"));
Check("slug refuses ../", !SafePath.IsSafeSlug("../x"));
Check("tailscale ip trusted", SafePath.IsTrustedPeer("100.101.102.103"));
Check("mapped tailscale ip trusted", SafePath.IsTrustedPeer("::ffff:100.64.1.2"));
Check("loopback trusted", SafePath.IsTrustedPeer("127.0.0.1"));
Check("LAN ip refused", !SafePath.IsTrustedPeer("192.168.1.5"));
Check("100.128 refused", !SafePath.IsTrustedPeer("100.128.0.1"));

// Joining a friend's network
Check("owner: personal tailnet", Tailscale.LooksLikeOwner(new TailscaleStatus(true, true, "100.1.1.1", "pc", "bob@gmail.com", "bob@gmail.com")));
Check("friend on someone else's tailnet", !Tailscale.LooksLikeOwner(new TailscaleStatus(true, true, "100.1.1.2", "pc", "logan@gmail.com", "bob@gmail.com")));
Check("company tailnet counts as owner", Tailscale.LooksLikeOwner(new TailscaleStatus(true, true, null, null, "a@example.com", "example.com")));
Check("unknown tailnet counts as owner", Tailscale.LooksLikeOwner(new TailscaleStatus(true, true, null, null, "a@example.com", null)));
Check("status json parsed", Tailscale.ParseStatus("{\"Self\":{\"UserID\":1}}")?["Self"] is not null);
Check("status json after a warning line", Tailscale.ParseStatus("Warning: client version != tailscaled version\n{\"Self\":{}}")?["Self"] is not null);
Check("status not json reads as none", Tailscale.ParseStatus("failed to connect to local tailscaled; it doesn't appear to be running") is null);
Check("status broken json reads as none", Tailscale.ParseStatus("oops {not json") is null && Tailscale.ParseStatus("") is null && Tailscale.ParseStatus(null) is null);
{
    var peers = new List<Peer> { new("logan-pc", "100.90.1.2", true, "windows", "logan-pc.tail1234.ts.net") };
    Check("match peer by ip", Tailscale.MatchPeer("100.90.1.2", peers) is not null);
    Check("match peer by name", Tailscale.MatchPeer("LOGAN-PC", peers) is not null);
    Check("match peer by magicdns", Tailscale.MatchPeer("logan-pc.tail1234.ts.net.", peers) is not null);
    Check("no match for stranger", Tailscale.MatchPeer("other", peers) is null);
    Check("add by tailscale ip", AppCore.ResolveFriendAsync(" 100.90.1.3 ").Result == "100.90.1.3");
    Check("add by LAN ip refused", AppCore.ResolveFriendAsync("192.168.1.5").Result is null);
    Check("add by loopback refused", AppCore.ResolveFriendAsync("127.0.0.1").Result is null);
    Check("add by odd name refused", AppCore.ResolveFriendAsync("a b/../c").Result is null);
}

// Join codes
{
    const string k = Fake.Ts + "auth-kAbCdEf1234CNTRL-0123456789abcdefABCDEF";
    var msg = TailscaleInvites.JoinMessage(k, "https://praeco.site/download/MCserver-0.9.4.exe");
    Check("join code found in the whole message", TailscaleInvites.ParseJoinCode(msg) == k);
    Check("join code with prefix", TailscaleInvites.ParseJoinCode("hey mcserver-join:" + k + " thanks") == k);
    Check("bare join code", TailscaleInvites.ParseJoinCode(k) == k);
    Check("no code in junk", TailscaleInvites.ParseJoinCode("join my server at 100.1.2.3!") is null);
    Check("no code in empty", TailscaleInvites.ParseJoinCode("") is null && TailscaleInvites.ParseJoinCode(null) is null);
    Check("api key is not a join code", TailscaleInvites.ParseJoinCode(Fake.Ts + "api-kAbCdEf1234CNTRL-0123456789") is null);
    Check("too short refused", TailscaleInvites.ParseJoinCode(Fake.Ts + "auth-abc") is null);
    Check("glued to other text refused", TailscaleInvites.ParseJoinCode("x" + Fake.Ts + "auth-kAbCdEf1234CNTRL-0123") is null);
    Check("odd characters end the code", TailscaleInvites.ParseJoinCode(Fake.Ts + "auth-kAbCdEf1234CNTRL;rm -rf") == Fake.Ts + "auth-kAbCdEf1234CNTRL");
    Check("key regex", TailscaleInvites.IsAuthKey(k) && !TailscaleInvites.IsAuthKey(k + " ") && !TailscaleInvites.IsAuthKey(Fake.Ts + "auth-" + new string('a', 201)));
    Check("code id is a short hash, not the key", TailscaleInvites.CodeId(k).Length == 16 && !k.Contains(TailscaleInvites.CodeId(k)));
}

// Packs
Check("neoforge 21.1.77 → 1.21.1", Packs.McVersionFromNeoForge("21.1.77") == "1.21.1");
Check("neoforge 21.0.1 → 1.21", Packs.McVersionFromNeoForge("21.0.1") == "1.21");
Check("slugify", Packs.Slugify("All the Mods 10 - 2.38") == "all-the-mods-10-2-38");

ZipArchive MakeZip(Dictionary<string, string> files)
{
    var ms = new MemoryStream();
    using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        foreach (var (n, c) in files) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(c); }
    ms.Position = 0;
    return new ZipArchive(ms, ZipArchiveMode.Read);
}

var atm = Packs.InspectServerPack(MakeZip(new()
{
    ["Server-Files-2.38/mods/a.jar"] = "x",
    ["Server-Files-2.38/startserver.bat"] = "set NEOFORGE_VERSION=21.1.77\n",
    ["Server-Files-2.38/user_jvm_args.txt"] = "# comment\n-Xmx10G\n",
}));
Check("server pack: loader", atm.Loader == "neoforge" && atm.LoaderVersion == "21.1.77");
Check("server pack: mc version", atm.McVersion == "1.21.1");
Check("server pack: memory", atm.MemoryMb == 10240);
Check("server pack: prefix", atm.Prefix == "Server-Files-2.38/");
var forge = Packs.InspectServerPack(MakeZip(new() { ["mods/a.jar"] = "x", ["forge-1.20.1-47.2.0-installer.jar"] = "x" }));
Check("forge pack", forge.Loader == "forge" && forge.McVersion == "1.20.1" && forge.LoaderVersion == "47.2.0");
Check("modrinth zip refused", Throws(() => Packs.InspectServerPack(MakeZip(new() { ["modrinth.index.json"] = "{}", ["mods/a.jar"] = "x" }))));
Check("client zip refused", Throws(() => Packs.InspectServerPack(MakeZip(new() { ["config/a.txt"] = "x" }))));

var fab = Packs.InspectServerPack(MakeZip(new() { ["mods/a.jar"] = "x", ["fabric-server-mc.1.21.1-loader.0.16.5-launcher.1.0.1.jar"] = "x" }));
Check("fabric server pack", fab.Loader == "fabric" && fab.McVersion == "1.21.1" && fab.LoaderVersion == "0.16.5" && fab.LaunchJar is not null);
var quilt = Packs.InspectServerPack(MakeZip(new() { ["mods/a.jar"] = "x", ["quilt-server-launch.jar"] = "x", ["start.sh"] = "MINECRAFT_VERSION=1.20.1\n" }));
Check("quilt server pack", quilt.Loader == "quilt" && quilt.LaunchJar == "quilt-server-launch.jar");

// Our own mod jar is picked by loader and version
Check("own mod: neoforge", ClientPack.OwnModJar(new PackMeta { Loader = "neoforge", McVersion = "1.21.1" })?.name == "mono-neoforge-1.21.1.jar");
Check("own mod: quilt gets fabric", ClientPack.OwnModJar(new PackMeta { Loader = "quilt", McVersion = "1.21.1" })?.name == "mono-fabric-1.21.1.jar");
Check("own mod: other versions skipped", ClientPack.OwnModJar(new PackMeta { Loader = "forge", McVersion = "1.20.1" }) is null);
{
    var md = Path.Combine(tmp, "ownmods");
    Directory.CreateDirectory(md);
    File.WriteAllText(Path.Combine(md, "mcserverlink-neoforge-1.21.1-0.1.0.jar"), "old");
    ClientPack.PlaceOwnMod(md, new PackMeta { Loader = "neoforge", McVersion = "1.21.1" });
    Check("own mod: old link jar replaced", File.Exists(Path.Combine(md, "mono-neoforge-1.21.1.jar")) && !File.Exists(Path.Combine(md, "mcserverlink-neoforge-1.21.1-0.1.0.jar")));
}

// Launcher version ids
Check("version id fabric", Launchers.ParseVersionId("fabric-loader-0.16.5-1.21.1") == ("1.21.1", "fabric", "0.16.5"));
Check("version id quilt", Launchers.ParseVersionId("quilt-loader-0.26.4-1.20.1") == ("1.20.1", "quilt", "0.26.4"));
Check("version id forge", Launchers.ParseVersionId("1.20.1-forge-47.2.0") == ("1.20.1", "forge", "47.2.0"));
Check("version id neoforge", Launchers.ParseVersionId("neoforge-21.1.77") == ("1.21.1", "neoforge", "21.1.77"));
Check("version id vanilla", Launchers.ParseVersionId("1.21.1") == ("1.21.1", "vanilla", null));

// Putting a server pack's mods into a launcher's game folder
{
    var pdir = Path.Combine(Paths.Packs, "cp");
    Directory.CreateDirectory(Path.Combine(pdir, "mods"));
    Directory.CreateDirectory(Path.Combine(pdir, "config"));
    Directory.CreateDirectory(Path.Combine(pdir, "world"));
    File.WriteAllText(Path.Combine(pdir, "mods", "create.jar"), "c");
    File.WriteAllText(Path.Combine(pdir, "config", "create.toml"), "t");
    var meta = new PackMeta { Slug = "cp", Title = "CP", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" };
    var pack = new InstalledPack("cp", pdir, true, meta);
    var game = Path.Combine(tmp, "game");
    Directory.CreateDirectory(Path.Combine(game, "mods"));
    File.WriteAllText(Path.Combine(game, "mods", "mine.jar"), "m");
    await ClientPack.InstallIntoAsync(pack, game);
    Check("client: mods copied", File.Exists(Path.Combine(game, "mods", "create.jar")));
    Check("client: config copied", File.Exists(Path.Combine(game, "config", "create.toml")));
    Check("client: world not copied", !Directory.Exists(Path.Combine(game, "world")));
    Check("client: old mods backed up", File.Exists(Path.Combine(game, "mods.before-mcserver", "mine.jar")) && !File.Exists(Path.Combine(game, "mods", "mine.jar")));
    Check("client: marker", ClientPack.ReadMarker(game)?.slug == "cp");
    File.Delete(Path.Combine(pdir, "mods", "create.jar"));
    File.WriteAllText(Path.Combine(pdir, "mods", "create-6.jar"), "c6");
    await ClientPack.InstallIntoAsync(pack, game);
    Check("client: resync drops removed mod", !File.Exists(Path.Combine(game, "mods", "create.jar")) && File.Exists(Path.Combine(game, "mods", "create-6.jar")));
    Check("client: backup kept from first time", File.Exists(Path.Combine(game, "mods.before-mcserver", "mine.jar")));

    // A Prism instance
    var prism = Path.Combine(tmp, "prism");
    Directory.CreateDirectory(Path.Combine(prism, "instances"));
    var li = new LauncherInfo(LauncherKind.Prism, "Prism", prism, new(), true);
    var made = await Launchers.CreateMmcInstanceAsync(li, pack);
    var instDir = Path.Combine(prism, "instances", "CP");
    var mmc = File.ReadAllText(Path.Combine(instDir, "mmc-pack.json"));
    Check("prism: neoforge component", mmc.Contains("net.neoforged") && mmc.Contains("21.1.77") && mmc.Contains("1.21.1"));
    Check("prism: mods in place", File.Exists(Path.Combine(made.GameDir, "mods", "create-6.jar")));
    var listed = (List<LauncherInstance>)typeof(Launchers).GetMethod("MmcInstances", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .Invoke(null, new object[] { LauncherKind.Prism, Path.Combine(prism, "instances") })!;
    Check("prism: instance detected", listed.Count == 1 && listed[0].Loader == "neoforge" && listed[0].McVersion == "1.21.1" && listed[0].Linked?.slug == "cp");
}

Check("zip-slip refused", Throws(() => SafePath.SafeExtract(MakeZip(new() { ["../evil.txt"] = "x" }), Path.Combine(tmp, "x"))));
Check("zip-slip left nothing", !File.Exists(Path.Combine(tmp, "evil.txt")));

// Updates
Check("0.7.0 newer than 0.6.0", AppCore.IsNewer("v0.7.0", "0.6.0"));
Check("0.6.0 not newer than 0.7.0", !AppCore.IsNewer("v0.6.0", "0.7.0"));

// Handoff + world sync, C# to C#, over loopback.
// Skipped (and said so) when a real MCserver on this PC already holds the coordination port.
static bool PortFree(int port) { try { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Any, port); l.Server.DualMode = true; l.Start(); l.Stop(); return true; } catch { return false; } }
if (!PortFree(Handoff.CoordPort) || !PortFree(WorldSync.Port))
    Console.WriteLine($"SKIP handoff/world sync over loopback: port {Handoff.CoordPort} or {WorldSync.Port} is in use (MCserver running?)");
else
{
    var h1 = new Handoff();
    var ws1 = new WorldSync();
    var receivedSlug = "";
    ws1.Received += s => receivedSlug = s;
    h1.IncomingHandoff = msg =>
    {
        ws1.ExpectWorld((string)msg["remoteIp"]!, (string)msg["packSlug"]!);
        return Task.FromResult((true, new System.Text.Json.Nodes.JsonObject { ["worldSyncPort"] = WorldSync.Port }));
    };
    h1.PresenceProvider = ip => new() { ["mcName"] = "Steve", ["asker"] = ip };
    h1.Start();
    ws1.StartReceiver();

    var pres = await Handoff.SendAsync("127.0.0.1", new() { ["type"] = "PRESENCE" });
    Check("presence answers", (string?)pres?["mcName"] == "Steve");
    Check("presence knows who asked", (string?)pres?["asker"] == "127.0.0.1");
    var who = await Handoff.SendAsync("127.0.0.1", new() { ["type"] = "WHO_IS_HOST" });
    Check("who is host: nobody", (bool?)who?["isHost"] == false);

    var packWorld = Path.Combine(Paths.Packs, "loop", "world");
    Directory.CreateDirectory(packWorld);
    File.WriteAllText(Path.Combine(packWorld, "level.dat"), "v1");
    var refusedUnasked = Throws(() => ws1.SendToAsync("127.0.0.1", "loop").GetAwaiter().GetResult());
    Check("unrequested world refused", refusedUnasked);
    var ack = await h1.RequestHandoffAsync("127.0.0.1", "loop", "me", "100.64.9.9");
    Check("handoff accepted", (bool?)ack?["accepted"] == true);
    File.WriteAllText(Path.Combine(packWorld, "level.dat"), "v2");
    await ws1.SendToAsync("127.0.0.1", "loop");
    await Task.Delay(300);
    Check("world received", receivedSlug == "loop");
    Check("world contents arrived", File.ReadAllText(Path.Combine(packWorld, "level.dat")) == "v2");
    Check("old world kept", Directory.Exists(Path.Combine(Paths.Packs, "loop", "world.previous")));
    h1.Stop(); ws1.StopReceiver();
}

// Join/leave tracking
var srv = new MinecraftServer();
var handle = typeof(MinecraftServer).GetMethod("HandleLine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
handle.Invoke(srv, new object[] { "[12:00:00] [Server thread/INFO]: Alex joined the game" });
handle.Invoke(srv, new object[] { "[12:00:01] [Server thread/INFO] [minecraft/MinecraftServer]: Bob joined the game" });
handle.Invoke(srv, new object[] { "[12:00:02] [Server thread/INFO]: <Alex> Eve joined the game" });
handle.Invoke(srv, new object[] { "[12:00:03] [Server thread/INFO]: Alex left the game" });
Check("players tracked", string.Join(",", srv.Players) == "Bob");

Check("describe game", MinecraftClient.DescribeGame("Minecraft* 1.21.1 - Multiplayer (3rd-party Server)") == "Minecraft 1.21.1 · Multiplayer");

// LocalLink v2 (FM): routed to the hook with the query parsed, same safety rules as v1.
static bool LoopbackFree(int port) { try { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port); l.Start(); l.Stop(); return true; } catch { return false; } }
if (!LoopbackFree(LocalLink.Port))
{
    // A real MCserver holds the port: test on a spare one (the Host check follows the port).
    Console.WriteLine($"note: port {LocalLink.Port} is in use (MCserver running?), testing LocalLink on 25683");
    LocalLink.Port = 25683;
}
if (!LoopbackFree(LocalLink.Port))
    Console.WriteLine($"SKIP LocalLink over loopback: port {LocalLink.Port} is in use");
else
{
    var core = new AppCore();
    var link = new LocalLink(core, (_, _, _) => { });
    LocalLink.V2 = (m, p, q, b) => Task.FromResult((200, new System.Text.Json.Nodes.JsonObject
    {
        ["ok"] = true, ["m"] = m, ["p"] = p, ["pack"] = q.GetValueOrDefault("pack"), ["x"] = (string?)b["x"],
    }));
    link.Start();
    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{LocalLink.Port}") };
    async Task<(int code, System.Text.Json.Nodes.JsonNode? body)> Send(string method, string path, string? json = null, bool tag = true, string? origin = null)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (json is not null) req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        if (tag) req.Headers.Add("X-MCserver-Link", "1");
        if (origin is not null) req.Headers.Add("Origin", origin);
        var r = await http.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, System.Text.Json.Nodes.JsonNode.Parse(text));
    }
    var g = await Send("GET", "/v2/mods?pack=mono%20pack", tag: false);
    Check("v2 GET reaches the hook", g.code == 200 && (string?)g.body?["p"] == "/v2/mods");
    Check("v2 query parsed", (string?)g.body?["pack"] == "mono pack");
    var post = await Send("POST", "/v2/fm/hello", "{\"x\":\"y\"}");
    Check("v2 POST with the link header works", post.code == 200 && (string?)post.body?["x"] == "y");
    Check("v2 POST without the link header is 403", (await Send("POST", "/v2/fm/hello", "{}", tag: false)).code == 403);
    Check("v2 with an Origin header is refused", (await Send("POST", "/v2/quit", "{}", origin: "https://evil.example")).code == 403);
    Check("v2 GET with an Origin header is refused", (await Send("GET", "/v2/status", tag: false, origin: "https://evil.example")).code == 403);
    Check("v2 bad json is 400", (await Send("POST", "/v2/settings", "{nope")).code == 400);
    var v1 = await Send("GET", "/v1/status?x=1", tag: false);
    Check("v1 status still answers", v1.code == 200 && (string?)v1.body?["app"] == "MCserver");
    Check("v1 POST without the link header is still 403", (await Send("POST", "/v1/host", "{}", tag: false)).code == 403);
    Check("v1 unknown route still 404", (await Send("POST", "/v1/nope", "{}")).code == 404);
    Check("v1 host still answers (nobody hosting)", (await Send("POST", "/v1/host", "{}")) is { code: 200 } h1r && h1r.body?["ok"] is not null);

    // New pack: create needs the link header like every POST; it may carry an icon (bigger body).
    Check("v2 create without the link header is 403", (await Send("POST", "/v2/packs/create", "{\"title\":\"x\"}", tag: false)).code == 403);
    var bigIcon = "data:image/png;base64," + new string('A', 600_000);
    var cr = await Send("POST", "/v2/packs/create", $"{{\"title\":\"Big\",\"x\":\"y\",\"icon\":\"{bigIcon}\"}}");
    Check("v2 create takes a body with a 512 KB icon", cr.code == 200 && (string?)cr.body?["p"] == "/v2/packs/create" && (string?)cr.body?["x"] == "y");
    Check("other routes still refuse big bodies", Throws(() => Send("POST", "/v2/settings", $"{{\"x\":\"{bigIcon}\"}}").GetAwaiter().GetResult()));
    var opt = await Send("GET", "/v2/packs/new/options?mc=1.21.1&loader=neoforge", tag: false);
    Check("v2 options GET reaches the hook with its query", opt.code == 200 && (string?)opt.body?["p"] == "/v2/packs/new/options");
    LocalLink.V2 = null;
    Check("v2 without a hook is 404", (await Send("GET", "/v2/status", tag: false)).code == 404);
    link.Stop();
}

// FM's theme: colour maths, and applying it to the window's brushes (light themes switch to Light).
{
    var c = MCserver.UI.FmLook.Parse("#0b1220")!.Value;
    Check("fm colour parse", c.R == 0x0b && c.G == 0x12 && c.B == 0x20);
    Check("fm short colour parse", MCserver.UI.FmLook.Parse("#fff") is { R: 255, G: 255, B: 255 });
    Check("fm bad colour ignored", MCserver.UI.FmLook.Parse("red") is null && MCserver.UI.FmLook.Parse("#12345") is null);
    var mixed = MCserver.UI.FmLook.Mix(System.Windows.Media.Colors.Black, System.Windows.Media.Colors.White, 0.5);
    Check("fm mix", mixed.R is 127 or 128);
    Check("fm luminance", MCserver.UI.FmLook.Luminance(System.Windows.Media.Colors.White) > 0.99 && MCserver.UI.FmLook.Luminance(c) < 0.1);

    string? themeResult = null;
    var sta = new Thread(() =>
    {
        try
        {
            var app = new System.Windows.Application();
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            var st = new Settings { MatchFm = true, FmTheme = new FmTheme { Bg = "#0b1220", Text = "#e6edf7", Accent = "#2dd4bf", Corners = 6 } };
            MCserver.UI.FmLook.Apply(st);
            var panel = ((System.Windows.Media.SolidColorBrush)app.Resources["PanelBrush"]).Color;
            var grass = ((System.Windows.Media.SolidColorBrush)app.Resources["GrassBrush"]).Color;
            var corner = (System.Windows.CornerRadius)app.Resources["CardCorner"];
            var dark = panel == c && grass == MCserver.UI.FmLook.Parse("#2dd4bf") && corner.TopLeft == 6 && !MCserver.UI.FmLook.IsLight;
            st.FmTheme = new FmTheme { Bg = "#f5f5f0", Text = "#1a1a1a", Accent = "#1a1a1a" };
            MCserver.UI.FmLook.Apply(st);
            var light = MCserver.UI.FmLook.IsLight && Wpf.Ui.Appearance.ApplicationThemeManager.GetAppTheme() == Wpf.Ui.Appearance.ApplicationTheme.Light;
            var greenFallback = ((System.Windows.Media.SolidColorBrush)app.Resources["GrassBrush"]).Color == System.Windows.Media.Color.FromRgb(0x6C, 0xCB, 0x5F);
            st.MatchFm = false;
            MCserver.UI.FmLook.Apply(st);
            var back = ((System.Windows.Media.SolidColorBrush)app.Resources["PanelBrush"]).Color == System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x19) && !MCserver.UI.FmLook.IsLight;
            // 0.9.12: night and day (MCserver's own look, FM's off).
            st.Look = "day";
            MCserver.UI.FmLook.Apply(st);
            var day = MCserver.UI.FmLook.IsLight && app.Resources["SkyBrush"] is System.Windows.Media.LinearGradientBrush
                && ((System.Windows.Media.SolidColorBrush)app.Resources["PanelBrush"]).Color == System.Windows.Media.Color.FromArgb(0xB8, 0xF4, 0xF5, 0xF7)
                && app.Resources["BackdropBrush"] is System.Windows.Media.LinearGradientBrush;
            // 0.9.20: by day the primary buttons are the blue again, with text that reads on it, also
            // after a dark FM theme set a green accent first; buttons that can't be pressed stay readable.
            System.Windows.Media.Color Col(string key) => ((System.Windows.Media.SolidColorBrush)app.Resources[key]).Color;
            var blueFill = Col("AccentButtonBackground");
            var blueText = Col("AccentButtonForeground");
            var dayBlue = blueFill == MCserver.UI.FmLook.ButtonBlue
                && MCserver.UI.FmLook.Contrast(blueFill, blueText) >= 4.5
                && MCserver.UI.FmLook.Contrast(Col("AccentButtonBackgroundPointerOver"), Col("AccentButtonForegroundPointerOver")) >= 4.5
                && MCserver.UI.FmLook.Contrast(Col("AccentButtonBackgroundPressed"), Col("AccentButtonForegroundPressed")) >= 4.5
                && MCserver.UI.FmLook.Contrast(Col("ButtonBackgroundDisabled"), Col("ButtonForegroundDisabled")) >= 4.5
                && ((System.Windows.Media.SolidColorBrush)app.Resources["GrassBrush"]).Color == System.Windows.Media.Color.FromRgb(0x3A, 0x9A, 0x45);
            st.Look = "auto";
            MCserver.UI.FmLook.Now = () => new DateTime(2026, 12, 10, 3, 0, 0);
            MCserver.UI.FmLook.Apply(st);
            var autoNight = !MCserver.UI.FmLook.IsLight && app.Resources["SkyBrush"] is System.Windows.Media.RadialGradientBrush;
            MCserver.UI.FmLook.Now = () => new DateTime(2026, 12, 10, 13, 0, 0);
            MCserver.UI.FmLook.Apply(st);
            var autoDay = MCserver.UI.FmLook.IsLight && MCserver.UI.FmLook.FollowsClock(st);
            st.MatchFm = true;
            var fmWins = !MCserver.UI.FmLook.FollowsClock(st);
            MCserver.UI.FmLook.Now = () => DateTime.Now;
            // Night: the buttons' text reads on whatever accent they have; day's disabled colours are gone.
            st.MatchFm = false; st.Look = "night";
            MCserver.UI.FmLook.Apply(st);
            // (Contains also looks in WPF-UI's merged dictionaries; only MCserver's own keys count here.)
            bool Own(string key) => app.Resources.Keys.Cast<object>().Any(k => Equals(k, key));
            var nightOk = !MCserver.UI.FmLook.IsLight && !Own("ButtonForegroundDisabled")
                && (!Own("AccentButtonBackground")
                    || MCserver.UI.FmLook.Contrast(Col("AccentButtonBackground"), Col("AccentButtonForeground")) >= 4.5);
            // 0.9.28: night is cleaner and less bright: quiet control colours with one flat edge, soft white text,
            // thin faint card edges, and primary buttons a calmer shade with white text (hover too).
            var nightQuiet = MCserver.UI.FmLook.NightControlKeys.All(Own)
                && app.Resources["ControlElevationBorderBrush"] is System.Windows.Media.SolidColorBrush
                && Col("TextFillColorPrimaryBrush") == MCserver.UI.FmLook.NightInk
                && Col("LineBrush") == System.Windows.Media.Color.FromRgb(0x21, 0x23, 0x29)
                && MCserver.UI.FmLook.Luminance(Col("CardBrush")) < MCserver.UI.FmLook.Luminance(System.Windows.Media.Color.FromRgb(0x1D, 0x1F, 0x25))
                && (!Own("AccentButtonBackground")
                    || (Col("AccentButtonForeground") == System.Windows.Media.Colors.White
                        && MCserver.UI.FmLook.Contrast(Col("AccentButtonBackgroundPointerOver"), Col("AccentButtonForegroundPointerOver")) >= 4.5));
            var calm = MCserver.UI.FmLook.Calm(System.Windows.Media.Color.FromRgb(0x06, 0x93, 0xFF), System.Windows.Media.Color.FromRgb(0x0F, 0x10, 0x13));
            var calmOk = MCserver.UI.FmLook.Contrast(calm, System.Windows.Media.Colors.White) >= 5.2
                && MCserver.UI.FmLook.Luminance(calm) < MCserver.UI.FmLook.Luminance(System.Windows.Media.Color.FromRgb(0x06, 0x93, 0xFF));
            // ...and none of that stays on for day.
            st.Look = "day";
            MCserver.UI.FmLook.Apply(st);
            var dayClean = !MCserver.UI.FmLook.NightControlKeys.Any(Own) && Col("TextFillColorPrimaryBrush") != MCserver.UI.FmLook.NightInk
                && Col("AccentButtonBackground") == MCserver.UI.FmLook.ButtonBlue;
            // A light FM theme whose accent falls back to the bright green gets dark text on it, not white.
            st.MatchFm = true; st.FmTheme = new FmTheme { Bg = "#f5f5f0", Text = "#1a1a1a", Accent = "#1a1a1a" };
            MCserver.UI.FmLook.Apply(st);
            var fmLightOk = MCserver.UI.FmLook.Contrast(Col("AccentButtonBackground"), Col("AccentButtonForeground")) >= 4.5;
            themeResult = $"{dark}|{light}|{greenFallback}|{back}|{day}|{autoNight}|{autoDay}|{fmWins}|{dayBlue}|{nightOk}|{fmLightOk}|{nightQuiet && calmOk}|{dayClean}";
        }
        catch (Exception e) { themeResult = "error " + e.Message; }
    });
    sta.SetApartmentState(ApartmentState.STA);
    sta.Start(); sta.Join();
    var parts = (themeResult ?? "").Split('|');
    Check("fm dark theme sets the brushes and corners", parts.ElementAtOrDefault(0) == "True");
    Check("fm light theme switches to Light", parts.ElementAtOrDefault(1) == "True");
    Check("fm accent same as text falls back to green", parts.ElementAtOrDefault(2) == "True");
    Check("day look is light with a sky", parts.ElementAtOrDefault(4) == "True");
    Check("auto look is night at 3 AM", parts.ElementAtOrDefault(5) == "True");
    Check("auto look is day at 1 PM", parts.ElementAtOrDefault(6) == "True");
    Check("FM's theme wins over the clock", parts.ElementAtOrDefault(7) == "True");
    Check("match FM off goes back to MCserver's look", parts.ElementAtOrDefault(3) == "True");
    Check("day buttons are blue with readable text (hover, pressed, disabled too)", parts.ElementAtOrDefault(8) == "True");
    Check("night buttons have readable text", parts.ElementAtOrDefault(9) == "True");
    Check("light FM theme buttons have readable text", parts.ElementAtOrDefault(10) == "True");
    Check("night look is quiet: flat thin edges, soft white text, calmer buttons", parts.ElementAtOrDefault(11) == "True");
    Check("day look keeps none of the night look's control colours", parts.ElementAtOrDefault(12) == "True");
    if (themeResult?.StartsWith("error") == true) Console.WriteLine("  " + themeResult);
}

// New pack
{
    var o = await PackCreator.OptionsAsync(null, null);
    Check("new pack options: ok", (bool?)o["ok"] == true);
    Check("new pack options: defaults 1.21.1 / neoforge / 21.1.268", (string?)o["defaultMc"] == "1.21.1" && (string?)o["defaultLoader"] == "neoforge" && (string?)o["defaultLoaderVersion"] == "21.1.268");
    Check("new pack options: 1.21.1 listed", o["mcVersions"]!.AsArray().Any(v => (string?)v == "1.21.1"));
    Check("new pack options: four loaders", string.Join(",", o["loaders"]!.AsArray().Select(l => (string?)l!["id"])) == "neoforge,fabric,forge,quilt");
    Check("new pack options: starter set offered on NeoForge 1.21.1", (bool?)o["starterAvailable"] == true
        && string.Join(",", o["starter"]!.AsArray().Select(x => (string?)x!["title"])) == "Sinytra Connector,Sodium,Iris,Distant Horizons"
        && o["starter"]!.AsArray().All(x => ((string?)x!["id"])?.Length == 8));
    Check("new pack options: 21.1.268 in the list", o["loaderVersions"]!.AsArray().Any(v => (string?)v == "21.1.268"));
    var of = await PackCreator.OptionsAsync("1.21.1", "fabric");
    Check("new pack options: no starter set on Fabric", (bool?)of["starterAvailable"] == false && (string?)of["loader"] == "fabric");
    Check("new pack options: unknown loader refused", (bool?)(await PackCreator.OptionsAsync("1.21.1", "rift"))["ok"] == false);
    Check("new pack options: unknown version refused", (bool?)(await PackCreator.OptionsAsync("9.99.9", null))["ok"] == false);

    NewPackRequest R(string? title, string? mc = "1.21.1", string? loader = "neoforge", string? lv = null, bool starter = true, byte[]? icon = null) => new(title, mc, loader, lv, starter, icon);
    Check("new pack: empty title refused", (await PackCreator.CheckAsync(R(""))).error is { } e1 && e1.Contains("name"));
    Check("new pack: blank title refused", (await PackCreator.CheckAsync(R("   "))).plan is null);
    Check("new pack: no title refused", (await PackCreator.CheckAsync(R(null))).plan is null);
    Check("new pack: too long title refused", (await PackCreator.CheckAsync(R(new string('a', 80)))).plan is null);
    Check("new pack: control characters refused", (await PackCreator.CheckAsync(R("bad\u0001name"))).plan is null);

    var fd = Path.Combine(Paths.Packs, "friday-builds");
    Directory.CreateDirectory(fd);
    Packs.WriteMeta(fd, new PackMeta { Slug = "friday-builds", Title = "Friday Builds", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.268" });
    Check("new pack: duplicate title refused (any case)", (await PackCreator.CheckAsync(R("friday  BUILDS"))).error is { } e2 && e2.Contains("already"));
    var (plan, err) = await PackCreator.CheckAsync(R("Friday Builds!"));
    Check("new pack: slug made unique", plan?.Slug == "friday-builds-2");
    Check("new pack: defaults filled in", plan is { McVersion: "1.21.1", Loader: "neoforge", LoaderVersion: "21.1.268", Starter: true });
    Check("new pack: letter icon is a 128px PNG", plan is not null && PngSize(plan.IconPng) == (128, 128));
    var (evil, _) = await PackCreator.CheckAsync(R("../../Windows/System32"));
    Check("new pack: slug made safe", evil is not null && SafePath.IsSafeSlug(evil.Slug) && evil.Slug == "windows-system32");
    Check("new pack: odd title gets a fallback slug", PackCreator.UniqueSlug("✨✨") == "custom-pack");
    Check("new pack: unknown loader refused", (await PackCreator.CheckAsync(R("Loader test", loader: "rift"))).plan is null);
    Check("new pack: unknown loader version refused", (await PackCreator.CheckAsync(R("Loader test", lv: "99.9.9"))).plan is null);
    Check("new pack: unsafe loader version refused", (await PackCreator.CheckAsync(R("Loader test", lv: "../x"))).plan is null);
    Check("new pack: unknown Minecraft refused", (await PackCreator.CheckAsync(R("Loader test", mc: "1.99.9"))).plan is null);
    Check("new pack: starter only on NeoForge 1.21.1", (await PackCreator.CheckAsync(R("Fabric test", loader: "fabric"))).plan is { Starter: false, Loader: "fabric" } fp && fp.LoaderVersion.Length > 0);
    Check("new pack: starter off when asked", (await PackCreator.CheckAsync(R("Plain", starter: false))).plan is { Starter: false });

    Check("new pack: bad icon refused", (await PackCreator.CheckAsync(R("Icon test", icon: new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }))).error is { } e3 && e3.Contains("PNG"));
    var fakePng = new byte[600 * 1024]; fakePng[0] = 0x89; fakePng[1] = 0x50; fakePng[2] = 0x4E; fakePng[3] = 0x47;
    Check("new pack: icon over 512 KB refused", (await PackCreator.CheckAsync(R("Icon test", icon: fakePng))).error is { } e4 && e4.Contains("512"));
    var brokenPng = new byte[100]; brokenPng[0] = 0x89; brokenPng[1] = 0x50; brokenPng[2] = 0x4E; brokenPng[3] = 0x47;
    Check("new pack: broken PNG refused", (await PackCreator.CheckAsync(R("Icon test", icon: brokenPng))).plan is null);
    var wide = MakeTestPng(300, 200);
    var (ip, _) = await PackCreator.CheckAsync(R("Icon test", icon: wide));
    Check("new pack: icon cut square and scaled to 128", ip is not null && PngSize(ip.IconPng) == (128, 128));
    var url = "data:image/png;base64," + Convert.ToBase64String(wide);
    Check("new pack: data URL read", PackCreator.FromDataUrl(url)?.Length == wide.Length && PackCreator.FromDataUrl("data:image/jpeg;base64,/9j/") is { Length: 3 });
    Check("new pack: other data URLs refused", PackCreator.FromDataUrl("data:text/html;base64,PGI+") is null && PackCreator.FromDataUrl("https://x/y.png") is null && PackCreator.FromDataUrl(null) is null);

    PackCreator.Reserve(ip!);
    Check("new pack: slug reserved", Directory.Exists(Path.Combine(Paths.Packs, ip!.Slug)) && PackCreator.UniqueSlug("Icon test") == "icon-test-2");
    Check("new pack: reserving twice refused", Throws(() => PackCreator.Reserve(ip!)));
    File.WriteAllBytes(Path.Combine(Paths.Packs, ip!.Slug, PackCreator.IconFile), ip.IconPng);
    Check("new pack: icon as a data URL for FM", PackCreator.IconDataUrl(Path.Combine(Paths.Packs, ip.Slug)) is { } du && du.StartsWith("data:image/png;base64,"));
    Check("new pack: icon travels with the pack", !PackSync.IsPersonal(PackCreator.IconFile));
    Check("no icon, no data URL", PackCreator.IconDataUrl(fd) is null);
}

static (int w, int h) PngSize(byte[] png) =>
    png.Length > 24 && png[0] == 0x89 ? ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]) : (0, 0);

static byte[] MakeTestPng(int w, int h)
{
    var px = new byte[w * h * 4];
    for (int i = 0; i < px.Length; i += 4) { px[i] = 200; px[i + 1] = 80; px[i + 2] = 40; px[i + 3] = 255; }
    var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4);
    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
    using var ms = new MemoryStream();
    enc.Save(ms);
    return ms.ToArray();
}

// History: world backups (last 5 kept, restore keeps an undo) and mod rollback.
{
    var hd = Path.Combine(Paths.Packs, "hist");
    Directory.CreateDirectory(Path.Combine(hd, "world", "region"));
    File.WriteAllText(Path.Combine(hd, "world", "level.dat"), "day 1");
    File.WriteAllText(Path.Combine(hd, "world", "session.lock"), "lock");
    Check("no backups yet", History.ListWorldBackups(hd).Count == 0);
    var b1 = History.BackupWorld(hd, "after hosting")!;
    Check("world backed up", b1 is not null && History.ListWorldBackups(hd).Count == 1 && b1.Label == "after hosting");
    Check("backup is personal (never shared)", PackSync.IsPersonal("backups/world/" + b1.Id + ".zip") && PackSync.IsPersonal("backups/mods/x.zip"));
    File.WriteAllText(Path.Combine(hd, "world", "level.dat"), "day 2");
    History.RestoreWorld(hd, b1.Id);
    Check("world restored", File.ReadAllText(Path.Combine(hd, "world", "level.dat")) == "day 1");
    var afterRestore = History.ListWorldBackups(hd);
    Check("restore backed up the newer world first", afterRestore.Count == 2 && afterRestore.Any(x => x.Label == "before restore"));
    for (int k = 0; k < 6; k++) { History.BackupWorld(hd, $"b{k}"); Thread.Sleep(1050); }
    Check("only the last 5 backups are kept", History.ListWorldBackups(hd).Count == History.Keep);
    Check("bad backup id refused", Throws(() => History.RestoreWorld(hd, "..\\..\\x")));
    Check("no world, no backup", History.BackupWorld(Path.Combine(Paths.Packs, "empty-pack"), "x") is null);

    Directory.CreateDirectory(Path.Combine(hd, "mods"));
    File.WriteAllText(Path.Combine(hd, "mods", "a.jar"), "a");
    File.WriteAllText(Path.Combine(hd, "mods", "b.jar"), "b");
    var hm = new PackMeta { Slug = "hist", Title = "Hist", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.268", InstalledAt = "2026-01-01T00:00:00Z" };
    Packs.WriteMeta(hd, hm);
    var hp = new InstalledPack("hist", hd, true, hm);
    var snap = History.SnapshotMods(hp, "before adding C")!;
    File.WriteAllText(Path.Combine(hd, "mods", "c.jar"), "c");
    File.Delete(Path.Combine(hd, "mods", "a.jar"));
    Check("mod snapshot listed", History.ListModSnapshots(hd) is [{ Mods: 2, LoaderVersion: "21.1.268" }]);
    var lvBack = History.RestoreMods(new InstalledPack("hist", hd, true, Packs.ReadMeta(hd)), snap.Id);
    var modsNow = Directory.GetFiles(Path.Combine(hd, "mods")).Select(Path.GetFileName).OrderBy(x => x).ToArray();
    Check("mods rolled back", string.Join(",", modsNow) == "a.jar,b.jar");
    Check("rollback marks the pack changed (friends get it)", Packs.ReadMeta(hd)!.Revision > DateTimeOffset.Parse("2026-01-02"));
    Check("same loader, no loader switch needed", lvBack is null);
    Check("rollback saved the newer mods first", History.ListModSnapshots(hd).Any(s => s.Label == "before rollback" && s.Mods == 2));
}

// Easy invites: the key is stored encrypted, and only real Tailscale links are opened.
{
    var stored = TailscaleInvites.Protect(Fake.Ts + "api-abc123-XYZ");
    Check("invite key stored encrypted", !stored.Contains("tskey") && TailscaleInvites.Unprotect(stored) == Fake.Ts + "api-abc123-XYZ");
    Check("garbage key reads as none", TailscaleInvites.Unprotect("not base64!") is null);
    Check("access key accepted", TailscaleInvites.LooksLikeKey(Fake.Ts + "api-kAbCdEf1CNTRL-0123456789abcdef"));
    Check("auth key refused (wrong kind)", !TailscaleInvites.LooksLikeKey(Fake.Ts + "auth-kAbCdEf1CNTRL-0123456789abcdef"));
    Check("invite link accepted", TailscaleInvites.IsInviteLink("https://login.tailscale.com/uinv/i1234abcd"));
    Check("other sites refused", !TailscaleInvites.IsInviteLink("https://login.tailscale.com.evil.example/x") && !TailscaleInvites.IsInviteLink("http://login.tailscale.com/x") && !TailscaleInvites.IsInviteLink("https://evil.example/login.tailscale.com"));
    Check("email check", TailscaleInvites.LooksLikeEmail("ben@example.com") && !TailscaleInvites.LooksLikeEmail("ben") && !TailscaleInvites.LooksLikeEmail("a b@c.d"));
}

// Online updates come only from praeco.site's manifest, checked before use.
{
    System.Text.Json.Nodes.JsonNode M(string v, string url, string sha = "179a42060a06a3d72860c4991ee52006310d82e66ae0683f365b8bdd1f08d094", long size = 74677960) =>
        new System.Text.Json.Nodes.JsonObject { ["version"] = v, ["url"] = url, ["sha256"] = sha, ["size"] = size };
    var good = AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site/download/MCserver-9.9.9.exe"), "0.9.4");
    Check("manifest: newer version offered", good is { Version: "9.9.9", Size: 74677960 });
    Check("manifest: same or older ignored", AppUpdate.ParseManifest(M("0.9.1", "https://praeco.site/download/MCserver-0.9.1.exe"), "0.9.4") is null);
    Check("manifest: other hosts refused", AppUpdate.ParseManifest(M("9.9.9", "https://evil.example/download/MCserver.exe"), "0.9.4") is null
        && AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site.evil.example/download/MCserver.exe"), "0.9.4") is null
        && AppUpdate.ParseManifest(M("9.9.9", "http://praeco.site/download/MCserver.exe"), "0.9.4") is null);
    Check("manifest: only files straight under /download/", AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site/download/../x/MCserver.exe"), "0.9.4") is null
        && AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site/other/MCserver.exe"), "0.9.4") is null);
    Check("manifest: needs a real sha256 and size", AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site/download/MCserver.exe", sha: "abc"), "0.9.4") is null
        && AppUpdate.ParseManifest(M("9.9.9", "https://praeco.site/download/MCserver.exe", size: 0), "0.9.4") is null);
    Check("manifest: odd versions ignored", AppUpdate.ParseManifest(M("10", "https://praeco.site/download/MCserver.exe"), "0.9.4") is null);
}

// 0.9.6: a pack shared with chosen friends is only listed for them and only sent to them.
{
    var st = new Settings();
    var logan = new ShareTarget { Name = "Logan", Ip = "100.90.1.2" };
    Check("share: everyone by default", PackSharing.Allows(st, "mono", "100.90.1.3"));
    PackSharing.Set(st, "mono", false, new[] { logan, new ShareTarget { Name = "LAN", Ip = "192.168.1.5" } });
    Check("share: chosen friend allowed", PackSharing.Allows(st, "mono", "100.90.1.2"));
    Check("share: mapped address of chosen friend allowed", PackSharing.Allows(st, "mono", "::ffff:100.90.1.2"));
    Check("share: other friend refused", !PackSharing.Allows(st, "mono", "100.90.1.3"));
    Check("share: no address refused", !PackSharing.Allows(st, "mono", null) && !PackSharing.Allows(st, "mono", ""));
    Check("share: this PC always allowed", PackSharing.Allows(st, "mono", "127.0.0.1"));
    Check("share: non-Tailscale address not stored", PackSharing.Of(st, "mono").With.Count == 1);
    Check("share: other packs still everyone", PackSharing.Allows(st, "other", "100.90.1.3"));
    var moved = new List<Peer> { new("Logan", "100.90.1.9", true, "windows") };
    Check("share: friend's PC with a new address matches by Tailscale name", PackSharing.Allows(st, "mono", "100.90.1.9", moved));
    var spoof = new List<Peer> { new("Logan", "100.90.1.8", true, null, null, Manual: true) };
    Check("share: hand-added entry can't claim a name", !PackSharing.Allows(st, "mono", "100.90.1.8", spoof));
    Check("share: describe", PackSharing.Describe(PackSharing.Of(st, "mono")) == "Only Logan");
    PackSharing.Set(st, "solo", false, Array.Empty<ShareTarget>());
    Check("share: just me refuses friends", !PackSharing.Allows(st, "solo", "100.90.1.2") && PackSharing.Describe(PackSharing.Of(st, "solo")) == "Only you");
    PackSharing.Set(st, "mono", true, Array.Empty<ShareTarget>());
    Check("share: back to everyone", PackSharing.Allows(st, "mono", "100.90.1.3") && !st.PackShares.ContainsKey("mono"));
    var json = System.Text.Json.JsonSerializer.Serialize(st, Http.JsonOpts);
    var back = System.Text.Json.JsonSerializer.Deserialize<Settings>(json, Http.JsonOpts)!;
    Check("share: saved and loaded", !PackSharing.Allows(back, "solo", "100.90.1.2") && back.NotifyFriends);
    Check("share: old settings file reads as everyone, notifications on",
        System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"minecraftName\":\"bob\"}", Http.JsonOpts) is { } old && old.PackShares.Count == 0 && old.NotifyFriends && PackSharing.Allows(old, "mono", "100.90.1.3"));

    // Presence and serving, with two real packs on disk.
    foreach (var (slug, title) in new[] { ("secret", "Secret"), ("open", "Open") })
    {
        var d = Path.Combine(Paths.Packs, slug);
        Directory.CreateDirectory(Path.Combine(d, "mods"));
        File.WriteAllText(Path.Combine(d, "mods", "a.jar"), "jar");
        File.WriteAllText(Path.Combine(d, "pack-meta.json"), System.Text.Json.JsonSerializer.Serialize(
            new PackMeta { Slug = slug, Title = title, McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" }, Http.JsonOpts));
    }
    var core = new AppCore();
    PackSharing.Set(core.Settings, "secret", false, new[] { logan });
    List<string> Listed(string ip) => (core.BuildPresence(ip)["packs"] as System.Text.Json.Nodes.JsonArray)!.Select(n => (string?)n?["slug"] ?? "").ToList();
    Check("presence: shared friend sees the private pack", Listed("100.90.1.2").Contains("secret") && Listed("100.90.1.2").Contains("open"));
    Check("presence: other friend doesn't", !Listed("100.90.1.3").Contains("secret") && Listed("100.90.1.3").Contains("open"));
    Check("presence: no playing when idle", core.BuildPresence("100.90.1.2")["playing"] is null);

    var ps = new PackSync { MayServe = (slug, ip) => PackSharing.Allows(core.Settings, slug, ip) };
    async Task<string?> Ask(string asker, string slug)
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        using var server = await l.AcceptTcpClientAsync();
        l.Stop();
        var cs = client.GetStream();
        await cs.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"type\":\"GET_PACK\",\"slug\":\"{slug}\"}}\n"));
        var serving = ps.ServeStreamAsync(server.GetStream(), asker);
        var line = await Handoff.ReadLineAsync(cs, 64 * 1024, TimeSpan.FromSeconds(20));
        server.Close();
        await serving;
        return line;
    }
    var refused = await Ask("100.90.1.3", "secret");
    Check("serve: private pack refused to others", refused is not null && refused.Contains("\"ERROR\"") && refused.Contains("other friends only"));
    var sent = await Ask("100.90.1.2", "secret");
    Check("serve: private pack sent to the chosen friend", sent is not null && sent.Contains("\"PACK\""));
    var openPack = await Ask("100.90.1.3", "open");
    Check("serve: shared-with-everyone pack sent to anyone", openPack is not null && openPack.Contains("\"PACK\""));
}

// 0.9.6 presence reads 0.9.4/0.9.5 answers the same as before.
{
    System.Text.Json.Nodes.JsonNode? J(string s) => System.Text.Json.Nodes.JsonNode.Parse(s);
    var old = PackSharing.ParsePresence(J("{\"type\":\"PRESENCE_RESP\",\"app\":\"MCserver\",\"version\":\"0.9.5\",\"mcName\":\"Logan\",\"packs\":[{\"slug\":\"mono\",\"title\":\"Mono\",\"installedAt\":\"x\"}]}"), "100.90.1.2");
    Check("presence: 0.9.5 packs as objects", old is { McName: "Logan", Playing: null, Legacy: false } && old.Packs.SequenceEqual(new[] { "mono" }));
    var oldHost = PackSharing.ParsePresence(J("{\"mcName\":\"Logan\",\"packs\":[],\"hosting\":{\"packSlug\":\"mono\",\"packTitle\":\"Mono\",\"ready\":true,\"players\":[]}}"), "100.90.1.2");
    Check("presence: 0.9.5 host is playing their pack", oldHost?.Playing is { PackSlug: "mono", HostIp: "100.90.1.2" } && oldHost.HostingSlug == "mono");
    var neu = PackSharing.ParsePresence(J("{\"mcName\":\"Ben\",\"packs\":[\"mono\",\"../evil\",{\"slug\":\"atm10\"}],\"playing\":{\"packSlug\":\"mono\",\"hostIp\":\"100.90.1.2\"}}"));
    Check("presence: 0.9.6 slugs, playing, bad slugs dropped", neu is not null && neu.Packs.SequenceEqual(new[] { "mono", "atm10" }) && neu.Playing is { PackSlug: "mono", HostIp: "100.90.1.2" });
    Check("presence: untrusted host address dropped", PackSharing.ParsePresence(J("{\"playing\":{\"packSlug\":\"mono\",\"hostIp\":\"8.8.8.8\"}}"))?.Playing is { PackSlug: "mono", HostIp: null });
    Check("presence: legacy marker", PackSharing.ParsePresence(J("{\"legacy\":true}")) is { Legacy: true, Packs.Count: 0, Playing: null });
    Check("presence: nothing reads as null", PackSharing.ParsePresence(null) is null && PackSharing.ParsePresence(J("[1,2]")) is null);
    Check("presence: odd types don't throw", PackSharing.ParsePresence(J("{\"mcName\":5,\"packs\":5,\"playing\":\"x\",\"hosting\":[1],\"legacy\":\"yes\"}")) is { Packs.Count: 0, Playing: null });
}

// 0.9.6 friend notifications: one per friend per event per 2 minutes, never about me.
{
    var th = new MCserver.UI.NotifyThrottle();
    var t0 = DateTimeOffset.UtcNow;
    Check("throttle: first allowed", th.Allow("100.90.1.2", MCserver.UI.FriendEventKind.StartedPlaying, t0));
    Check("throttle: again within 2 min blocked", !th.Allow("100.90.1.2", MCserver.UI.FriendEventKind.StartedPlaying, t0.AddSeconds(90)));
    Check("throttle: other event allowed", th.Allow("100.90.1.2", MCserver.UI.FriendEventKind.StartedHosting, t0.AddSeconds(90)));
    Check("throttle: other friend allowed", th.Allow("100.90.1.3", MCserver.UI.FriendEventKind.StartedPlaying, t0.AddSeconds(90)));
    Check("throttle: after 2 min allowed", th.Allow("100.90.1.2", MCserver.UI.FriendEventKind.StartedPlaying, t0.AddMinutes(2.1)));

    FriendInfo F(string name, string ip, ActivityKind kind = ActivityKind.Online, string? playing = null, bool online = true) =>
        new(name + "-pc", ip, online, true, name, "", kind, kind == ActivityKind.Hosting, "windows", playing, playing is null ? null : "100.90.1.5");
    var w = new MCserver.UI.FriendWatch();
    string T(string s) => s == "mono" ? "Mono" : s;
    var none = Array.Empty<string>();
    var e0 = w.Update(new[] { F("Logan", "100.90.1.2", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0);
    Check("watch: first look only learns", e0.Count == 0);
    var e1 = w.Update(new[] { F("Logan", "100.90.1.2", ActivityKind.Playing, "mono"), F("Ben", "100.90.1.3", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(4));
    Check("watch: friend starts playing", e1.Count == 1 && e1[0] is { Kind: MCserver.UI.FriendEventKind.StartedPlaying, Title: "Ben started playing Mono", PackSlug: "mono" });
    var e2 = w.Update(new[] { F("Ben", "100.90.1.3", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(8));
    Check("watch: no repeat while still playing", e2.Count == 0);
    w.Update(new[] { F("Ben", "100.90.1.3") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(12));
    var e3 = w.Update(new[] { F("Ben", "100.90.1.3", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(16));
    Check("watch: stop and start again within 2 min is quiet", e3.Count == 0);
    var e4 = w.Update(new[] { F("Ben", "100.90.1.3", ActivityKind.Hosting, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(20));
    Check("watch: started hosting", e4.Count == 1 && e4[0].Kind == MCserver.UI.FriendEventKind.StartedHosting && e4[0].Title == "Ben started hosting Mono");
    var e5 = w.Update(new[] { F("Ben", "100.90.1.3", ActivityKind.Hosting, "mono"), F("Cat", "100.90.1.4", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", new[] { "Bill", "Cat" }, "Mono", false, T, t0.AddSeconds(24));
    Check("watch: joined my world (not also 'started playing')", e5.Count == 1 && e5[0] is { Kind: MCserver.UI.FriendEventKind.JoinedMyServer, Title: "Cat joined Mono" });
    var e6 = w.Update(new[] { F("Bill", "100.90.1.7", ActivityKind.Hosting, "mono"), F("Dan", "100.90.1.1", ActivityKind.Playing, "mono") }, "Bill", "100.90.1.1", none, null, false, T, t0.AddSeconds(28));
    Check("watch: never about myself (same name or this PC)", e6.Count == 0);
}

// Mod browsing: categories, sorting, and CurseForge through praeco.site's proxy (with a fake).
{
    var loaders = new[] { "neoforge", "fabric" };
    var f = ModBrowser.Facets(loaders, "1.21.1", "magic").ToJsonString();
    Check("facets: category added as its own group", f.Contains("[\"categories:magic\"]") && f.Contains("\"categories:neoforge\",\"categories:fabric\"") && f.Contains("versions:1.21.1"));
    Check("facets: no category, no extra group", ModBrowser.Facets(loaders, "1.21.1", null).Count == 3 && ModBrowser.Facets(loaders, "1.21.1", "").Count == 3);
    Check("facets: unknown category ignored", ModBrowser.Facets(loaders, "1.21.1", "nope-not-real").Count == 3
        && ModBrowser.Facets(loaders, "1.21.1", "magic\"],[\"x").Count == 3);
    Check("category ids normalized", ModBrowser.NormalizeCategory(" Game-Mechanics ") == "game-mechanics" && ModBrowser.NormalizeCategory("fabric") is null);
    Check("sort: none = downloads without text, relevance with", ModBrowser.ResolveSort(null, "") == "downloads" && ModBrowser.ResolveSort(null, "jei") == "relevance");
    Check("sort: relevance without text = downloads", ModBrowser.ResolveSort("relevance", " ") == "downloads");
    Check("sort: each maps to its index", new[] { "downloads", "newest", "updated", "follows" }.All(x => ModBrowser.ResolveSort(x, "jei") == x));
    Check("sort: unknown falls back", ModBrowser.ResolveSort("price", "") == "downloads" && !ModBrowser.IsSort("price") && !ModBrowser.IsSort(null));
    var url = ModBrowser.SearchUrl(loaders, "1.21.1", "", "storage", "newest", 30);
    Check("search url: index, offset and category", url.Contains("&index=newest") && url.Contains("&offset=30") && Uri.UnescapeDataString(url).Contains("[\"categories:storage\"]"));
    Check("search url: bad sort never sent", ModBrowser.SearchUrl(loaders, "1.21.1", "x", null, "drop table", 0).EndsWith("&index=relevance"));
    var tags = System.Text.Json.Nodes.JsonNode.Parse("""
        [{"name":"magic","project_type":"mod","header":"categories"},{"name":"fabric","project_type":"mod","header":"loaders"},
         {"name":"optimization","project_type":"mod","header":"categories"},{"name":"cursed","project_type":"mod","header":"categories"},
         {"name":"shiny-new","project_type":"mod","header":"categories"},{"name":"realistic","project_type":"resourcepack","header":"categories"}]
        """)!.AsArray();
    var chips = ModBrowser.CategoriesFromTags(tags);
    Check("categories from Modrinth: ours first, in order, new ones after", string.Join(",", chips.Select(c => c.Id)) == "optimization,magic,shiny-new" && chips[2].Name == "Shiny new");
    Check("categories: empty answer uses the built-in list", ModBrowser.CategoriesFromTags(new System.Text.Json.Nodes.JsonArray()).Count == ModBrowser.DefaultCategories.Count);
    var hit = ModBrowser.ParseHit(System.Text.Json.Nodes.JsonNode.Parse("""
        {"project_id":"AANobbMI","slug":"sodium","title":"Sodium","categories":["fabric","neoforge","optimization"],"display_categories":["optimization","fabric","utility"]}
        """)!);
    Check("hit: categories without loaders", string.Join(",", hit.Categories) == "optimization,utility" && hit.Loaders.Count == 2 && hit.Source == "modrinth");

    // LocalLink v2 search body checks.
    System.Text.Json.Nodes.JsonObject B(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
    Check("v2 search: category and sort taken", MCserver.UI.FmApi.CheckModSearch(B("{\"category\":\"magic\",\"sort\":\"newest\"}"), out var s1, out var c1, out var o1) is null && c1 == "magic" && o1 == "newest" && s1 == "modrinth");
    Check("v2 search: null category = all", MCserver.UI.FmApi.CheckModSearch(B("{\"category\":null}"), out _, out var c2, out _) is null && c2 is null);
    Check("v2 search: unknown category refused", MCserver.UI.FmApi.CheckModSearch(B("{\"category\":\"nope\"}"), out _, out _, out _) is not null);
    Check("v2 search: unknown sort refused", MCserver.UI.FmApi.CheckModSearch(B("{\"sort\":\"price\"}"), out _, out _, out _) is not null
        && MCserver.UI.FmApi.CheckModSearch(B("{\"sort\":5}"), out _, out _, out _) is not null);
    Check("v2 search: source", MCserver.UI.FmApi.CheckModSearch(B("{\"source\":\"curseforge\"}"), out var s2, out _, out _) is null && s2 == "curseforge"
        && MCserver.UI.FmApi.CheckModSearch(B("{\"source\":\"planetminecraft\"}"), out _, out _, out _) is not null);

    // CurseForge mapping.
    Check("cf: loader types", CurseForge.LoaderType("neoforge") == 6 && CurseForge.LoaderType("fabric") == 4 && CurseForge.LoaderType("forge") == 1 && CurseForge.LoaderType("quilt") == 5 && CurseForge.LoaderType("x") is null);
    Check("cf: sort fields", CurseForge.SortField("downloads") == 2 && CurseForge.SortField("updated") == 3 && CurseForge.SortField("newest") == 11 && CurseForge.SortField("follows") == 6 && CurseForge.SortField("relevance") is null);
    var cfCats = System.Text.Json.Nodes.JsonNode.Parse("""
        [{"id":6,"name":"Mods","slug":"mc-mods","classId":6,"isClass":true},
         {"id":423,"name":"Map and Information","slug":"map-information","classId":6,"parentCategoryId":6},
         {"id":424,"name":"Cosmetic","slug":"cosmetic","classId":6,"parentCategoryId":6},
         {"id":434,"name":"Armor, Tools, and Weapons","slug":"armor-weapons-tools","classId":6,"parentCategoryId":6},
         {"id":419,"name":"Magic","slug":"magic","classId":6,"parentCategoryId":6},
         {"id":421,"name":"API and Library","slug":"library-api","classId":6,"parentCategoryId":6},
         {"id":422,"name":"Adventure and RPG","slug":"adventure-rpg","classId":6,"parentCategoryId":6},
         {"id":6814,"name":"Performance","slug":"performance","classId":6,"parentCategoryId":6},
         {"id":406,"name":"World Gen","slug":"world-gen","classId":6,"parentCategoryId":6},
         {"id":5191,"name":"Utility & QoL","slug":"utility-qol","classId":6,"parentCategoryId":6},
         {"id":435,"name":"Server Utility","slug":"server-utility","classId":6,"parentCategoryId":6},
         {"id":999,"name":"Magic","slug":"magic","classId":12}]
        """)!.AsArray();
    var map = CurseForge.MapCategories(cfCats);
    Check("cf: chips map by name", map.GetValueOrDefault("magic") == 419 && map.GetValueOrDefault("optimization") == 6814 && map.GetValueOrDefault("library") == 421
        && map.GetValueOrDefault("adventure") == 422 && map.GetValueOrDefault("equipment") == 434 && map.GetValueOrDefault("worldgen") == 406
        && map.GetValueOrDefault("decoration") == 424 && map.GetValueOrDefault("utility") == 5191);
    Check("cf: chips with no match are hidden", !map.ContainsKey("economy") && !map.ContainsKey("minigame") && !map.ContainsKey("game-mechanics"));
    var sp = CurseForge.SearchPath(new[] { 6 }, "1.21.1", "Xaero's <Minimap>", 419, "updated", 30);
    Check("cf: search path", sp.StartsWith("/v1/mods/search?gameId=432&classId=6&gameVersion=1.21.1&modLoaderType=6&pageSize=30&index=30")
        && sp.Contains("&searchFilter=Xaero%20s%20Minimap") && sp.Contains("&categoryId=419") && sp.Contains("&sortField=3&sortOrder=desc"));
    Check("cf: relevance sends no sortField", !CurseForge.SearchPath(new[] { 4 }, "1.21.1", "jei", null, "relevance", 0).Contains("sortField"));
    var sp2 = CurseForge.SearchPath(new[] { 6, 4 }, "1.21.1", "", null, "downloads", 0);
    Check("cf: several loaders go as one modLoaderTypes list", sp2.Contains("&modLoaderTypes=%5B6%2C4%5D") && !sp2.Contains("modLoaderType="));
    Check("cf: no query name repeated", sp2.Split('?')[1].Split('&').Select(x => x.Split('=')[0]).GroupBy(x => x).All(g => g.Count() == 1));
    Check("cf: only CurseForge's file hosts", CurseForge.IsCdnUrl("https://edge.forgecdn.net/files/1/2/a.jar") && CurseForge.IsCdnUrl("https://mediafilez.forgecdn.net/files/1/2/a.jar")
        && !CurseForge.IsCdnUrl("http://edge.forgecdn.net/a.jar") && !CurseForge.IsCdnUrl("https://edge.forgecdn.net.evil.example/a.jar") && !CurseForge.IsCdnUrl(null));
    Check("cf: proxy is praeco.site", CurseForge.ProxyBase == "https://praeco.site/api/curseforge");

    // A fake proxy: a NeoForge pack (with Connector) and three mods.
    var cfDir = Path.Combine(Paths.Packs, "cftest");
    Directory.CreateDirectory(Path.Combine(cfDir, "mods"));
    File.WriteAllText(Path.Combine(cfDir, "mods", "connector-2.0.0-beta.jar"), "x");
    File.WriteAllText(Path.Combine(cfDir, "pack-meta.json"), System.Text.Json.JsonSerializer.Serialize(
        new PackMeta { Slug = "cftest", Title = "CF test", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" }, Http.JsonOpts));
    var cfPack = Packs.ListInstalled().First(p => p.Slug == "cftest");
    var calls = new List<string>();
    string File1(long id, string name, string? dl, string deps = "[]") =>
        $$"""{"id":{{id}},"fileName":"{{name}}","downloadUrl":{{(dl is null ? "null" : $"\"{dl}\"")}},"releaseType":1,"fileDate":"2026-01-01T00:00:00Z","gameVersions":["1.21.1","NeoForge"],"hashes":[],"dependencies":{{deps}}}""";
    var fake = new Dictionary<string, string>
    {
        ["/v1/categories"] = "{\"data\":" + cfCats.ToJsonString() + "}",
        ["/v1/mods/search"] = """{"data":[{"id":100,"name":"Blocked Mod","slug":"blocked","summary":"s","downloadCount":5,"allowModDistribution":false,"primaryCategoryId":419,"categories":[{"id":419},{"id":6814}],"logo":{"thumbnailUrl":"https://media.forgecdn.net/avatars/1.png"},"links":{"websiteUrl":"https://www.curseforge.com/minecraft/mc-mods/blocked"},"latestFilesIndexes":[{"modLoader":6},{"modLoader":4}]}]}""",
        ["/v1/mods/100/files"] = "{\"data\":[" + File1(1001, "blocked-1.0.jar", null) + "]}",
        ["/v1/mods/100"] = """{"data":{"id":100,"name":"Blocked Mod","allowModDistribution":false,"links":{"websiteUrl":"https://www.curseforge.com/minecraft/mc-mods/blocked"}}}""",
        ["/v1/mods/200/files"] = "{\"data\":[" + File1(2001, "needs-1.0.jar", "https://edge.forgecdn.net/files/2/1/needs-1.0.jar", "[{\"modId\":300,\"relationType\":3},{\"modId\":400,\"relationType\":2}]") + "]}",
        ["/v1/mods/200"] = """{"data":{"id":200,"name":"Needs A Lib","allowModDistribution":true}}""",
        ["/v1/mods/300/files"] = "{\"data\":[" + File1(3001, "lib-1.0.jar", null) + "]}",
        ["/v1/mods/300"] = """{"data":{"id":300,"name":"Some Lib","links":{"websiteUrl":"https://www.curseforge.com/minecraft/mc-mods/lib"}}}""",
    };
    CurseForge.Reset();
    CurseForge.Get = path =>
    {
        calls.Add(path);
        // Like the real proxy: each query name only once, else 400.
        var names = path.Contains('?') ? path.Split('?')[1].Split('&').Select(x => x.Split('=')[0]).ToList() : new List<string>();
        if (names.Count != names.Distinct().Count()) throw new HttpRequestException("400: repeated query name in " + path);
        var key = fake.Keys.Where(k => path.Split('?')[0] == k).FirstOrDefault() ?? throw new HttpRequestException("no fake for " + path);
        return Task.FromResult(System.Text.Json.Nodes.JsonNode.Parse(fake[key])!);
    };
    var (cfHits, _) = await CurseForge.SearchAsync(cfPack, "", 0, "magic", "downloads");
    Check("cf: one search for NeoForge and Fabric (through Connector)", calls.Count(c => c.StartsWith("/v1/mods/search")) == 1
        && calls.Single(c => c.StartsWith("/v1/mods/search")) is { } sc && sc.Contains("modLoaderTypes=%5B6%2C4%5D") && sc.Contains("categoryId=419"));
    Check("fake proxy refuses a repeated name", Throws(() => CurseForge.Get("/v1/mods/search?gameId=432&modLoaderType=6&modLoaderType=4").GetAwaiter().GetResult()));
    var bh = cfHits.Single();
    Check("cf: hit parsed (blocked, url, icon, chips)", bh is { Source: "curseforge", Blocked: true, ProjectId: "100" } && bh.Url == "https://www.curseforge.com/minecraft/mc-mods/blocked"
        && bh.Icon == "https://media.forgecdn.net/avatars/1.png" && string.Join(",", bh.Categories) == "magic,optimization" && bh.Loaders.Contains("neoforge"));
    calls.Clear();
    var (none, _) = await CurseForge.SearchAsync(cfPack, "", 0, "economy", null);
    Check("cf: a chip CurseForge lacks finds nothing (no call)", none.Count == 0 && calls.Count == 0);
    Check("cf: blocked mod not added", Throws(() => CurseForge.AddAsync(cfPack, "100").GetAwaiter().GetResult())
        && !File.Exists(Path.Combine(cfDir, "mods", "blocked-1.0.jar")));
    try { await CurseForge.AddAsync(cfPack, "100"); } catch (CurseForgeBlockedException e) { Check("cf: blocked error carries the website", e.Url == "https://www.curseforge.com/minecraft/mc-mods/blocked"); }
    Check("cf: a blocked required mod stops the whole add, nothing downloaded", Throws(() => CurseForge.AddAsync(cfPack, "200").GetAwaiter().GetResult())
        && !File.Exists(Path.Combine(cfDir, "mods", "needs-1.0.jar")) && ModBrowser.ReadChanges(cfDir).Added.Count == 0
        && Packs.ReadMeta(cfDir)!.InstalledAt == "2026-01-01T00:00:00Z");
    Check("cf: optional dependencies not followed", !calls.Any(c => c.StartsWith("/v1/mods/400")));
    Check("cf: only numeric ids", Throws(() => CurseForge.AddAsync(cfPack, "../etc").GetAwaiter().GetResult()));

    // Recorded CurseForge mods: listed with their source; a missing blocked file gives a clear message.
    var ch = ModBrowser.ReadChanges(cfDir);
    ch.Added.Add(new ModBrowser.AddedMod("mods/blocked-1.0.jar", "100", "curseforge", 1001, "Blocked Mod"));
    ModBrowser.WriteChanges(cfDir, ch);
    fake["/v1/mods/100/files/1001"] = "{\"data\":" + File1(1001, "blocked-1.0.jar", null) + "}";
    string? msg = null;
    try { await CurseForge.FetchMissingAsync(cfPack); } catch (Exception e) { msg = e.Message; }
    Check("cf: friend sync can't download -> clear message", msg is not null && msg.Contains("Blocked Mod") && msg.Contains("blocks downloads"));
    File.WriteAllText(Path.Combine(cfDir, "mods", "blocked-1.0.jar"), "jar");
    calls.Clear();
    Check("cf: nothing missing, nothing fetched", await CurseForge.FetchMissingAsync(cfPack) == 0 && calls.Count == 0);
    var listed = ModBrowser.ListMods(cfPack).First(m => m.FileName == "blocked-1.0.jar");
    Check("cf: pack list knows the source", listed is { Source: "curseforge", CurseForgeId: "100", Title: "Blocked Mod" });
    var reread = ModBrowser.ReadChanges(cfDir).Added.Single();
    Check("cf: file id kept in the pack's mod list", reread is { Source: "curseforge", FileId: 1001 });
    Check("old mod lists (no source) still read", System.Text.Json.JsonSerializer.Deserialize<ModBrowser.Changes>("{\"added\":[{\"path\":\"mods/a.jar\",\"projectId\":\"abc\"}]}", Http.JsonOpts)!.Added[0] is { Source: null, FileId: null });

    // Chips: All and seven categories, then More… that opens the rest in place (the pick stays), and Less.
    {
        var vm = new MCserver.UI.MainViewModel(a => { a(); return Task.CompletedTask; });
        var chipList = ModBrowser.DefaultCategories.ToList();
        vm.SetChips(chipList, "");
        Check("chips: first 8 then More", vm.ModCategories.Count == 9 && vm.ModCategories[7].Id == "storage" && vm.ModCategories[8] == MCserver.UI.MainViewModel.MoreChip
            && vm.ModCategory == MCserver.UI.MainViewModel.AllCategory);
        vm.ModCategory = vm.ModCategories.First(c => c.Id == "magic");
        vm.ModCategory = MCserver.UI.MainViewModel.MoreChip;
        Check("chips: More opens all in place, pick kept", vm.ModCategories.Count == chipList.Count + 2 && vm.ModCategory?.Id == "magic"
            && vm.ModCategories[^1] == MCserver.UI.MainViewModel.LessChip);
        vm.ModCategory = vm.ModCategories.First(c => c.Id == "economy");
        vm.ModCategory = MCserver.UI.MainViewModel.LessChip;
        Check("chips: a pick past the first 8 keeps them open", vm.ModCategories.Count == chipList.Count + 2 && vm.ModCategory?.Id == "economy");
        vm.ModCategory = vm.ModCategories.First(c => c.Id == "utility");
        vm.ModCategory = MCserver.UI.MainViewModel.LessChip;
        Check("chips: Less folds back", vm.ModCategories.Count == 9 && vm.ModCategory?.Id == "utility");
        vm.SetChips(chipList.Take(5).ToList(), "utility");
        Check("chips: few chips, no More", vm.ModCategories.Count == 6 && vm.ModCategories.All(c => !c.Id.StartsWith("__")));
    }

    // The real proxy path: a 503 means not set up yet, with the site's text.
    CurseForge.Get = null!;
    var getProp = typeof(CurseForge).GetMethod("GetFromProxyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    CurseForge.Get = p => (Task<System.Text.Json.Nodes.JsonNode>)getProp.Invoke(null, new object[] { p })!;
    var stub = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    stub.Start();
    var stubPort = ((IPEndPoint)stub.LocalEndpoint).Port;
    _ = Task.Run(async () =>
    {
        using var cl = await stub.AcceptTcpClientAsync();
        var ns = cl.GetStream();
        var buf = new byte[4096]; await ns.ReadAsync(buf);
        var body = "{\"error\":\"CurseForge isn't set up on praeco.site yet.\"}";
        var resp = $"HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await ns.WriteAsync(System.Text.Encoding.ASCII.GetBytes(resp));
    });
    CurseForge.ProxyBase = $"http://127.0.0.1:{stubPort}/api/curseforge";
    CurseForge.Reset();
    string? un = null;
    try { await CurseForge.CategoriesAsync(); } catch (CurseForgeUnavailableException e) { un = e.Message; }
    Check("cf: proxy 503 -> unavailable with its text", un == "CurseForge isn't set up on praeco.site yet." && !CurseForge.Available && CurseForge.Unavailable == un);
    stub.Stop();
    CurseForge.ProxyBase = CurseForge.DefaultProxy;
    CurseForge.Reset();
}

// Someone with Tailscale on the PC is never sent to download it (Logan, Dec 8), and the check says what's missing.
{
    var cliFailed = new TailscaleStatus(false, false, null, null, Problem: "failed to connect to local tailscaled");
    var signedOut = new TailscaleStatus(true, false, null, null, BackendState: "NeedsLogin");
    var stopped = new TailscaleStatus(true, false, "100.1.1.1", "pc", "logan@gmail.com", "bob@gmail.com", BackendState: "Stopped");
    var running = new TailscaleStatus(true, true, "100.1.1.1", "pc", "logan@gmail.com", "bob@gmail.com", BackendState: "Running");
    Check("tailscale: CLI fails but files are here -> sign in, not download", Tailscale.NextStep(cliFailed, onDisk: true) == TailscaleStep.SignIn);
    Check("tailscale: really missing -> install", Tailscale.NextStep(cliFailed, onDisk: false) == TailscaleStep.Install);
    Check("tailscale: signed out -> sign in", Tailscale.NextStep(signedOut, onDisk: false) == TailscaleStep.SignIn);
    Check("tailscale: stopped -> connect", Tailscale.NextStep(stopped, onDisk: true) == TailscaleStep.Connect);
    Check("tailscale: running -> nothing", Tailscale.NextStep(running, onDisk: true) == TailscaleStep.None);
    Check("join code: files here -> join straight away", !Tailscale.NeedsInstall(cliFailed, onDisk: true) && !Tailscale.NeedsInstall(signedOut, onDisk: false));
    Check("join code: install only when really missing", Tailscale.NeedsInstall(cliFailed, onDisk: false));
    Check("tailscale says: trimmed", Tailscale.Says("  failed to connect\n to local tailscaled \r\n") == "failed to connect to local tailscaled" && Tailscale.Says(" ") is null && Tailscale.Says(new string('x', 300))!.Length == 201);

    TsFix First(List<TsRow> rows) => rows.FirstOrDefault(r => !r.Ok && r.Fix != TsFix.None)?.Fix ?? TsFix.None;
    var none = Tailscale.Checklist(new TsFacts(false, "missing", false, cliFailed), true);
    Check("check: not installed -> Install only", none.Count == 1 && First(none) == TsFix.Install);
    var svc = Tailscale.Checklist(new TsFacts(true, "stopped", false, cliFailed), true);
    Check("check: service stopped -> Start it, never Install", First(svc) == TsFix.StartService && svc.All(r => r.Fix != TsFix.Install));
    var noApp = Tailscale.Checklist(new TsFacts(true, "running", false, cliFailed), true);
    Check("check: CLI failed, app closed -> open the app, error shown", First(noApp) == TsFix.StartApp && noApp.Any(r => r.Text.Contains("failed to connect to local tailscaled")));
    var cliOnly = Tailscale.Checklist(new TsFacts(true, "running", true, cliFailed), true);
    Check("check: CLI failed with the app open -> try again", First(cliOnly) == TsFix.Retry);
    Check("check: signed out -> sign in", First(Tailscale.Checklist(new TsFacts(true, "running", true, signedOut), true)) == TsFix.SignIn);
    Check("check: switched off -> connect", First(Tailscale.Checklist(new TsFacts(true, "running", true, stopped), false)) == TsFix.Connect);
    var friendNet = Tailscale.Checklist(new TsFacts(true, "running", true, running), false, peersOnline: 2, friendsWithApp: 1);
    Check("check: on a friend's network with MCserver friends -> all ok", friendNet.All(r => r.Ok) && friendNet.Any(r => r.Text == "Signed in as logan@gmail.com") && friendNet.Any(r => r.Text == "On bob@gmail.com's network"));
    var alone = Tailscale.Checklist(new TsFacts(true, "running", true, running with { Account = "logan@gmail.com", Tailnet = "logan@gmail.com" }), true, peersOnline: 0, friendsWithApp: 0, peersTotal: 0);
    var ownerFriendsOff = Tailscale.Checklist(new TsFacts(true, "running", true, running with { Account = "bob@gmail.com", Tailnet = "bob@gmail.com" }), true, peersOnline: 0, friendsWithApp: 0, peersTotal: 2);
    Check("check: owner whose friends are off -> all ok, no switch", ownerFriendsOff.All(r => r.Ok));
    Check("check: own network, nobody else -> switch to the friend's", First(alone) == TsFix.SwitchNetwork && alone.Any(r => r.Text.StartsWith("On your own network")));
    Check("check: connected, service seen but no files -> never Install", Tailscale.Checklist(new TsFacts(false, "running", true, running), false).All(r => r.Fix != TsFix.Install));
    Check("sc: running", Tailscale.ParseServiceState("SERVICE_NAME: Tailscale\n        TYPE               : 10  WIN32_OWN_PROCESS\n        STATE              : 4  RUNNING\n", 0) == "running");
    Check("sc: stopped", Tailscale.ParseServiceState("        STATE              : 1  STOPPED\n", 1062) == "stopped");
    Check("sc: missing", Tailscale.ParseServiceState("[SC] EnumQueryServicesStatus:OpenService FAILED 1060:", 1060) == "missing");
    Check("sc: unknown", Tailscale.ParseServiceState("", 5) is null);
}

// The join and status paths against a fake tailscale CLI (a .cmd script), as a friend's PC would see them.
{
    var fake = Path.Combine(tmp, "fake-tailscale");
    Directory.CreateDirectory(fake);
    var cli = Path.Combine(fake, "tailscale.cmd");
    string Json(string state, string tailnet, string login) =>
        "{\"BackendState\":\"" + state + "\",\"Self\":{\"UserID\":1,\"HostName\":\"logan-pc\",\"TailscaleIPs\":[\"100.90.1.2\"]},\"User\":{\"1\":{\"LoginName\":\"" + login + "\"}},\"CurrentTailnet\":{\"Name\":\"" + tailnet + "\"},\"Peer\":{}}";
    // status prints the file "status.txt" (exit code from "status.code"); ip prints "ip.txt"; login prints "login.txt" and,
    // when "login.ok" exists, swaps status.txt for "after.txt".
    File.WriteAllText(cli, "@echo off\r\n" +
        "set D=%~dp0\r\n" +
        "if \"%~1\"==\"status\" ( type \"%D%status.txt\" & if exist \"%D%status.code\" exit /b 1\r\n exit /b 0 )\r\n" +
        "if \"%~1\"==\"ip\" ( if exist \"%D%ip.txt\" ( type \"%D%ip.txt\" & exit /b 0 ) else ( echo no ip 1>&2 & exit /b 1 ) )\r\n" +
        "if \"%~1\"==\"login\" ( type \"%D%login.txt\" 1>&2 & if exist \"%D%login.ok\" ( copy /y \"%D%after.txt\" \"%D%status.txt\" >nul & exit /b 0 ) else ( exit /b 1 ) )\r\n" +
        "exit /b 1\r\n");
    void Set(string name, string? text) { var f = Path.Combine(fake, name); if (text is null) File.Delete(f); else File.WriteAllText(f, text); }
    Tailscale.CliOverride = cli;
    Tailscale.JoinWaitSeconds = 3;
    try
    {
        // JSON with a warning line first: connected, signed in, on their own network.
        Set("status.txt", "Warning: client version \"1.80\" != tailscaled server version \"1.82\"\r\n" + Json("Running", "logan@gmail.com", "logan@gmail.com"));
        var (own, _) = await Tailscale.QueryAsync();
        Check("fake cli: warning then JSON reads as connected", own is { Installed: true, LoggedIn: true, Ip: "100.90.1.2", Account: "logan@gmail.com", Tailnet: "logan@gmail.com", Problem: null });
        Check("fake cli: own network -> next step is the friend's network", Tailscale.Checklist(new TsFacts(true, "running", true, own), Tailscale.LooksLikeOwner(own), 0, 0)
            .First(r => !r.Ok).Fix == TsFix.SwitchNetwork);

        // Logged out.
        Set("status.txt", Json("NeedsLogin", "", ""));
        var (outSt, _) = await Tailscale.QueryAsync();
        Check("fake cli: logged out -> installed, sign in", outSt is { Installed: true, LoggedIn: false, BackendState: "NeedsLogin" }
            && Tailscale.Checklist(new TsFacts(true, "running", true, outSt), true).First(r => !r.Ok).Fix == TsFix.SignIn);

        // CLI failing with text, not JSON; nothing from "ip" either.
        Set("status.txt", "failed to connect to local tailscaled; it doesn't appear to be running");
        Set("status.code", "1");
        var (bad, _) = await Tailscale.QueryAsync();
        Check("fake cli: non-JSON failure keeps what Tailscale said", !bad.LoggedIn && bad.Problem is { } pr && pr.Contains("doesn't appear to be running"));
        Check("fake cli: non-JSON failure never means download", Tailscale.Checklist(new TsFacts(true, "running", false, bad), true).All(r => r.Fix != TsFix.Install));

        // Same failure, but "tailscale ip" still answers: it's connected.
        Set("ip.txt", "100.90.1.2");
        var (viaIp, _) = await Tailscale.QueryAsync();
        Check("fake cli: status fails but ip answers -> connected", viaIp is { LoggedIn: true, Ip: "100.90.1.2" });
        Set("ip.txt", null); Set("status.code", null);

        // Join refused for a Windows user who isn't Tailscale's owner: asks for admin, doesn't fail outright.
        var code = Fake.Ts + "auth-kTEST123CNTRL-abcdefghijklmnop";
        Set("status.txt", Json("Running", "logan@gmail.com", "logan@gmail.com"));
        Set("login.txt", "checkprefs access denied: You are not the server owner. Access is denied.");
        var denied = await Tailscale.JoinAsync(code);
        Check("fake cli: not the owner -> needs admin", denied is { Ok: false, NeedsAdmin: true });

        // Join from their own network to the friend's: login switches, then it's connected there.
        Set("login.txt", "Success.");
        Set("login.ok", "1");
        Set("after.txt", Json("Running", "bob@gmail.com", "logan@gmail.com"));
        var joined = await Tailscale.JoinAsync(code);
        var (after, _) = await Tailscale.QueryAsync();
        Check("fake cli: join switches to the friend's network", joined.Ok && after.Tailnet == "bob@gmail.com" && !Tailscale.LooksLikeOwner(after));

        // An expired code says so.
        Set("login.ok", null);
        Set("login.txt", "backend error: invalid key: API key does not exist");
        Check("fake cli: used code says so", (await Tailscale.JoinAsync(code)) is { Ok: false, NeedsAdmin: false, Error: { } er } && er.Contains("already used"));
    }
    finally { Tailscale.CliOverride = null; Tailscale.JoinWaitSeconds = 30; }
}

// 0.9.8: BlueMap set up by itself for the host.
{
    var d = Path.Combine(tmp, "bm-pack");
    Directory.CreateDirectory(Path.Combine(d, "mods"));
    Check("bluemap: not there", !BlueMap.IsInstalled(d));
    File.WriteAllText(Path.Combine(d, "mods", "BlueMap-5.7-neoforge.jar"), "jar");
    Check("bluemap: found by its jar", BlueMap.IsInstalled(d));
    var core = Path.Combine(d, "config", "bluemap", "core.conf");
    Check("bluemap: core.conf made when missing", BlueMap.AcceptDownload(d) is not null && File.ReadAllText(core).Contains("accept-download: true"));
    Check("bluemap: nothing to do when it's on", BlueMap.AcceptDownload(d) is null);
    var original = "# BlueMap core\r\n# By changing this to true you accept Mojang's EULA\r\naccept-download: false\r\nrender-thread-count: 1\r\n";
    File.WriteAllText(core, original);
    BlueMap.AcceptDownload(d);
    var after = File.ReadAllText(core);
    Check("bluemap: false switched to true, the rest kept", after.Contains("accept-download: true\r\n") && !after.Contains("accept-download: false") && after.Contains("render-thread-count: 1") && after.Contains("# BlueMap core"));
    Check("bluemap: original kept as a backup", File.ReadAllText(core + BlueMap.BackupSuffix) == original);
    File.WriteAllText(core, "render-thread-count: 2\n");
    BlueMap.AcceptDownload(d);
    Check("bluemap: key added when missing", File.ReadAllText(core) == "render-thread-count: 2\naccept-download: true\n");
    Check("bluemap: backup never overwritten", File.ReadAllText(core + BlueMap.BackupSuffix) == original);
    Check("bluemap: port defaults to 8100", BlueMap.ReadPort(d) == 8100);
    var web = Path.Combine(d, "config", "bluemap", "webserver.conf");
    File.WriteAllText(web, "enabled: true\n# port: 9000\nwebroot: \"bluemap/web\"\nport: 8123\n");
    Check("bluemap: port read from webserver.conf", BlueMap.ReadPort(d) == 8123);
    File.WriteAllText(web, "port: 99999\n");
    Check("bluemap: silly port ignored", BlueMap.ReadPort(d) == 8100);
    Check("bluemap: firewall rule only for Tailscale", BlueMap.RuleArgs(8100).Contains("localport=8100") && BlueMap.RuleArgs(8100).Contains("remoteip=100.64.0.0/10,fd7a:115c:a1e0::/48"));
}

// 0.9.8: shared waypoints, kept in the world folder.
{
    var d = Path.Combine(Paths.Packs, "wp");
    Directory.CreateDirectory(Path.Combine(d, "mods"));
    File.WriteAllText(Path.Combine(d, "pack-meta.json"), System.Text.Json.JsonSerializer.Serialize(
        new PackMeta { Slug = "wp", Title = "Waypoint Pack", McVersion = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.77", InstalledAt = "2026-01-01T00:00:00Z" }, Http.JsonOpts));
    JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();
    var (w1, rev1, e1) = Waypoints.Add(d, O("{\"name\":\" Base \",\"x\":10.7,\"y\":64,\"z\":-20.2}"), "Steve");
    Check("waypoints: added with defaults", e1 is null && w1 is { Name: "Base", X: 10, Y: 64, Z: -21, Dimension: "minecraft:overworld", Author: "Steve" } && w1.Color.StartsWith('#') && w1.CreatedAt > 0 && rev1 == 1);
    Check("waypoints: kept in the world folder", File.Exists(Path.Combine(d, "world", Waypoints.FileName)));
    var (w2, rev2, _) = Waypoints.Add(d, O("{\"name\":\"Nether hub\",\"x\":1,\"y\":70,\"z\":2,\"dimension\":\"minecraft:the_nether\",\"color\":\"#00FF00\"}"), "not a name!");
    Check("waypoints: dimension, colour, bad author dropped", w2 is { Dimension: "minecraft:the_nether", Color: "#00ff00", Author: null } && rev2 == 2);
    string? Err(string json) => Waypoints.Parse(O(json), null).error;
    Check("waypoints: no name refused", Err("{\"x\":1,\"y\":1,\"z\":1}") is not null && Err("{\"name\":\"  \",\"x\":1,\"y\":1,\"z\":1}") is not null);
    Check("waypoints: text coordinates refused", Err("{\"name\":\"a\",\"x\":\"1\",\"y\":1,\"z\":1}") is not null);
    Check("waypoints: outside the world refused", Err("{\"name\":\"a\",\"x\":40000000,\"y\":1,\"z\":1}") is not null && Err("{\"name\":\"a\",\"x\":1,\"y\":9000,\"z\":1}") is not null);
    Check("waypoints: odd dimension and colour refused", Err("{\"name\":\"a\",\"x\":1,\"y\":1,\"z\":1,\"dimension\":\"../x\"}") is not null && Err("{\"name\":\"a\",\"x\":1,\"y\":1,\"z\":1,\"color\":\"red\"}") is not null);
    Check("waypoints: long name refused", Err("{\"name\":\"" + new string('a', 33) + "\",\"x\":1,\"y\":1,\"z\":1}") is not null);
    var (list, rev) = Waypoints.Load(d);
    Check("waypoints: load", list.Count == 2 && rev == 2 && list[0].Id == w1!.Id);
    Check("waypoints: remove", Waypoints.Remove(d, w1!.Id) is (true, 3) && Waypoints.Load(d).list.Single().Id == w2!.Id);
    Check("waypoints: remove unknown", Waypoints.Remove(d, "nope") is (false, 3) && !Waypoints.Remove(d, null).removed);
    var dirty = JsonNode.Parse("[{\"id\":\"ok1\",\"name\":\"A\",\"x\":1,\"y\":2,\"z\":3,\"dimension\":\"minecraft:overworld\",\"color\":\"#112233\",\"author\":\"Bob\",\"createdAt\":5},{\"id\":\"../x\",\"name\":\"B\",\"x\":1,\"y\":2,\"z\":3},{\"id\":\"ok2\",\"name\":\"C\",\"x\":\"no\",\"y\":2,\"z\":3},5]");
    var clean = Waypoints.FromJson(dirty);
    Check("waypoints: a friend's list is checked again", clean.Count == 1 && clean[0] is { Id: "ok1", Author: "Bob", CreatedAt: 5 });

    // The host answers friends' WAYPOINTS messages for the pack it hosts, if that pack is shared with them.
    var host = new AppCore();
    JsonObject Msg(string op, string slug, string ip, JsonObject? wp = null) => new()
    {
        ["type"] = "WAYPOINTS", ["op"] = op, ["packSlug"] = slug, ["remoteIp"] = ip, ["author"] = "Logan", ["waypoint"] = wp,
    };
    Check("waypoints msg: other types passed on", host.HandleWaypointsMessage(new() { ["type"] = "INVITE" }) is null);
    var notHosting = host.HandleWaypointsMessage(Msg("list", "wp", "100.90.1.3"))!;
    Check("waypoints msg: refused when not hosting", (string?)notHosting["type"] == "WAYPOINTS_RESP" && (bool?)notHosting["ok"] == false);
    host.Handoff.SetLocalHost("wp");
    var added = host.HandleWaypointsMessage(Msg("add", "wp", "100.90.1.3", O("{\"name\":\"Village\",\"x\":100,\"y\":70,\"z\":200}")))!;
    Check("waypoints msg: friend adds on the host", (bool?)added["ok"] == true && (string?)added["waypoint"]?["author"] == "Logan" && added["waypoints"]!.AsArray().Count == 2 && (long?)added["rev"] == 4);
    Check("waypoints msg: wrong pack refused", (bool?)host.HandleWaypointsMessage(Msg("list", "secret", "100.90.1.3"))!["ok"] == false);
    PackSharing.Set(host.Settings, "wp", false, new[] { new ShareTarget { Name = "logan-pc", Ip = "100.90.1.2" } });
    Check("waypoints msg: pack not shared with the asker refused", (bool?)host.HandleWaypointsMessage(Msg("list", "wp", "100.90.1.3"))!["ok"] == false);
    Check("waypoints msg: shared friend allowed", (bool?)host.HandleWaypointsMessage(Msg("list", "wp", "100.90.1.2"))!["ok"] == true);
    var pres = host.BuildPresence("100.90.1.2");
    Check("presence: host says the waypoints' rev", (long?)pres["hosting"]?["waypointsRev"] == 4 && pres["hosting"]?["map"] is null);
    Check("presence: private pack's rev hidden from others", host.BuildPresence("100.90.1.3")["hosting"]?["waypointsRev"] is null);
    PackSharing.Set(host.Settings, "wp", true, Array.Empty<ShareTarget>());

    // Locally (FM's /v2/waypoints): mine when hosting, refused for another pack while hosting.
    var mine = await host.WaypointsAsync(null, "list");
    Check("waypoints api: the hosted world", (bool?)mine["ok"] == true && (string?)mine["source"] == "here" && (string?)mine["pack"] == "wp" && mine["waypoints"]!.AsArray().Count == 2);
    var other = await host.WaypointsAsync("secret", "add", O("{\"name\":\"x\",\"x\":1,\"y\":1,\"z\":1}"));
    Check("waypoints api: another pack waits for its turn", (bool?)other["ok"] == false);
    var bad = await host.WaypointsAsync(null, "add", O("{\"name\":\"x\"}"));
    Check("waypoints api: bad waypoint says why", (bool?)bad["ok"] == false && ((string?)bad["error"] ?? "").Contains("number"));
    var gone = await host.WaypointsAsync(null, "remove", id: (string?)added["waypoint"]?["id"]);
    Check("waypoints api: remove", (bool?)gone["ok"] == true && gone["waypoints"]!.AsArray().Count == 1);
    host.Handoff.ReleaseLocal();
    var saved = await host.WaypointsAsync("wp", "list");
    Check("waypoints api: nobody hosting reads the saved copy", (bool?)saved["ok"] == true && (string?)saved["source"] == "saved");
    Check("waypoints api: nobody hosting needs a pack", (bool?)(await host.WaypointsAsync(null, "list"))["ok"] == false);
    Check("waypoints api: bad slug refused", (bool?)(await host.WaypointsAsync("../x", "list"))["ok"] == false);

    // A friend's MCserver asks the host over the coordination port (a stand-in listener here, as a real MCserver may hold 25580).
    host.Handoff.SetLocalHost("wp");
    var fake = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    fake.Start();
    AppCore.PeerPort = ((IPEndPoint)fake.LocalEndpoint).Port;
    var serving = Task.Run(async () =>
    {
        for (int i = 0; i < 3; i++)
        {
            using var c = await fake.AcceptTcpClientAsync();
            var st = c.GetStream();
            var line = await Handoff.ReadLineAsync(st, 64 * 1024, TimeSpan.FromSeconds(5));
            var msg = JsonNode.Parse(line!)!.AsObject();
            msg["remoteIp"] = "127.0.0.1";
            var reply = host.HandleWaypointsMessage(msg) ?? new JsonObject { ["type"] = "ERROR" };
            await st.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
        }
    });
    var friend = new AppCore();
    friend.Handoff.MarkRemoteHost("127.0.0.1", "host-pc", "wp");
    var viaHost = await friend.WaypointsAsync(null, "add", O("{\"name\":\"Friend's base\",\"x\":5,\"y\":60,\"z\":5}"));
    Check("waypoints remote: add goes to the host", (bool?)viaHost["ok"] == true && (string?)viaHost["source"] == "host" && (string?)viaHost["pack"] == "wp"
        && (string?)viaHost["waypoint"]?["name"] == "Friend's base" && Waypoints.Load(d).list.Any(w => w.Name == "Friend's base"));
    var listed = await friend.WaypointsAsync("wp", "list");
    Check("waypoints remote: list from the host", (bool?)listed["ok"] == true && listed["waypoints"]!.AsArray().Count == 2 && (long?)listed["rev"] == Waypoints.Load(d).rev);
    var refusedRemote = await friend.WaypointsAsync(null, "remove", id: "nope");
    Check("waypoints remote: host's no comes back", (bool?)refusedRemote["ok"] == false && ((string?)refusedRemote["error"] ?? "").Contains("isn't there"));
    await serving;
    fake.Stop();
    var offline = await friend.WaypointsAsync(null, "list");
    Check("waypoints remote: last list kept when the host doesn't answer", (bool?)offline["ok"] == true && (bool?)offline["stale"] == true && offline["waypoints"]!.AsArray().Count == 2);
    Check("waypoints remote: no add when the host doesn't answer", (bool?)(await friend.WaypointsAsync(null, "add", O("{\"name\":\"x\",\"x\":1,\"y\":1,\"z\":1}")))["ok"] == false);
    AppCore.PeerPort = Handoff.CoordPort;
    host.Handoff.ReleaseLocal();

    // Map for friends: only a Tailscale host address and a sane port.
    Check("map: friend's map url", host.MapFor(false, "100.90.1.2", O("{\"port\":8100,\"ready\":true}")) is { } fm
        && (string?)fm["url"] == "http://100.90.1.2:8100/" && (bool?)fm["ready"] == true);
    Check("map: none from an older host", host.MapFor(false, "100.90.1.2", null) is null);
    Check("map: bad port or address refused", host.MapFor(false, "100.90.1.2", O("{\"port\":70000}")) is null
        && host.MapFor(false, "8.8.8.8", O("{\"port\":8100}")) is null
        && host.MapFor(false, "100.90.1.2", O("{\"port\":\"8100; rm\"}")) is null);
    Check("map: none when not hosting", host.MapFor(true, null, null) is null && host.CurrentMap() is null);

    // Presence lines for FM's online list and pop-ups.
    Check("presence line: playing", AppCore.PresenceLine(true, "Mono", true) == "Playing in Mono");
    Check("presence line: game, app, closed", AppCore.PresenceLine(true, null, true) == "In Minecraft" && AppCore.PresenceLine(true, null, false) == "In MCserver" && AppCore.PresenceLine(false, "Mono", true) == "Offline");
    Check("pack title: ours, else the slug", host.PackTitleFrom("wp", null) == "Waypoint Pack" && host.PackTitleFrom("unknown", null) == "unknown");
}

// 0.9.9: browsing (packs, shaders, project details) and shader packs kept in the pack.
{
    JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    // Images only from Modrinth's and CurseForge's image hosts.
    Check("image: modrinth cdn kept", Browse.SafeImage("https://cdn.modrinth.com/data/x/images/a.webp") == "https://cdn.modrinth.com/data/x/images/a.webp");
    Check("image: forgecdn kept", Browse.SafeImage("https://media.forgecdn.net/attachments/1/2/a.png") is not null);
    Check("image: others dropped", Browse.SafeImage("http://cdn.modrinth.com/a.png") is null && Browse.SafeImage("https://evil.example/a.png") is null
        && Browse.SafeImage("https://cdn.modrinth.com.evil.example/a.png") is null && Browse.SafeImage("https://user@cdn.modrinth.com/a.png") is null
        && Browse.SafeImage("https://cdn.modrinth.com:8443/a.png") is null && Browse.SafeImage("data:image/png;base64,AAAA") is null && Browse.SafeImage(null) is null);
    var many = Enumerable.Range(1, 9).Select(i => (string?)$"https://cdn.modrinth.com/g{i}.webp").Append("https://elsewhere.net/x.png").ToList();
    var gal = Browse.Gallery(many, "https://cdn.modrinth.com/g3.webp");
    Check("gallery: up to 6, featured first, no repeats, bad hosts dropped", gal.Count == 6 && gal[0].EndsWith("g3.webp") && gal.Distinct().Count() == 6 && gal.All(u => u.StartsWith("https://cdn.modrinth.com/")));

    // Versions and loaders from search hits.
    Check("versions: newest release, numbers not letters", Browse.NewestVersion(new[] { "1.21.10", "1.21.2", "1.21.11", "26.2-rc-1", "1.9" }) == "1.21.11"
        && Browse.NewestVersion(new[] { "1.20.1", "26.1", "26.1.2" }) == "26.1.2" && Browse.NewestVersion(new[] { "24w14a" }) == "24w14a" && Browse.NewestVersion(Array.Empty<string>()) is null);
    Check("versions: releases sorted, snapshots out", string.Join(",", Browse.Releases(new[] { "1.21.10", "1.21.2", "24w14a", "1.21", "26.3-rc-1" })) == "1.21,1.21.2,1.21.10");
    var ph = Browse.ParsePackHit(O("""
        {"project_id":"1KVo5zza","slug":"fabulously-optimized","title":"Fabulously Optimized","description":"d","downloads":5,"follows":7,
         "icon_url":"https://cdn.modrinth.com/data/1KVo5zza/icon.png","categories":["fabric","optimization","lightweight"],
         "display_categories":["fabric","optimization"],"versions":["1.21.1","1.21.10","1.20.1"],
         "gallery":["https://cdn.modrinth.com/a.webp","https://bad.example/b.png"],"featured_gallery":"https://cdn.modrinth.com/f.webp"}
        """));
    Check("pack hit: loader, newest version, categories", ph is { Loader: "fabric", McVersion: "1.21.10", Follows: 7, Downloads: 5 } && string.Join(",", ph.Categories) == "optimization");
    Check("pack hit: gallery featured first, safe only", string.Join(",", ph.Gallery) == "https://cdn.modrinth.com/f.webp,https://cdn.modrinth.com/a.webp");
    Check("pack hit: bad icon dropped", Browse.ParsePackHit(O("""{"project_id":"x","icon_url":"https://evil.example/i.png"}""")).Icon is null);
    Check("loader of: neoforge before forge", Browse.LoaderOf(new[] { "forge", "neoforge" }) == "neoforge" && Browse.LoaderOf(new[] { "magic" }) is null);

    // Modrinth's tag list: modpack categories (header categories only), shader categories and features.
    var tg9 = JsonNode.Parse("""
        [{"name":"adventure","project_type":"modpack","header":"categories"},{"name":"kitchen-sink","project_type":"modpack","header":"categories"},
         {"name":"fabric","project_type":"modpack","header":"loaders"},{"name":"adventure","project_type":"mod","header":"categories"},
         {"name":"realistic","project_type":"shader","header":"categories"},{"name":"shadows","project_type":"shader","header":"features"},
         {"name":"high","project_type":"shader","header":"performance impact"},{"name":"iris","project_type":"shader","header":"loaders"},
         {"name":"cursed","project_type":"shader","header":"categories"}]
        """)!.AsArray();
    var packChips = Browse.CategoriesFromTags(tg9, "modpack");
    Check("pack categories: modpack header categories only", string.Join(",", packChips.Select(c => c.Id)) == "adventure,kitchen-sink" && packChips[1].Name == "Kitchen sink");
    var shaderChips = Browse.CategoriesFromTags(tg9, "shader");
    Check("shader categories: categories then features, no loaders or cursed", string.Join(",", shaderChips.Select(c => c.Id)) == "realistic,shadows");
    Check("category check: known taken, unknown and odd refused", Browse.CheckCategory("Realistic", shaderChips, out var cc) && cc == "realistic"
        && !Browse.CheckCategory("potato", shaderChips, out _) && !Browse.CheckCategory("../x", Array.Empty<ModCategory>(), out _)
        && Browse.CheckCategory(null, shaderChips, out var none) && none is null && Browse.CheckCategory("anything", Array.Empty<ModCategory>(), out _));

    // Facets and urls.
    Check("pack facets: modpacks, category", Browse.PackFacets(null).ToJsonString() == """[["project_type:modpack"]]"""
        && Browse.PackFacets("magic").ToJsonString() == """[["project_type:modpack"],["categories:magic"]]""");
    Check("shader facets: version, loader, category", Browse.ShaderFacets("1.21.1", "iris", "realistic").ToJsonString()
        == """[["project_type:shader"],["versions:1.21.1"],["categories:iris"],["categories:realistic"]]""");
    Check("shader search loader: iris unless only OptiFine", Browse.ShaderSearchLoader(null) == "iris" && Browse.ShaderSearchLoader("oculus") == "iris"
        && Browse.ShaderSearchLoader("iris") == "iris" && Browse.ShaderSearchLoader("optifine") == "optifine");
    var purl = Browse.SearchUrl(Browse.PackFacets(null), "", null, 40);
    Check("pack search: empty q is popular (downloads), paged", purl.Contains("index=downloads") && purl.Contains("offset=40") && purl.Contains("limit=20") && purl.Contains("query=&"));
    Check("pack search: text is relevance unless sorted", Browse.SearchUrl(Browse.PackFacets(null), "create", null, 0).Contains("index=relevance")
        && Browse.SearchUrl(Browse.PackFacets(null), "create", "updated", 0).Contains("index=updated"));

    // Search body checks.
    Check("browse body: fine", MCserver.UI.FmApi.CheckBrowse(O("""{"q":" sky ","offset":20,"sort":"follows","category":"adventure"}"""), packChips, out var bq, out var bo, out var bs, out var bc) is null
        && bq == "sky" && bo == 20 && bs == "follows" && bc == "adventure");
    Check("browse body: empty is fine", MCserver.UI.FmApi.CheckBrowse(O("{}"), packChips, out var eq, out var eo, out var es, out var ec) is null && eq == "" && eo == 0 && es is null && ec is null);
    Check("browse body: bad ones refused", MCserver.UI.FmApi.CheckBrowse(O("""{"sort":"price"}"""), packChips, out _, out _, out _, out _) is not null
        && MCserver.UI.FmApi.CheckBrowse(O("""{"offset":-1}"""), packChips, out _, out _, out _, out _) is not null
        && MCserver.UI.FmApi.CheckBrowse(O("""{"offset":"5"}"""), packChips, out _, out _, out _, out _) is not null
        && MCserver.UI.FmApi.CheckBrowse(O("""{"category":"technology"}"""), packChips, out _, out _, out _, out _) is not null
        && MCserver.UI.FmApi.CheckBrowse(O("""{"q":5}"""), packChips, out _, out _, out _, out _) is not null);

    // Mod hits get gallery, follows, updated, author.
    var mh = ModBrowser.ParseHit(JsonNode.Parse("""
        {"project_id":"AANobbMI","slug":"sodium","title":"Sodium","follows":12,"date_modified":"2026-12-01T00:00:00Z","author":"jellysquid3",
         "gallery":["https://cdn.modrinth.com/s.webp","javascript:alert(1)"],"categories":["fabric"]}
        """)!);
    Check("mod hit: gallery, follows, updated, author", string.Join(",", mh.Gallery) == "https://cdn.modrinth.com/s.webp" && mh.Follows == 12
        && mh.Updated == "2026-12-01T00:00:00Z" && mh.Author == "jellysquid3");
    var cfh = CurseForge.ParseHit(O("""
        {"id":238222,"slug":"jei","name":"JEI","summary":"s","downloadCount":9,"dateModified":"2026-11-01T00:00:00Z","authors":[{"name":"mezz"}],
         "screenshots":[{"url":"https://media.forgecdn.net/attachments/1/a.png","thumbnailUrl":"https://media.forgecdn.net/attachments/thumbnails/1/a.png"},{"url":"https://evil.example/b.png"}]}
        """), new Dictionary<int, string>());
    Check("curseforge hit: screenshots, updated, author, no follows", string.Join(",", cfh.Gallery) == "https://media.forgecdn.net/attachments/1/a.png"
        && cfh.Updated == "2026-11-01T00:00:00Z" && cfh.Author == "mezz" && cfh.Follows is null);

    // Shader hits.
    var sh = Browse.ParseProjectHit(O("""
        {"project_id":"HVnmMxH1","slug":"complementary-reimagined","title":"Complementary","author":"EminGT","follows":3,"downloads":4,
         "display_categories":["colored-lighting","iris","optifine","vanilla-like"],"date_modified":"2026-12-03T00:00:00Z",
         "icon_url":"https://cdn.modrinth.com/i.webp","gallery":["https://cdn.modrinth.com/1.webp"]}
        """));
    Check("shader hit: categories without loaders, author, gallery", string.Join(",", sh.Categories) == "colored-lighting,vanilla-like" && sh.Author == "EminGT"
        && sh.Gallery.Count == 1 && sh.Updated is not null && sh.Icon is not null);

    // Project details: Modrinth.
    var mp = Browse.ParseModrinthProject(O("""
        {"id":"AANobbMI","slug":"sodium","project_type":"mod","title":"Sodium","description":"fast","body":"# Sodium\nIt is fast.",
         "icon_url":"https://cdn.modrinth.com/data/AANobbMI/icon.webp","downloads":10,"followers":20,"categories":["optimization"],"additional_categories":["fabric","utility"],
         "license":{"id":"LicenseRef-Polyform-Shield-1.0.0","name":"","url":"https://github.com/x/LICENSE"},"updated":"2026-12-08T00:00:00Z","published":"2021-01-03T00:00:00Z",
         "source_url":"https://github.com/CaffeineMC/sodium","issues_url":"javascript:alert(1)","wiki_url":null,"discord_url":"https://caffeinemc.net/discord",
         "client_side":"required","server_side":"unsupported",
         "game_versions":["1.16.5","1.20.1","1.21","1.21.1","1.21.2","1.21.10","1.21.11","26.1","26.2-rc-1","26.2","26.3"],
         "gallery":[{"url":"https://cdn.modrinth.com/g1_350.webp","raw_url":"https://cdn.modrinth.com/g1.webp","featured":false,"title":"One","ordering":1},
                    {"url":"https://cdn.modrinth.com/g2_350.webp","raw_url":"https://cdn.modrinth.com/g2.webp","featured":true,"title":"Two","description":"d","ordering":2},
                    {"url":"https://evil.example/g3.png","featured":false,"ordering":0}]}
        """));
    Check("project: basics", (string?)mp["id"] == "AANobbMI" && (string?)mp["body"] == "# Sodium\nIt is fast." && (long?)mp["follows"] == 20 && (string?)mp["clientSide"] == "required");
    Check("project: gallery featured first, raw urls, bad host dropped", mp["gallery"]!.AsArray().Count == 2 && (string?)mp["gallery"]![0]!["url"] == "https://cdn.modrinth.com/g2.webp"
        && (string?)mp["gallery"]![0]!["title"] == "Two");
    Check("project: categories without loaders", mp["categories"]!.ToJsonString() == """["optimization","utility"]""");
    Check("project: last 8 game versions, releases, newest last", mp["gameVersions"]!.ToJsonString() == """["1.21","1.21.1","1.21.2","1.21.10","1.21.11","26.1","26.2","26.3"]""");
    Check("project: links https only, page made", (string?)mp["links"]!["page"] == "https://modrinth.com/mod/sodium" && (string?)mp["links"]!["issues"] is null
        && (string?)mp["links"]!["source"] == "https://github.com/CaffeineMC/sodium");
    Check("project: license name falls back to id", (string?)mp["license"]!["name"] == "LicenseRef-Polyform-Shield-1.0.0");
    var big = Browse.ParseModrinthProject(O("{\"id\":\"x\",\"body\":\"" + new string('a', 70000) + "\"}"));
    Check("project: body capped at 60000", ((string?)big["body"])!.Length == Browse.BodyMax);
    Check("project ids: checked", Browse.IsProjectId("AANobbMI", "modrinth") && Browse.IsProjectId("sodium", "modrinth") && !Browse.IsProjectId("../x/y", "modrinth")
        && !Browse.IsProjectId("a b", "modrinth") && Browse.IsProjectId("238222", "curseforge") && !Browse.IsProjectId("jei", "curseforge") && !Browse.IsProjectId("", "modrinth"));

    // CurseForge HTML description to plain markdown-ish text.
    var cfHtml = """
        <h2>About <b>JEI</b></h2><p>Shows&nbsp;items &amp; recipes.<br>Second line.</p>
        <script>alert(1)</script><style>p{}</style><!-- note -->
        <ul><li>One <i>thing</i></li><li><a href="https://example.com/a?x=1&amp;y=2">the wiki</a></li></ul>
        <p>See <a href='javascript:alert(1)'>this</a> and <a href="https://x.example/(p)">parens</a>.</p>
        <p><img src="https://media.forgecdn.net/a.png"><iframe src="https://youtube.com/x"></iframe>Done</p>
        """;
    var cfText = Browse.HtmlToText(cfHtml);
    Check("html: heading as #", cfText.StartsWith("## About JEI\n\n"));
    Check("html: paragraphs, br, entities", cfText.Contains("Shows items & recipes.\nSecond line."));
    Check("html: list items as -", cfText.Contains("- One thing\n- [the wiki](https://example.com/a?x=1&y=2)"));
    Check("html: only http(s) links kept, parens escaped", cfText.Contains("See this and [parens](https://x.example/(p%29).") && !cfText.Contains("javascript"));
    Check("html: scripts, styles, comments, images, iframes gone", !cfText.Contains("alert") && !cfText.Contains("p{}") && !cfText.Contains("note") && !cfText.Contains("<") && cfText.EndsWith("Done"));
    Check("html: no runs of blank lines", !cfText.Contains("\n\n\n"));
    var cp = Browse.ParseCurseForgeProject(O("""
        {"id":238222,"slug":"jei","name":"JEI","summary":"Items","downloadCount":5,"thumbsUpCount":3,"classId":6,"logo":{"thumbnailUrl":"https://media.forgecdn.net/avatars/thumbnails/1/a.png"},
         "screenshots":[{"url":"https://media.forgecdn.net/attachments/1/s.png","title":"S"},{"url":"https://evil.example/x.png"}],
         "categories":[{"name":"API and Library"}],"dateModified":"2026-11-01T00:00:00Z","dateReleased":"2015-11-01T00:00:00Z","authors":[{"name":"mezz"}],
         "links":{"websiteUrl":"https://www.curseforge.com/minecraft/mc-mods/jei","sourceUrl":"https://github.com/mezz/JustEnoughItems","issuesUrl":null},
         "latestFilesIndexes":[{"gameVersion":"1.21.1","modLoader":6},{"gameVersion":"1.20.1","modLoader":1}]}
        """), "<p>Hello <b>there</b></p>");
    Check("curseforge project: details", (string?)cp["id"] == "238222" && (string?)cp["body"] == "Hello there" && (string?)cp["author"] == "mezz"
        && cp["gallery"]!.AsArray().Count == 1 && (string?)cp["icon"] is not null && (string?)cp["links"]!["page"] == "https://www.curseforge.com/minecraft/mc-mods/jei"
        && cp["gameVersions"]!.ToJsonString() == """["1.20.1","1.21.1"]""" && (string?)cp["projectType"] == "mod");
    Check("curseforge project: no description falls back to the summary", (string?)Browse.ParseCurseForgeProject(O("""{"id":1,"summary":"Sum"}"""), null)["body"] == "Sum");

    // Shader loader from the pack's mods.
    Check("shader loader: iris", Shaders.LoaderFrom(new[] { "sodium-fabric-0.6.jar", "iris-fabric-1.8.1+mc1.21.1.jar" }) == "iris");
    Check("shader loader: oculus", Shaders.LoaderFrom(new[] { "oculus-mc1.20.1-1.8.0.jar" }) == "oculus");
    Check("shader loader: optifine", Shaders.LoaderFrom(new[] { "OptiFine_1.20.1_HD_U_I6.jar" }) == "optifine");
    Check("shader loader: by project id", Shaders.LoaderFrom(new[] { "renamed.jar" }, new[] { Shaders.IrisId }) == "iris");
    Check("shader loader: none (irisflowers isn't iris)", Shaders.LoaderFrom(new[] { "irisflowers-1.0.jar", "sodium.jar" }) is null);
    Check("shader file names checked", Shaders.IsShaderFile("Complementary_r5.zip") && !Shaders.IsShaderFile("../x.zip") && !Shaders.IsShaderFile("a.jar")
        && !Shaders.IsShaderFile("sub/a.zip") && !Shaders.IsShaderFile(".zip") && !Shaders.IsShaderFile(null));

    // Shader packs in a pack: listed, synced into a launcher's game folder, removed, kept in mod snapshots.
    var sd = Path.Combine(Paths.Packs, "shady");
    Directory.CreateDirectory(Path.Combine(sd, "shaderpacks"));
    Directory.CreateDirectory(Path.Combine(sd, "client-mods"));
    File.WriteAllText(Path.Combine(sd, "client-mods", "iris-fabric-1.8.1+mc1.21.1.jar"), "iris");
    File.WriteAllText(Path.Combine(sd, "shaderpacks", "BSL_v8.zip"), "bsl");
    File.WriteAllText(Path.Combine(sd, "shaderpacks", "Complementary_r5.zip"), "comp");
    File.WriteAllText(Path.Combine(sd, "shaderpacks", "notes.txt"), "x");
    File.WriteAllText(Path.Combine(sd, Shaders.ListFile), """{"Complementary_r5.zip":{"projectId":"HVnmMxH1","title":"Complementary Reimagined"}}""");
    var sm = new PackMeta { Slug = "shady", Title = "Shady", McVersion = "1.21.1", Loader = "fabric", LoaderVersion = "0.16.5", InstalledAt = "2026-01-01T00:00:00Z" };
    Packs.WriteMeta(sd, sm);
    var sp = new InstalledPack("shady", sd, true, sm);
    var sl = Shaders.List(sp);
    Check("shaders: zips listed, names from the list", sl.Count == 2 && sl.Any(s => s is { File: "Complementary_r5.zip", ProjectId: "HVnmMxH1", Title: "Complementary Reimagined" })
        && sl.Any(s => s.File == "BSL_v8.zip" && s.Title == "BSL v8"));
    Check("shaders: pack's loader found in client-mods", Shaders.LoaderIn(sp) == "iris");

    var sgame = Path.Combine(tmp, "shader-game");
    Directory.CreateDirectory(Path.Combine(sgame, "shaderpacks"));
    File.WriteAllText(Path.Combine(sgame, "shaderpacks", "MyOwn.zip"), "mine");
    await Launchers.InstallPackAsync(sp, sgame);
    Check("shaders: put into the instance with the mods", File.Exists(Path.Combine(sgame, "shaderpacks", "BSL_v8.zip")) && File.Exists(Path.Combine(sgame, "shaderpacks", "Complementary_r5.zip"))
        && File.Exists(Path.Combine(sgame, "mods", "iris-fabric-1.8.1+mc1.21.1.jar")));

    var snapS = History.SnapshotMods(sp, "before removing BSL")!;
    var removedTitle = Shaders.Remove(sp, "BSL_v8.zip", "Logan");
    Check("shaders: removed, change recorded, pack bumped", removedTitle == "BSL v8" && !File.Exists(Path.Combine(sd, "shaderpacks", "BSL_v8.zip"))
        && ModBrowser.ReadChanges(sd).LastChange == "Logan removed BSL v8" && Packs.ReadMeta(sd)!.Revision > DateTimeOffset.Parse("2026-01-02"));
    Check("shaders: remove refuses odd names", Throws(() => Shaders.Remove(sp, "../pack-meta.json")) && Throws(() => Shaders.Remove(sp, "gone.zip")));
    Shaders.SyncInto(sp, sgame);
    Check("shaders: removed one leaves the instance, player's own stays", !File.Exists(Path.Combine(sgame, "shaderpacks", "BSL_v8.zip"))
        && File.Exists(Path.Combine(sgame, "shaderpacks", "Complementary_r5.zip")) && File.Exists(Path.Combine(sgame, "shaderpacks", "MyOwn.zip")));

    History.RestoreMods(new InstalledPack("shady", sd, true, Packs.ReadMeta(sd)), snapS.Id);
    Check("shaders: rollback brings the shader pack back", File.Exists(Path.Combine(sd, "shaderpacks", "BSL_v8.zip")) && File.Exists(Path.Combine(sd, "client-mods", "iris-fabric-1.8.1+mc1.21.1.jar")));

    // A snapshot from before 0.9.9 (no shader list in it) leaves shader packs alone.
    var oldSnap = Path.Combine(sd, "backups", "mods", "20250101-000000_old.zip");
    using (var z = new ZipArchive(File.Create(oldSnap), ZipArchiveMode.Create))
        using (var w = new StreamWriter(z.CreateEntry("client-mods/iris-fabric-1.8.1+mc1.21.1.jar").Open())) w.Write("iris");
    History.RestoreMods(new InstalledPack("shady", sd, true, Packs.ReadMeta(sd)), "20250101-000000_old");
    Check("shaders: old snapshot leaves shader packs alone", File.Exists(Path.Combine(sd, "shaderpacks", "BSL_v8.zip")) && File.Exists(Path.Combine(sd, "shaderpacks", "Complementary_r5.zip")));

    // Pack sharing sends shaderpacks (and the shader list) to friends.
    var szip = Path.Combine(tmp, "shady.zip");
    PackSync.ZipPack(sd, szip);
    using (var z = ZipFile.OpenRead(szip))
        Check("shaders: pack sharing sends shaderpacks and the list", z.GetEntry("shaderpacks/Complementary_r5.zip") is not null && z.GetEntry(Shaders.ListFile) is not null && z.GetEntry("backups/mods/20250101-000000_old.zip") is null);
}

// ------------------------------------------------------------------ skins (0.9.10)
{
    static byte[] Png(int w, int h, Func<int, int, uint> color)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = color(x, y); int i = (y * w + x) * 4;
                px[i] = (byte)c; px[i + 1] = (byte)(c >> 8); px[i + 2] = (byte)(c >> 16); px[i + 3] = (byte)(c >> 24);
            }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var ms = new MemoryStream(); enc.Save(ms); return ms.ToArray();
    }
    static uint At(byte[] px, int x, int y) { int i = (y * 64 + x) * 4; return (uint)(px[i + 3] << 24 | px[i + 2] << 16 | px[i + 1] << 8 | px[i]); }

    // Old 64x32 skins: left arm and leg are mirrored copies of the right ones, an all-opaque hat goes clear.
    var legacyPng = Png(64, 32, (x, y) => (x, y) switch
    {
        (44, 20) => 0xFFFF0000u, (47, 20) => 0xFF00FF00u, (4, 20) => 0xFF0000FFu, (40, 20) => 0xFFFFFF00u,
        _ => 0xFF808080u,
    });
    var conv = SkinImage.Decode(legacyPng, out var wasLegacy);
    Check("skin 64x32: decodes and is converted", conv is not null && wasLegacy);
    Check("skin 64x32: left arm front is the right arm mirrored", At(conv!, 39, 52) == 0xFFFF0000 && At(conv, 36, 52) == 0xFF00FF00);
    Check("skin 64x32: left leg front is the right leg mirrored", At(conv, 23, 52) == 0xFF0000FF);
    Check("skin 64x32: arm outer side lands on the left arm's outer side", At(conv, 43, 52) == 0xFFFFFF00);
    Check("skin 64x32: all-opaque hat made clear (Notch's hack)", (At(conv, 40, 8) >> 24) == 0);
    var keepHat = SkinImage.Decode(Png(64, 32, (x, y) => x == 33 && y == 1 ? 0u : 0xFF808080u))!;
    Check("skin 64x32: hat with a clear pixel is kept", (At(keepHat, 40, 8) >> 24) == 255);
    var holed = SkinImage.Decode(Png(64, 32, (x, y) => (x, y) == (10, 10) ? 0x00000000u : 0xFF808080u))!;
    Check("skin 64x32: base layer forced opaque", (At(holed, 10, 10) >> 24) == 255);
    var full = Png(64, 64, (x, y) => (x, y) == (5, 60) ? 0xFF123456u : 0x80808080u);
    Check("skin 64x64: decodes unchanged", SkinImage.Decode(full, out var l2) is { } fp && !l2 && At(fp, 5, 60) == 0xFF123456 && At(fp, 0, 0) == 0x80808080);
    Check("skin: other sizes refused", !SkinImage.IsValidPng(Png(32, 32, (_, _) => 0xFF000000u)) && !SkinImage.IsValidPng(Png(128, 128, (_, _) => 0xFF000000u)));
    Check("skin: not a png refused", !SkinImage.IsValidPng(System.Text.Encoding.ASCII.GetBytes("GIF89a nope")) && !SkinImage.IsValidPng(null));
    var noisy = Png(64, 64, (x, y) => (uint)(x * 7919 + y * 104729) * 2654435761u | 0xFF000000u);
    var huge = noisy.Concat(new byte[SkinImage.MaxPngBytes]).ToArray();
    Check("skin: over 64 KB refused", huge.Length > SkinImage.MaxPngBytes && !SkinImage.IsValidPng(huge));
    Check("skin: encode/decode round trip", SkinImage.Decode(SkinImage.Encode(SkinImage.Decode(full)!)) is { } rt && At(rt, 5, 60) == 0xFF123456);

    // Mirror painting: the matching pixel on the other arm/leg, or the other half of the head/body.
    Check("mirror: right arm front → left arm front", SkinLayout.Mirror(44, 20, false) == (39, 52) && SkinLayout.Mirror(47, 25, false) == (36, 57));
    Check("mirror: arm outer sides swap", SkinLayout.Mirror(40, 20, false) == (43, 52) && SkinLayout.Mirror(48, 21, false) == (35, 53));
    Check("mirror: arm top and back", SkinLayout.Mirror(44, 16, false) == (39, 48) && SkinLayout.Mirror(52, 20, false) == (47, 52));
    Check("mirror: legs", SkinLayout.Mirror(4, 20, false) == (23, 52) && SkinLayout.Mirror(0, 20, false) == (27, 52));
    Check("mirror: sleeves and pants", SkinLayout.Mirror(44, 36, false) == (55, 52) && SkinLayout.Mirror(4, 36, false) == (7, 52));
    Check("mirror: slim arms (3 wide)", SkinLayout.Mirror(44, 20, true) == (38, 52) && SkinLayout.Mirror(46, 20, true) == (36, 52));
    Check("mirror: head and body halves", SkinLayout.Mirror(8, 8, false) == (15, 8) && SkinLayout.Mirror(20, 20, false) == (27, 20) && SkinLayout.Mirror(0, 8, false) == (23, 8));
    Check("mirror: unused texture has none", SkinLayout.Mirror(0, 0, false) is null && SkinLayout.Mirror(60, 20, false) is null);
    var involutive = true;
    foreach (var slimArms in new[] { false, true })
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
            if (SkinLayout.Mirror(x, y, slimArms) is { } m && SkinLayout.Mirror(m.x, m.y, slimArms) != (x, y)) involutive = false;
    Check("mirror: mirroring twice gets back to the same pixel", involutive);
    Check("layout: parts and unused space", SkinLayout.PartAt(10, 10, false)?.Name == "Head" && SkinLayout.PartAt(42, 10, false)?.Name == "Hat"
        && !SkinLayout.IsUsed(0, 0, false) && SkinLayout.IsUsed(55, 20, false) && !SkinLayout.IsUsed(55, 20, true));
    Check("layout: face of a pixel", SkinLayout.FaceAt(21, 25, false) is { } bf && bf.part.Name == "Body" && bf.face == "front" && (bf.x, bf.y, bf.w, bf.h) == (20, 20, 8, 12));

    // A ray hit on the 3D model: texture coordinates (and barycentric mixes) to the pixel.
    Check("uv → pixel", SkinLayout.UvToPixel(44.5 / 64, 20.5 / 64) == (44, 20) && SkinLayout.UvToPixel(0, 0) == (0, 0) && SkinLayout.UvToPixel(1, 1) == (63, 63));
    Check("uv → pixel: clamped", SkinLayout.UvToPixel(-0.2, 1.7) == (0, 63));
    Check("hit → pixel: barycentric", SkinLayout.HitToPixel((8.02 / 64, 8.02 / 64), (15.98 / 64, 8.02 / 64), (15.98 / 64, 15.98 / 64), 0.75, 0.125, 0.125) == (10, 9));
    Check("hit → pixel: a vertex", SkinLayout.HitToPixel((20.02 / 64, 20.02 / 64), (27.98 / 64, 20.02 / 64), (27.98 / 64, 31.98 / 64), 0, 0, 1) == (27, 31));

    // Saved skins and wearing one.
    Skins.ResetForTests();
    var redPng = Png(64, 64, (x, y) => SkinLayout.IsUsed(x, y, false) && !(SkinLayout.PartAt(x, y, false)?.Outer ?? true) ? 0xFFC62828u : 0u);
    var id1 = Skins.Save(null, "Red hoodie", redPng, false);
    var id2 = Skins.Save(null, "  ", full, true);
    Check("skins: saved with short ids", id1.Length == 8 && id2.Length == 8 && Skins.List().Count == 2 && Skins.List()[1].Name == "My skin" && Skins.List()[1].Slim);
    Check("skins: index file", File.Exists(Path.Combine(Paths.Skins, "saved", "skins.json")) && File.Exists(Path.Combine(Paths.Skins, "saved", id1 + ".png")));
    Check("skins: none worn yet", Skins.Current() is null && Skins.PresenceField() is null);
    Skins.Rename(id2, "Grey");
    var dup = Skins.Duplicate(id1);
    Check("skins: rename, duplicate", Skins.List().Any(s => s.Name == "Grey") && dup is not null && Skins.List().Any(s => s.Id == dup && s.Name == "Red hoodie copy"));
    Skins.Use(id1);
    Check("skins: wearing one", Skins.Current() is { } cur && cur.hash == SkinImage.Sha1(redPng) && Skins.PresenceField() is { } pf && (string?)pf["hash"] == cur.hash && (bool?)pf["slim"] == false);
    Check("skins: refuses a non-skin", Throws(() => Skins.Save(null, "x", new byte[] { 1, 2, 3 }, false)));
    Skins.Delete(dup!);
    Check("skins: delete", Skins.List().Count == 2 && !File.Exists(Path.Combine(Paths.Skins, "saved", dup + ".png")));

    // SKIN between friends.
    JsonObject Ask(string? ip, string? name) => Skins.HandlePeerMessage(new JsonObject { ["type"] = "SKIN", ["name"] = name, ["remoteIp"] = ip }, "Billhe")!;
    Check("SKIN: other messages ignored", Skins.HandlePeerMessage(new JsonObject { ["type"] = "PRESENCE", ["remoteIp"] = "100.64.0.2" }, "Billhe") is null);
    var good = Ask("100.70.1.2", "billhe");
    Check("SKIN: trusted friend gets the png", (bool?)good["ok"] == true && (string?)good["type"] == "SKIN_RESP" && (string?)good["hash"] == SkinImage.Sha1(redPng)
        && Convert.FromBase64String((string)good["png"]!).SequenceEqual(redPng));
    Check("SKIN: untrusted address refused", (bool?)Ask("192.168.1.20", "Billhe")["ok"] == false && (bool?)Ask("8.8.8.8", "Billhe")["ok"] == false && (bool?)Ask(null, "Billhe")["ok"] == false);
    Check("SKIN: someone else's name refused", (bool?)Ask("100.70.1.2", "Steve")["ok"] == false);
    Check("SKIN reply: valid one accepted", Skins.ValidateReply(good, SkinImage.Sha1(redPng)) is { } vr && vr.SequenceEqual(redPng));
    Check("SKIN reply: wrong hash refused", Skins.ValidateReply(good, new string('0', 40)) is null);
    JsonObject Reply(byte[] png) => new() { ["type"] = "SKIN_RESP", ["ok"] = true, ["png"] = Convert.ToBase64String(png), ["slim"] = false, ["hash"] = SkinImage.Sha1(png) };
    Check("SKIN reply: too big refused", Skins.ValidateReply(Reply(huge), SkinImage.Sha1(huge)) is null);
    var bad = Png(32, 32, (_, _) => 0xFF000000u);
    Check("SKIN reply: not a skin refused", Skins.ValidateReply(Reply(bad), SkinImage.Sha1(bad)) is null
        && Skins.ValidateReply(Reply(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5 }), SkinImage.Sha1(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5 })) is null);
    Check("SKIN reply: junk refused", Skins.ValidateReply(JsonNode.Parse("{\"type\":\"SKIN_RESP\",\"ok\":true,\"png\":\"%%%\"}"), "x") is null && Skins.ValidateReply(null, "x") is null);
    Skins.Use(null);
    Check("SKIN: no custom skin, no answer", (bool?)Ask("100.70.1.2", "Billhe")["ok"] == false && Skins.Current() is null);

    // Fetching a friend's skin: a fake friend on loopback answers SKIN; the hash in presence decides.
    var friendPng = Png(64, 64, (x, y) => SkinLayout.IsUsed(x, y, false) ? 0xFF1E60C8u : 0u);
    var fl = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    fl.Start();
    Skins.PeerPort = ((IPEndPoint)fl.LocalEndpoint).Port;
    var asked = 0;
    var serving = Task.Run(async () =>
    {
        while (true)
        {
            System.Net.Sockets.TcpClient c;
            try { c = await fl.AcceptTcpClientAsync(); } catch { return; }
            using (c)
            {
                var st = c.GetStream();
                var line = await Handoff.ReadLineAsync(st, 64 * 1024, TimeSpan.FromSeconds(5));
                asked++;
                var req = JsonNode.Parse(line!)!.AsObject();
                var reply = (string?)req["name"] == "Friend" ? Reply(friendPng) : new JsonObject { ["type"] = "SKIN_RESP", ["ok"] = false };
                reply["type"] = "SKIN_RESP";
                await st.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            }
        }
    });
    var fHash = SkinImage.Sha1(friendPng);
    JsonNode Pres(string name, string? hash) => JsonNode.Parse($"{{\"mcName\":\"{name}\"" + (hash is null ? "" : $",\"skin\":{{\"hash\":\"{hash}\",\"slim\":true}}") + "}")!;
    await Skins.SyncFriendsAsync(new[] { ("127.0.0.1", (JsonNode?)Pres("Friend", fHash)), ("127.0.0.1", (JsonNode?)Pres("NoSkin", null)) });
    Check("friend skins: fetched once and cached", asked == 1 && File.Exists(Skins.FriendPng(fHash)) && Skins.FriendSkins().TryGetValue("friend", out var fs) && fs.hash == fHash && fs.slim);
    await Skins.SyncFriendsAsync(new[] { ("127.0.0.1", (JsonNode?)Pres("Friend", fHash)) });
    Check("friend skins: same hash isn't fetched again", asked == 1);
    var liar = new string('a', 40);
    await Skins.SyncFriendsAsync(new[] { ("127.0.0.1", (JsonNode?)Pres("Friend", fHash)), ("127.0.0.1", (JsonNode?)Pres("Liar", liar)) });
    Check("friend skins: png that doesn't match the hash is dropped", asked == 2 && !File.Exists(Skins.FriendPng(liar)) && !Skins.FriendSkins().ContainsKey("Liar"));
    await Skins.SyncFriendsAsync(new[] { ("192.168.1.9", (JsonNode?)Pres("Lan", new string('b', 40))), ("127.0.0.1", (JsonNode?)Pres("Friend", "../../evil")) });
    Check("friend skins: untrusted address or bad hash never asked", asked == 2 && !Skins.FriendSkins().ContainsKey("Lan") && !Skins.FriendSkins().ContainsKey("Friend"));
    await Skins.SyncFriendsAsync(new[] { ("127.0.0.1", (JsonNode?)Pres("Friend", fHash)) });
    Skins.Use(id1);
    var st2 = Skins.StatusJson("Billhe");
    Check("/v2/skins: me and friends", (bool?)st2["ok"] == true && (string?)st2["skins"]?["Friend"]?["hash"] == fHash && (bool?)st2["skins"]?["Friend"]?["slim"] == true
        && (string?)st2["skins"]?["Billhe"]?["hash"] == SkinImage.Sha1(redPng));
    Check("/v2/skins/<name>: pngs", Skins.PngFor("Friend", "Billhe")!.SequenceEqual(friendPng) && Skins.PngFor("billhe", "Billhe")!.SequenceEqual(redPng)
        && Skins.PngFor("Nobody", "Billhe") is null && Skins.PngFor("../x", "Billhe") is null);
    Check("/v2/skins/<name>: path parsing", LocalLink.SkinName("/v2/skins/Friend") == "Friend" && LocalLink.SkinName("/v2/skins/Friend.png?x=1") == "Friend"
        && LocalLink.SkinName("/v2/skins/../../x") is null && LocalLink.SkinName("/v2/skins/") is null && LocalLink.SkinName("/v2/skinsX") is null);
    fl.Stop();
    await serving;
    Skins.PeerPort = Handoff.CoordPort;
    Skins.Use(null);
    Skins.ResetForTests();
}

// 0.9.11: mod versions, snapshots, crash auto-fix
await ModFixTests.RunAsync(Check, tmp);

// 0.9.16: mod updates, backups while hosting, TPS, what's new
HostingTests.Run(Check, tmp);

// 0.9.18: bringing mods over, hosting check
await TransferTests.RunAsync(Check, tmp);

// 0.9.21: friend profiles, badges, favorite and curated mods
await ProfileTests.RunAsync(Check, tmp);

// 0.9.22: importing a whole modpack
await ImportTests.RunAsync(Check, tmp);

// 0.9.26: the Packs page order and Popular on Modrinth
await PacksPageTests.RunAsync(Check);

// 0.9.29: a mod's details window in the Mods tab
ModDetailsTests.Run(Check);

try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

// Made-up Tailscale keys for the tests. The prefix is kept apart from the rest so GitHub's
// secret scanning doesn't mistake these placeholders for real keys. Never put a real key here.
static class Fake { public const string Ts = "tskey-"; }
