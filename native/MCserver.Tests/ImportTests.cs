using System.Net.Http;
using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using MCserver.Core;

/// <summary>0.9.21 checks: importing a whole modpack (what kind of file it is, CurseForge modpacks, files found on the PC).</summary>
static class ImportTests
{
    static string Zip(string path, params (string name, string text)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);
        using var z = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
            using (var w = new StreamWriter(z.CreateEntry(name).Open())) w.Write(text);
        return path;
    }

    const string Manifest = """
{
  "minecraft": { "version": "1.21.1", "modLoaders": [ { "id": "neoforge-21.1.172", "primary": true } ], "recommendedRam": 8192 },
  "manifestType": "minecraftModpack", "manifestVersion": 1,
  "name": "All the Mods 10 - ATM10", "version": "4.2", "author": "ATMTeam",
  "files": [
    { "projectID": 1, "fileID": 101, "required": true },
    { "projectID": 2, "fileID": 102, "required": true },
    { "projectID": 3, "fileID": 103, "required": true },
    { "projectID": 4, "fileID": 104, "required": true },
    { "projectID": 5, "fileID": 105, "required": true },
    { "projectID": 6, "fileID": 106, "required": false },
    { "projectID": 1, "fileID": 101, "required": true }
  ],
  "overrides": "overrides"
}
""";

    static string CfFile(long id, string name, string? url, string versions, string? sha1 = null) =>
        "{\"data\":{\"id\":" + id + ",\"fileName\":\"" + name + "\",\"downloadUrl\":" + (url is null ? "null" : "\"" + url + "\"") +
        ",\"gameVersions\":" + versions + ",\"hashes\":[" + (sha1 is null ? "" : "{\"algo\":1,\"value\":\"" + sha1 + "\"}") + "]}}";

    public static async Task RunAsync(Action<string, bool> check, string tmp)
    {
        bool Throws(Func<Task> a) { try { a().GetAwaiter().GetResult(); return false; } catch { return true; } }

        // ---------------------------------------------------------------- loader ids
        check("import: neoforge id", Packs.ParseCfLoaderId("neoforge-21.1.172", "1.21.1") == ("neoforge", "21.1.172"));
        check("import: 1.20.1 NeoForge id with the game version in it", Packs.ParseCfLoaderId("neoforge-1.20.1-47.1.106", "1.20.1") == ("neoforge", "47.1.106"));
        check("import: forge, fabric and quilt ids", Packs.ParseCfLoaderId("forge-47.3.0", "1.20.1") == ("forge", "47.3.0")
            && Packs.ParseCfLoaderId("fabric-0.16.9", "1.21.1") == ("fabric", "0.16.9") && Packs.ParseCfLoaderId("quilt-0.26.0", "1.21.1") == ("quilt", "0.26.0"));
        check("import: unknown or odd loader ids are refused", Packs.ParseCfLoaderId("liteloader-1.0", "1.12.2") is null
            && Packs.ParseCfLoaderId("forge-", "1.20.1") is null && Packs.ParseCfLoaderId(null, "1.20.1") is null && Packs.ParseCfLoaderId("forge-../x", "1.20.1") is null);

        // ---------------------------------------------------------------- manifest
        var m = Packs.ReadCfManifest(JsonNode.Parse(Manifest)!, "fallback");
        check("import: manifest name, version and Minecraft", m.Name == "All the Mods 10 - ATM10" && m.Version == "4.2" && m.McVersion == "1.21.1");
        check("import: manifest loader and memory", m.Loader == "neoforge" && m.LoaderVersion == "21.1.172" && m.RecommendedRamMb == 8192);
        check("import: manifest files, optional ones marked", m.Files.Count == 7 && m.Files.Count(f => !f.Required) == 1 && m.Overrides == "overrides");
        check("import: a pack with no loader is refused", Throws(() => Task.Run(() => Packs.ReadCfManifest(JsonNode.Parse("""{"minecraft":{"version":"1.21.1","modLoaders":[]},"files":[]}""")!, "x"))));
        check("import: overrides can't climb out", Packs.ReadCfManifest(JsonNode.Parse("""{"minecraft":{"version":"1.21.1","modLoaders":[{"id":"fabric-0.16.9"}]},"files":[],"overrides":"../../x"}""")!, "x").Overrides == "overrides");
        check("import: no name falls back to the file's", Packs.ReadCfManifest(JsonNode.Parse("""{"minecraft":{"version":"1.21.1","modLoaders":[{"id":"fabric-0.16.9"}]},"files":[]}""")!, "My Pack").Name == "My Pack");

        // ---------------------------------------------------------------- what kind of file
        var dir = Path.Combine(tmp, "import-kinds");
        var mr = Zip(Path.Combine(dir, "a.zip"), ("modrinth.index.json", """{"formatVersion":1,"game":"minecraft","name":"X","files":[],"dependencies":{"minecraft":"1.21.1"}}"""));
        var cf = Zip(Path.Combine(dir, "b.zip"), ("manifest.json", Manifest), ("overrides/config/x.toml", "a=1"));
        var prism = Zip(Path.Combine(dir, "c.zip"), ("ATM10/instance.cfg", "name=ATM10"), ("ATM10/mmc-pack.json", "{}"));
        var junk = Zip(Path.Combine(dir, "d.zip"), ("readme.txt", "hi"));
        File.WriteAllText(Path.Combine(dir, "e.zip"), "not a zip");
        check("import: a .mrpack named .zip is still a .mrpack", Packs.KindOf(mr) == PackFileKind.Mrpack);
        check("import: a CurseForge modpack", Packs.KindOf(cf) == PackFileKind.CurseForge);
        check("import: a Prism instance export", Packs.KindOf(prism) == PackFileKind.PrismInstance);
        check("import: other zips and broken files aren't packs", Packs.KindOf(junk) == PackFileKind.Unknown && Packs.KindOf(Path.Combine(dir, "e.zip")) == PackFileKind.Unknown);
        check("import: a Prism export says what to do instead", Throws(() => Packs.ImportFileAsync(prism, _ => { })));
        check("import: a junk zip is refused", Throws(() => Packs.ImportFileAsync(junk, _ => { })));

        // ---------------------------------------------------------------- folders
        check("import: jars go to mods, players-only ones to client-mods", Packs.CfFolderFor("a.jar", new[] { "1.21.1", "NeoForge", "Client", "Server" }, null) == "mods"
            && Packs.CfFolderFor("b.jar", new[] { "1.21.1", "Client" }, null) == ModBrowser.ClientModsFolder);
        check("import: resource packs and shaders by CurseForge class", Packs.CfFolderFor("r.zip", Array.Empty<string>(), 12) == "resourcepacks"
            && Packs.CfFolderFor("s.zip", Array.Empty<string>(), 6552) == Shaders.Folder && Packs.CfFolderFor("w.zip", Array.Empty<string>(), 17) is null);

        // ---------------------------------------------------------------- fetching the files
        var oldGet = CurseForge.Get; var oldDl = Packs.DownloadFile;
        try
        {
            // A blocked file that's already on this PC (e.g. the same pack in the CurseForge app).
            var lookIn = Path.Combine(tmp, "import-pc", "mods");
            Directory.CreateDirectory(lookIn);
            File.WriteAllText(Path.Combine(lookIn, "c-1.0.jar"), "the real c");
            var cSha = Http.Sha1Of(Path.Combine(lookIn, "c-1.0.jar"));
            File.WriteAllText(Path.Combine(lookIn, "d-1.0.jar"), "a different d");   // same name, different file: not used

            var fake = new Dictionary<string, string>
            {
                ["/v1/mods/1/files/101"] = CfFile(101, "a-1.0.jar", "https://edge.forgecdn.net/files/1/1/a-1.0.jar", """["1.21.1","NeoForge"]"""),
                ["/v1/mods/2/files/102"] = CfFile(102, "b-1.0.jar", "https://mediafilez.forgecdn.net/files/1/2/b-1.0.jar", """["1.21.1","NeoForge","Client"]"""),
                ["/v1/mods/3/files/103"] = CfFile(103, "c-1.0.jar", null, """["1.21.1"]""", cSha),
                ["/v1/mods/4/files/104"] = CfFile(104, "d-1.0.jar", null, """["1.21.1"]""", "0000000000000000000000000000000000000000"),
                ["/v1/mods/4"] = """{"data":{"id":4,"name":"Dee Mod","classId":6,"links":{"websiteUrl":"https://www.curseforge.com/minecraft/mc-mods/dee"}}}""",
                ["/v1/mods/5/files/105"] = CfFile(105, "pretty.zip", "https://edge.forgecdn.net/files/1/5/pretty.zip", "[]"),
                ["/v1/mods/5"] = """{"data":{"id":5,"name":"Pretty Pack","classId":12}}""",
                ["/v1/mods/7/files/107"] = CfFile(107, "evil-host.jar", "https://example.com/evil.jar", "[]"),
                ["/v1/mods/7"] = """{"data":{"id":7,"name":"Wrong Host"}}""",
            };
            var calls = new System.Collections.Concurrent.ConcurrentBag<string>();
            CurseForge.Reset();
            CurseForge.Get = p => { calls.Add(p); return fake.TryGetValue(p, out var t) ? Task.FromResult(JsonNode.Parse(t)!) : throw new HttpRequestException("no fake for " + p); };
            var downloads = new System.Collections.Concurrent.ConcurrentBag<string>();
            Packs.DownloadFile = (url, dest, sha1) => { downloads.Add(url); File.WriteAllText(dest, "from " + url); return Task.CompletedTask; };

            var packDir = Path.Combine(Paths.Packs, "import-test");
            Directory.CreateDirectory(packDir);
            var withWrongHost = m with { Files = m.Files.Append(new CfFile(7, 107, true)).ToList() };
            var r = await Packs.FetchCurseForgeFilesAsync(withWrongHost, packDir, new[] { lookIn }, _ => { });
            check("import: downloads go to mods and client-mods", File.Exists(Path.Combine(packDir, "mods", "a-1.0.jar")) && File.Exists(Path.Combine(packDir, ModBrowser.ClientModsFolder, "b-1.0.jar")));
            check("import: a resource pack goes to resourcepacks", File.Exists(Path.Combine(packDir, "resourcepacks", "pretty.zip")));
            check("import: a blocked file found on the PC is copied in", File.ReadAllText(Path.Combine(packDir, "mods", "c-1.0.jar")) == "the real c" && r.FromPc == 1);
            check("import: a same-named file with another hash isn't used", !File.Exists(Path.Combine(packDir, "mods", "d-1.0.jar")));
            check("import: what's still missing is listed with its page", r.Missing.Any(x => x.Title == "Dee Mod" && x.FileName == "d-1.0.jar" && x.Url == "https://www.curseforge.com/minecraft/mc-mods/dee"));
            check("import: only CurseForge's own hosts are downloaded from", !downloads.Any(u => u.Contains("example.com")) && r.Missing.Any(x => x.Title == "Wrong Host"));
            check("import: optional and repeated files are skipped", !calls.Contains("/v1/mods/6/files/106") && downloads.Count(u => u.EndsWith("a-1.0.jar")) == 1);
            check("import: counts and records (for friends' copies)", r.Files == 4 && r.Added.Count == 3
                && r.Added.All(a => a.Source == "curseforge" && a.FileId is not null) && r.Added.Any(a => a.Path == "mods/a-1.0.jar" && a.ProjectId == "1"));

            // CurseForge switched off: a clear message, not a half-made pack of errors.
            CurseForge.Reset();
            CurseForge.Get = _ => throw new CurseForgeUnavailableException("CurseForge isn't set up yet.");
            var msg = "";
            try { await Packs.FetchCurseForgeFilesAsync(m, packDir, Array.Empty<string>(), _ => { }); }
            catch (Exception e) { msg = e.Message; }
            check("import: CurseForge off says so", msg.Contains("CurseForge can't be reached"));
        }
        finally { CurseForge.Get = oldGet; Packs.DownloadFile = oldDl; CurseForge.Reset(); }
    }
}
