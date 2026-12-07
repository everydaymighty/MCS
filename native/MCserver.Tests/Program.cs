using System.IO;
using System.IO.Compression;
using System.Net;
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

Check("zip-slip refused", Throws(() => SafePath.SafeExtract(MakeZip(new() { ["../evil.txt"] = "x" }), Path.Combine(tmp, "x"))));
Check("zip-slip left nothing", !File.Exists(Path.Combine(tmp, "evil.txt")));

// Updates
Check("0.7.0 newer than 0.6.0", AppCore.IsNewer("v0.7.0", "0.6.0"));
Check("0.6.0 not newer than 0.7.0", !AppCore.IsNewer("v0.6.0", "0.7.0"));

// Handoff + world sync, C# to C#, over loopback
var h1 = new Handoff();
var ws1 = new WorldSync();
var receivedSlug = "";
ws1.Received += s => receivedSlug = s;
h1.IncomingHandoff = msg =>
{
    ws1.ExpectWorld((string)msg["remoteIp"]!, (string)msg["packSlug"]!);
    return Task.FromResult((true, new System.Text.Json.Nodes.JsonObject { ["worldSyncPort"] = WorldSync.Port }));
};
h1.PresenceProvider = () => new() { ["mcName"] = "Steve" };
h1.Start();
ws1.StartReceiver();

var pres = await Handoff.SendAsync("127.0.0.1", new() { ["type"] = "PRESENCE" });
Check("presence answers", (string?)pres?["mcName"] == "Steve");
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

// Join/leave tracking
var srv = new MinecraftServer();
var handle = typeof(MinecraftServer).GetMethod("HandleLine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
handle.Invoke(srv, new object[] { "[12:00:00] [Server thread/INFO]: Alex joined the game" });
handle.Invoke(srv, new object[] { "[12:00:01] [Server thread/INFO] [minecraft/MinecraftServer]: Bob joined the game" });
handle.Invoke(srv, new object[] { "[12:00:02] [Server thread/INFO]: <Alex> Eve joined the game" });
handle.Invoke(srv, new object[] { "[12:00:03] [Server thread/INFO]: Alex left the game" });
Check("players tracked", string.Join(",", srv.Players) == "Bob");

Check("describe game", MinecraftClient.DescribeGame("Minecraft* 1.21.1 - Multiplayer (3rd-party Server)") == "Minecraft 1.21.1 · Multiplayer");

try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

