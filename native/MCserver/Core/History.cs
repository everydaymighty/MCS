using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCserver.Core;

public record WorldBackup(string Id, DateTimeOffset At, string Label, long Size);
public record ModSnapshot(string Id, DateTimeOffset At, string Label, int Mods, string? LoaderVersion);

/// <summary>
/// A pack's history, kept on this PC only (under the pack's backups folder, which pack
/// sharing never sends):
///   backups/world/  the last few copies of the world, made when hosting stops and before a
///                   friend's world replaces ours, so a crash or a bad transfer never loses it.
///   backups/mods/   the pack's mod set before every change, for one-click rollback.
/// </summary>
public static partial class History
{
    public const int Keep = 5;
    /// <summary>0.9.16: backups made every so often while hosting are kept apart, so they never push out the others.</summary>
    public const int KeepWhileHosting = 6;
    public const string WhileHostingLabel = "while hosting";
    const string Stamp = "yyyyMMdd-HHmmss";

    static string WorldDir(string packDir) => Path.Combine(packDir, "backups", "world");
    static string ModsDir(string packDir) => Path.Combine(packDir, "backups", "mods");

    [GeneratedRegex(@"[^A-Za-z0-9 ]+")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"^\d{8}-\d{6}(_[A-Za-z0-9-]*)?$")]
    private static partial Regex IdPattern();

    public static bool IsSafeId(string? id) => id is not null && IdPattern().IsMatch(id);

    static string NewId(string label)
    {
        var clean = Unsafe().Replace(label, "").Trim();
        if (clean.Length > 48) clean = clean[..48].Trim();
        return DateTime.Now.ToString(Stamp) + "_" + clean.Replace(' ', '-');
    }

    static (DateTimeOffset at, string label) ParseId(string id)
    {
        var at = DateTime.TryParseExact(id[..15], Stamp, null, System.Globalization.DateTimeStyles.AssumeLocal, out var d) ? new DateTimeOffset(d) : DateTimeOffset.MinValue;
        var us = id.IndexOf('_');
        return (at, us > 0 ? id[(us + 1)..].Replace('-', ' ') : "");
    }

    public static bool IsWhileHosting(string id) => id.EndsWith("_" + WhileHostingLabel.Replace(' ', '-'), StringComparison.Ordinal);

    static void Prune(string dir)
    {
        var zips = Directory.GetFiles(dir, "*.zip").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList();
        var timed = zips.Where(z => IsWhileHosting(Path.GetFileNameWithoutExtension(z))).ToList();
        foreach (var old in zips.Except(timed).Skip(Keep).Concat(timed.Skip(KeepWhileHosting)))
            try { File.Delete(old); } catch { }
        foreach (var tmp in Directory.GetFiles(dir, "*.tmp"))
            try { File.Delete(tmp); } catch { }
    }

    // ------------------------------------------------------------------ worlds

    /// <summary>Zip a world folder (the pack's own world unless another is given). Null if there's no world.</summary>
    public static WorldBackup? BackupWorld(string packDir, string label, string? worldDir = null)
    {
        worldDir ??= Path.Combine(packDir, "world");
        if (!Directory.Exists(worldDir) || !Directory.EnumerateFileSystemEntries(worldDir).Any()) return null;
        var dir = WorldDir(packDir);
        Directory.CreateDirectory(dir);
        var id = NewId(label);
        var zip = Path.Combine(dir, id + ".zip");
        var tmp = zip + ".tmp";
        using (var fs = File.Create(tmp))
        using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var f in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(worldDir, f).Replace('\\', '/');
                if (rel == "session.lock") continue;   // held open by a running server
                try
                {
                    using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var dst = z.CreateEntry(rel, CompressionLevel.Fastest).Open();
                    src.CopyTo(dst);
                }
                catch (IOException) { }
            }
        }
        File.Move(tmp, zip, true);
        Prune(dir);
        var (at, l) = ParseId(id);
        return new WorldBackup(id, at, l, new FileInfo(zip).Length);
    }

    public static List<WorldBackup> ListWorldBackups(string packDir)
    {
        var dir = WorldDir(packDir);
        if (!Directory.Exists(dir)) return new();
        return Directory.GetFiles(dir, "*.zip")
            .Select(f => (id: Path.GetFileNameWithoutExtension(f), f))
            .Where(x => IsSafeId(x.id))
            .Select(x => { var (at, l) = ParseId(x.id); return new WorldBackup(x.id, at, l, new FileInfo(x.f).Length); })
            .OrderByDescending(b => b.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Put a backed-up world back. The current world is backed up first, so this can be undone.</summary>
    public static void RestoreWorld(string packDir, string id)
    {
        if (!IsSafeId(id)) throw new ArgumentException("Unknown backup.");
        var zip = Path.Combine(WorldDir(packDir), id + ".zip");
        if (!File.Exists(zip)) throw new FileNotFoundException("That backup is gone.");
        var staging = Path.Combine(packDir, "_restoring-world");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        using (var z = ZipFile.OpenRead(zip)) SafePath.SafeExtract(z, staging);

        var world = Path.Combine(packDir, "world");
        BackupWorld(packDir, "before restore");
        if (Directory.Exists(world)) Directory.Delete(world, true);
        Directory.Move(staging, world);
    }

    // ------------------------------------------------------------------ mods

    static readonly string[] ModFolders = { "mods", ModBrowser.ClientModsFolder, Shaders.Folder };
    static readonly string[] ModFiles = { ModBrowser.ChangesFile, "pack-meta.json" };

    /// <summary>Save the pack's mod set (mods, client-only mods, change list, pack info) before a change.</summary>
    public static ModSnapshot? SnapshotMods(InstalledPack pack, string label)
    {
        if (pack.Meta is null) return null;
        var dir = ModsDir(pack.Dir);
        Directory.CreateDirectory(dir);
        var id = NewId(label);
        var zip = Path.Combine(dir, id + ".zip");
        var tmp = zip + ".tmp";
        int mods = 0;
        using (var fs = File.Create(tmp))
        using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var folder in ModFolders)
            {
                var d = Path.Combine(pack.Dir, folder);
                if (!Directory.Exists(d)) continue;
                foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                {
                    // Jars are already compressed.
                    z.CreateEntryFromFile(f, folder + "/" + Path.GetRelativePath(d, f).Replace('\\', '/'), CompressionLevel.NoCompression);
                    if (f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) mods++;
                }
            }
            foreach (var name in ModFiles)
            {
                var f = Path.Combine(pack.Dir, name);
                if (File.Exists(f)) z.CreateEntryFromFile(f, name, CompressionLevel.Optimal);
            }
            // 0.9.9: the shader list, always, so a rollback knows this snapshot has the shader packs too.
            var sl = Path.Combine(pack.Dir, Shaders.ListFile);
            if (File.Exists(sl)) z.CreateEntryFromFile(sl, Shaders.ListFile, CompressionLevel.Optimal);
            else using (var w = new StreamWriter(z.CreateEntry(Shaders.ListFile).Open())) w.Write("{}");
        }
        File.Move(tmp, zip, true);
        Prune(dir);
        var (at, l) = ParseId(id);
        return new ModSnapshot(id, at, l, mods, pack.Meta.LoaderVersion);
    }

    public static List<ModSnapshot> ListModSnapshots(string packDir)
    {
        var dir = ModsDir(packDir);
        if (!Directory.Exists(dir)) return new();
        var list = new List<ModSnapshot>();
        foreach (var f in Directory.GetFiles(dir, "*.zip"))
        {
            var id = Path.GetFileNameWithoutExtension(f);
            if (!IsSafeId(id)) continue;
            int mods = 0; string? lv = null;
            try
            {
                using var z = ZipFile.OpenRead(f);
                mods = z.Entries.Count(e => e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
                if (z.GetEntry("pack-meta.json") is { } me)
                {
                    using var s = me.Open();
                    lv = JsonSerializer.Deserialize<PackMeta>(s, Http.JsonOpts)?.LoaderVersion;
                }
            }
            catch { continue; }
            var (at, l) = ParseId(id);
            list.Add(new ModSnapshot(id, at, l, mods, lv));
        }
        return list.OrderByDescending(s => s.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Put a saved mod set back. The current set is saved first. The pack counts as changed
    /// (friends get the rollback too). Returns the snapshot's loader version when it differs
    /// from the one installed now, so the caller can switch the loader back as well.
    /// </summary>
    public static string? RestoreMods(InstalledPack pack, string id)
    {
        if (!IsSafeId(id)) throw new ArgumentException("Unknown snapshot.");
        if (pack.Meta is not { } cur) throw new InvalidOperationException("The pack isn't installed properly.");
        var zip = Path.Combine(ModsDir(pack.Dir), id + ".zip");
        if (!File.Exists(zip)) throw new FileNotFoundException("That snapshot is gone.");
        var staging = Path.Combine(pack.Dir, "_restoring-mods");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        using (var z = ZipFile.OpenRead(zip)) SafePath.SafeExtract(z, staging);

        SnapshotMods(pack, "before rollback");
        // Snapshots from before 0.9.9 never saved shader packs: leave them as they are then.
        var hasShaders = File.Exists(Path.Combine(staging, Shaders.ListFile));
        foreach (var folder in ModFolders)
        {
            if (folder == Shaders.Folder && !hasShaders) continue;
            var d = Path.Combine(pack.Dir, folder);
            if (Directory.Exists(d)) Directory.Delete(d, true);
            var from = Path.Combine(staging, folder);
            if (Directory.Exists(from)) Directory.Move(from, d);
        }
        if (hasShaders) File.Copy(Path.Combine(staging, Shaders.ListFile), Path.Combine(pack.Dir, Shaders.ListFile), true);
        var changes = Path.Combine(staging, ModBrowser.ChangesFile);
        var changesDest = Path.Combine(pack.Dir, ModBrowser.ChangesFile);
        if (File.Exists(changes)) File.Copy(changes, changesDest, true);
        else if (File.Exists(changesDest)) File.Delete(changesDest);

        string? oldLoader = null;
        var metaFile = Path.Combine(staging, "pack-meta.json");
        var meta = cur;
        if (File.Exists(metaFile) && JsonSerializer.Deserialize<PackMeta>(File.ReadAllText(metaFile), Http.JsonOpts) is { } old)
        {
            // Pack details come back; the installed loader stays until it's switched properly.
            old.LoaderVersion = cur.LoaderVersion; old.Launch = cur.Launch; old.ServerJar = cur.ServerJar;
            if (old.Loader == cur.Loader && old.McVersion == cur.McVersion) meta = old;
            var snapLv = JsonSerializer.Deserialize<PackMeta>(File.ReadAllText(metaFile), Http.JsonOpts)?.LoaderVersion;
            if (snapLv is not null && snapLv != cur.LoaderVersion && old.Loader == cur.Loader) oldLoader = snapLv;
        }
        meta.InstalledAt = DateTime.UtcNow.ToString("o");
        Packs.WriteMeta(pack.Dir, meta);
        Directory.Delete(staging, true);
        return oldLoader;
    }
}
