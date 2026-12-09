using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>What a version switch did.</summary>
public record SwapResult(string Title, string? From, string To, List<string> DepsAdded, string SnapshotId);

public record FixItem(string Title, string? ProjectId, string? File, string? From, string? To, string Reason);
public record FixFail(string Title, string? File, string Reason, bool CanTurnOff);

/// <summary>The last auto-fix of a pack, kept in .mcserver-snapshots/last-fix.json (FM reads it at /v2/mods/last-fix).</summary>
public class LastFix
{
    public DateTimeOffset At { get; set; }
    public string Pack { get; set; } = "";
    public string PackTitle { get; set; } = "";
    /// <summary>"server" (the hosted server stopped) or "game" (the player's game).</summary>
    public string Source { get; set; } = "server";
    /// <summary>fixed, partly (some fixed, some not), cannot (nothing to do but turn a mod off), repeat (same crash after a fix), locked (pack in use).</summary>
    public string Status { get; set; } = "fixed";
    public string Message { get; set; } = "";
    public List<FixItem> Fixed { get; set; } = new();
    public List<FixFail> CannotFix { get; set; } = new();
    public string? Snapshot { get; set; }
    public bool Undone { get; set; }
    public string Signature { get; set; } = "";
    public List<string> Problems { get; set; } = new();
}

/// <summary>
/// 0.9.11: switch a pack's mod to another Modrinth version (with a snapshot, hash checks and the
/// required dependencies), turn a mod off, and auto-fix the "needs another version" crashes loaders report.
/// </summary>
public static partial class ModFix
{
    public const string LastFixFile = "last-fix.json";
    public const string DisabledFolder = "disabled";

    /// <summary>A mod in the pack, with the mod ids its jar declares and its Modrinth version (when Modrinth knows the file).</summary>
    public class Installed
    {
        public ModEntry Entry { get; init; } = null!;
        public List<string> Ids { get; init; } = new();
        public string? JarVersion { get; init; }
        public ModVersionInfo? Version { get; set; }
        public string? Sha1 { get; init; }
        public string? ProjectId => Version?.ProjectId ?? Entry.ProjectId;
        /// <summary>The version to show: Modrinth's, else the jar's, else from the file name.</summary>
        public string ShownVersion => Version?.Short ?? (JarVersion is { Length: > 0 } jv && !jv.Contains("${") ? ModVersions.CoreVersion(jv) : ModVersions.CoreVersion(Path.GetFileNameWithoutExtension(Entry.FileName)));
        public bool IsOwnMod => Entry.FileName.StartsWith("mono-", StringComparison.OrdinalIgnoreCase) || Entry.FileName.StartsWith("mcserverlink-", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ what's installed

    /// <summary>Mod ids (and version) a jar declares: fabric.mod.json (+provides), quilt.mod.json, [neoforge.]mods.toml.</summary>
    public static (List<string> ids, string? version) ReadJar(string jarPath)
    {
        var ids = new List<string>(); string? version = null;
        try
        {
            using var z = ZipFile.OpenRead(jarPath);
            if (z.GetEntry("fabric.mod.json") is { } fe)
            {
                using var s = fe.Open();
                var j = JsonNode.Parse(s, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if ((string?)j?["id"] is { } id) ids.Add(id);
                version ??= (string?)j?["version"];
                foreach (var p in j?["provides"]?.AsArray() ?? new JsonArray()) if ((string?)p is { } pid) ids.Add(pid);
            }
            if (z.GetEntry("quilt.mod.json") is { } qe)
            {
                using var s = qe.Open();
                var j = JsonNode.Parse(s, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if ((string?)j?["quilt_loader"]?["id"] is { } id) ids.Add(id);
                version ??= (string?)j?["quilt_loader"]?["version"];
            }
            foreach (var name in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
            {
                if (z.GetEntry(name) is not { } te) continue;
                using var r = new StreamReader(te.Open());
                var (tids, tv) = ParseModsToml(r.ReadToEnd());
                ids.AddRange(tids); version ??= tv;
            }
        }
        catch { }
        return (ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), version);
    }

    /// <summary>The modId (and version) of each [[mods]] block, not of the dependency blocks.</summary>
    internal static (List<string> ids, string? version) ParseModsToml(string toml)
    {
        var ids = new List<string>(); string? version = null; var inMods = false;
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inMods = Regex.IsMatch(line, @"^\[\[\s*mods\s*\]\]"); continue; }
            if (!inMods) continue;
            var m = Regex.Match(line, @"^modId\s*=\s*[""']([^""']+)[""']");
            if (m.Success) ids.Add(m.Groups[1].Value);
            var v = Regex.Match(line, @"^version\s*=\s*[""']([^""']+)[""']");
            if (v.Success) version ??= v.Groups[1].Value;
        }
        return (ids, version);
    }

    /// <summary>Every mod of the pack with its ids, hash and Modrinth version. Works offline (no versions then).</summary>
    public static async Task<List<Installed>> InstalledAsync(InstalledPack pack, CancellationToken ct = default)
    {
        var mods = ModBrowser.ListMods(pack);
        try { await ModBrowser.DescribeAsync(pack, mods); } catch { }
        var list = new List<Installed>();
        foreach (var m in mods)
        {
            var path = SafePath.SafeJoin(pack.Dir, m.Path);
            if (File.Exists(path))
            {
                var (ids, v) = ReadJar(path);
                string? sha = null; try { sha = Http.Sha1Of(path); } catch { }
                list.Add(new Installed { Entry = m, Ids = ids, JarVersion = v, Sha1 = sha });
            }
            else list.Add(new Installed { Entry = m, Sha1 = m.Sha1 });
        }
        try
        {
            var known = await ModVersions.ByHashesAsync(list.Select(i => i.Sha1).OfType<string>(), ct);
            foreach (var i in list) if (i.Sha1 is not null && known.TryGetValue(i.Sha1, out var v)) i.Version = v;
        }
        catch { }
        return list;
    }

    static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");

    /// <summary>The installed mod a loader means by this id or name (or file name).</summary>
    public static Installed? Find(IReadOnlyList<Installed> installed, string? id, string? name = null, string? file = null)
    {
        if (file is not null && installed.FirstOrDefault(i => i.Entry.FileName.Equals(file, StringComparison.OrdinalIgnoreCase)) is { } byFile) return byFile;
        if (id is { Length: > 0 })
        {
            if (installed.FirstOrDefault(i => i.Ids.Contains(id, StringComparer.OrdinalIgnoreCase)) is { } byId) return byId;
        }
        if (name is { Length: > 0 } && installed.FirstOrDefault(i => Norm(i.Entry.Title) == Norm(name)) is { } byName) return byName;
        if (id is { Length: > 0 })
        {
            // File names usually start with the mod id: sodium-fabric-0.5.8+mc1.20.4.jar
            var n = Norm(id);
            var hits = installed.Where(i => i.Ids.Count == 0 && Regex.IsMatch(i.Entry.FileName, "^" + Regex.Escape(id) + @"(?:[-_+ ]|\d|$)", RegexOptions.IgnoreCase)).ToList();
            if (hits.Count == 1) return hits[0];
            if (installed.FirstOrDefault(i => i.Ids.Count == 0 && Norm(i.Entry.Title) == n) is { } t) return t;
        }
        return null;
    }

    // ------------------------------------------------------------------ download with hash checks

    /// <summary>Download a Modrinth file and check both of Modrinth's hashes (SHA-1 while downloading, SHA-512 after).</summary>
    public static async Task DownloadVerifiedAsync(ModFileRef file, string dest, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var u) || u.Scheme != "https") throw new InvalidDataException($"Odd download address for {file.FileName}.");
        if (file.Sha1 is null && file.Sha512 is null) throw new InvalidDataException($"Modrinth gave no hash for {file.FileName}, so it can't be checked.");
        await Http.DownloadToAsync(file.Url, dest, null, file.Sha1, ct);
        if (file.Sha512 is { Length: > 0 })
        {
            string got;
            using (var f = File.OpenRead(dest)) got = Convert.ToHexString(SHA512.HashData(f)).ToLowerInvariant();
            if (!got.Equals(file.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(dest); } catch { }
                throw new InvalidDataException($"{file.FileName} didn't match Modrinth's SHA-512, so it wasn't used.");
            }
        }
    }

    // ------------------------------------------------------------------ swapping one mod

    /// <summary>Swap an installed mod for a Modrinth version inside a snapshot draft; adds its missing required mods.
    /// Doesn't write the mod list (the caller does, once). Returns the titles of the mods added.</summary>
    internal static async Task<List<string>> SwapCoreAsync(InstalledPack pack, ModSnapshots.Draft draft, ModBrowser.Changes changes,
        Installed inst, ModVersionInfo target, List<Installed> installed, Action<Progress>? onProgress, CancellationToken ct = default)
    {
        var mod = inst.Entry;
        var file = target.File ?? throw new InvalidOperationException($"{mod.Title} {target.Number} has no file to download.");
        onProgress?.Invoke(new("mods", $"getting {mod.Title} {target.Short}"));
        var oldAbs = SafePath.SafeJoin(pack.Dir, mod.Path);
        var exists = File.Exists(oldAbs);
        var folder = mod.Path.StartsWith(ModBrowser.ClientModsFolder + "/", StringComparison.OrdinalIgnoreCase) || (!exists && mod.ClientOnly) ? ModBrowser.ClientModsFolder : "mods";
        var newRel = $"{folder}/{Path.GetFileName(file.FileName)}";
        var staged = draft.Incoming(file.FileName);
        await DownloadVerifiedAsync(file, staged, ct);

        if (exists) draft.Save(mod.Path);
        if (!newRel.Equals(mod.Path, StringComparison.OrdinalIgnoreCase)) draft.Save(newRel);
        if (exists) File.Delete(oldAbs);
        var dest = SafePath.SafeJoin(pack.Dir, newRel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(staged, dest, true);
        draft.Added(newRel);
        Record(pack, changes, mod, newRel, target.ProjectId);
        inst.Version = target;
        return await AddRequiredAsync(pack, draft, changes, target, installed, onProgress, ct);
    }

    static void Record(InstalledPack pack, ModBrowser.Changes changes, ModEntry old, string newRel, string projectId)
    {
        changes.Added.RemoveAll(a => a.Path.Equals(old.Path, StringComparison.OrdinalIgnoreCase) || a.ProjectId == projectId);
        changes.Added.Add(new ModBrowser.AddedMod(newRel, projectId));
        // The pack's .mrpack list must skip the old file now, and never skip the new one.
        foreach (var f in ModBrowser.MrpackFiles(pack.Dir))
            if (Path.GetFileName((string)f["path"]!).Equals(old.FileName, StringComparison.OrdinalIgnoreCase)) changes.Removed.Add((string)f["path"]!);
        var newName = Path.GetFileName(newRel);
        changes.Removed.RemoveWhere(r => Path.GetFileName(r).Equals(newName, StringComparison.OrdinalIgnoreCase) && !r.Equals(old.Path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Required mods of a version that the pack doesn't have yet, with versions that fit the pack.</summary>
    static async Task<List<string>> AddRequiredAsync(InstalledPack pack, ModSnapshots.Draft draft, ModBrowser.Changes changes,
        ModVersionInfo version, List<Installed> installed, Action<Progress>? onProgress, CancellationToken ct)
    {
        var meta = pack.Meta!;
        var loaders = ModBrowser.LoadersFor(pack);
        var added = new List<string>();
        var have = installed.Select(i => i.ProjectId).OfType<string>().ToHashSet();
        have.Add(version.ProjectId);
        var queue = new Queue<ModDep>(version.Deps.Where(d => d.Type == "required" && d.ProjectId is not null));
        while (queue.Count > 0)
        {
            var dep = queue.Dequeue();
            if (!have.Add(dep.ProjectId!)) continue;
            var project = await ModVersions.ProjectAsync(dep.ProjectId!, ct);
            if (project is null) continue;   // not a mod (e.g. a resource pack); nothing to add here
            var (title, file, v) = await AddProjectAsync(pack, draft, changes, project.Value, null, dep.VersionId, onProgress, ct);
            added.Add(title);
            foreach (var d in v.Deps.Where(d => d.Type == "required" && d.ProjectId is not null)) queue.Enqueue(d);
            installed.Add(new Installed { Entry = new ModEntry(file, Path.GetFileName(file), null, file.StartsWith(ModBrowser.ClientModsFolder), false) { ProjectId = v.ProjectId, Title = title }, Version = v });
        }
        return added;
    }

    /// <summary>Put a Modrinth project into the pack (a version in range, or the asked one when it fits). Returns (title, path, version).</summary>
    internal static async Task<(string title, string path, ModVersionInfo version)> AddProjectAsync(InstalledPack pack, ModSnapshots.Draft draft, ModBrowser.Changes changes,
        (string id, string title, string serverSide, string slug) project, VersionRange? range, string? preferVersionId, Action<Progress>? onProgress, CancellationToken ct)
    {
        var meta = pack.Meta!;
        var loaders = ModBrowser.LoadersFor(pack);
        var versions = await ModVersions.ListAsync(project.id, meta.McVersion!, loaders, ct);
        var v = (preferVersionId is not null ? versions.FirstOrDefault(x => x.Id == preferVersionId && (range is null || range.Contains(x.Short))) : null)
            ?? ModVersions.Pick(versions, range)
            ?? throw new InvalidOperationException($"{project.title} has no version{(range is null ? "" : " " + range.Text)} for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}.");
        onProgress?.Invoke(new("mods", $"adding {project.title} {v.Short}"));
        var folder = project.serverSide == "unsupported" ? ModBrowser.ClientModsFolder : "mods";
        var rel = $"{folder}/{Path.GetFileName(v.File!.FileName)}";
        var staged = draft.Incoming(v.File.FileName);
        await DownloadVerifiedAsync(v.File, staged, ct);
        draft.Save(rel);
        var dest = SafePath.SafeJoin(pack.Dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(staged, dest, true);
        draft.Added(rel);
        changes.Added.RemoveAll(a => a.ProjectId == project.id);
        changes.Added.Add(new ModBrowser.AddedMod(rel, project.id));
        changes.Removed.RemoveWhere(r => Path.GetFileName(r).Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase));
        return (project.title, rel, v);
    }

    // ------------------------------------------------------------------ picked by hand

    /// <summary>Versions of one of the pack's mods that fit the pack, newest first, and which one is installed.</summary>
    public static async Task<(Installed mod, List<ModVersionInfo> versions)> VersionsAsync(InstalledPack pack, string modOrFile, CancellationToken ct = default)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var installed = await InstalledAsync(pack, ct);
        var inst = installed.FirstOrDefault(i => i.Entry.FileName.Equals(modOrFile, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(i => i.ProjectId == modOrFile)
            ?? throw new InvalidOperationException("That mod isn't in the pack.");
        if (inst.ProjectId is not { } pid)
            throw new InvalidOperationException(inst.Entry.Source == "curseforge" ? $"{inst.Entry.Title} came from CurseForge; versions can only be picked for Modrinth mods." : $"Modrinth doesn't know {inst.Entry.FileName}, so there are no versions to pick from.");
        return (inst, await ModVersions.ListAsync(pid, meta.McVersion!, ModBrowser.LoadersFor(pack), ct));
    }

    /// <summary>Switch one mod to a Modrinth version (by id). Snapshot first; undo with ModSnapshots.Rollback.</summary>
    public static async Task<SwapResult> SetVersionAsync(InstalledPack pack, string modOrFile, string versionId, string? who = null, Action<Progress>? onProgress = null, CancellationToken ct = default)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        if (!Regex.IsMatch(versionId, "^[A-Za-z0-9]{1,32}$")) throw new ArgumentException("That isn't a Modrinth version id.");
        var installed = await InstalledAsync(pack, ct);
        var inst = installed.FirstOrDefault(i => i.Entry.FileName.Equals(modOrFile, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(i => i.ProjectId == modOrFile)
            ?? throw new InvalidOperationException("That mod isn't in the pack.");
        var target = await ModVersions.GetAsync(versionId, ct);
        if (inst.ProjectId is { } pid && target.ProjectId != pid) throw new InvalidOperationException($"That version belongs to another mod, not {inst.Entry.Title}.");
        if (!ModVersions.Fits(target, meta.McVersion!, ModBrowser.LoadersFor(pack)))
            throw new InvalidOperationException($"{inst.Entry.Title} {target.Short} isn't for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}.");
        if (inst.Version?.Id == target.Id) throw new InvalidOperationException($"{inst.Entry.Title} {target.Short} is the one installed already.");
        var from = inst.ShownVersion;
        var draft = ModSnapshots.Begin(pack, $"{inst.Entry.Title} {from} → {target.Short}", "version");
        List<string> deps;
        try
        {
            var changes = ModBrowser.ReadChanges(pack.Dir);
            deps = await SwapCoreAsync(pack, draft, changes, inst, target, installed, onProgress, ct);
            changes.LastChange = $"{who ?? "Someone"} switched {inst.Entry.Title} to {target.Short}" + (deps.Count > 0 ? $" (and added {string.Join(", ", deps)})" : "");
            ModBrowser.WriteChanges(pack.Dir, changes);
            draft.Info.Changes.Add(new ModChange(inst.Entry.Title, from, target.Short));
            foreach (var d in deps) draft.Info.Changes.Add(new ModChange(d, null, "added", "needed"));
            draft.Commit();
        }
        catch { draft.Revert(); throw; }
        ModBrowser.Touch(pack);
        return new SwapResult(inst.Entry.Title, from, target.Short, deps, draft.Id);
    }

    /// <summary>Turn a mod off: its jar moves out of the pack (kept in .mcserver-snapshots/disabled and in the snapshot). Undo puts it back.</summary>
    public static ModSnapshotInfo TurnOff(InstalledPack pack, string file, string? who = null, string? reason = null)
    {
        var mod = ModBrowser.ListMods(pack).FirstOrDefault(m => m.FileName.Equals(file, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("That mod isn't in the pack.");
        var title = mod.Title != mod.FileName ? mod.Title : TitleFromFile(mod.FileName);
        var draft = ModSnapshots.Begin(pack, $"turned {title} off", "turn-off");
        try
        {
            var abs = SafePath.SafeJoin(pack.Dir, mod.Path);
            if (File.Exists(abs))
            {
                draft.Save(mod.Path);
                var off = Path.Combine(ModSnapshots.Root(pack.Dir), DisabledFolder);
                Directory.CreateDirectory(off);
                File.Move(abs, SafePath.SafeJoin(off, mod.FileName), true);
            }
            var changes = ModBrowser.ReadChanges(pack.Dir);
            changes.Added.RemoveAll(a => a.Path.Equals(mod.Path, StringComparison.OrdinalIgnoreCase));
            foreach (var f in ModBrowser.MrpackFiles(pack.Dir))
                if (Path.GetFileName((string)f["path"]!).Equals(mod.FileName, StringComparison.OrdinalIgnoreCase)) changes.Removed.Add((string)f["path"]!);
            changes.LastChange = $"{who ?? "Someone"} turned {title} off" + (reason is null ? "" : $" ({reason})");
            ModBrowser.WriteChanges(pack.Dir, changes);
            draft.Info.Changes.Add(new ModChange(title, null, "off", reason));
            draft.Commit();
        }
        catch { draft.Revert(); throw; }
        ModBrowser.Touch(pack);
        return draft.Info;
    }

    /// <summary>"sodium-fabric-0.5.8+mc1.20.4.jar" → "sodium-fabric", for jars Modrinth doesn't know.</summary>
    public static string TitleFromFile(string file)
    {
        var n = Path.GetFileNameWithoutExtension(file);
        var m = Regex.Match(n, @"^(.*?)[-_ ]+v?\d");
        return m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : n;
    }

    // ------------------------------------------------------------------ last fix

    public static LastFix? ReadLastFix(string packDir)
    {
        try
        {
            var f = Path.Combine(ModSnapshots.Root(packDir), LastFixFile);
            return File.Exists(f) ? JsonSerializer.Deserialize<LastFix>(File.ReadAllText(f), Http.JsonOpts) : null;
        }
        catch { return null; }
    }

    public static void WriteLastFix(string packDir, LastFix fix)
    {
        var root = ModSnapshots.Root(packDir);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, LastFixFile), JsonSerializer.Serialize(fix, Http.JsonOpts));
    }

    /// <summary>Mark the last fix undone when its snapshot is rolled back.</summary>
    public static void NoteRollback(string packDir, string snapshotId)
    {
        if (ReadLastFix(packDir) is { } f && f.Snapshot == snapshotId && !f.Undone) { f.Undone = true; WriteLastFix(packDir, f); }
    }
}
