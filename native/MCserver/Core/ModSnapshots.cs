using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCserver.Core;

/// <summary>One line of what a snapshot's change did, e.g. Sodium 0.5.8 → 0.6.13.</summary>
public record ModChange(string Title, string? From, string? To, string? Note = null);

/// <summary>A snapshot's record: what changed and which files to put back.</summary>
public class ModSnapshotInfo
{
    public string Id { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string Label { get; set; } = "";
    /// <summary>"version" (picked by hand), "autofix", "turn-off" or "rollback".</summary>
    public string Kind { get; set; } = "version";
    public List<ModChange> Changes { get; set; } = new();
    /// <summary>Pack-relative files copied into the snapshot before they were replaced or removed.</summary>
    public List<string> Saved { get; set; } = new();
    /// <summary>Pack-relative files the change put in (taken out again on rollback).</summary>
    public List<string> Added { get; set; } = new();
    /// <summary>Was there a mod list (mcserver-mods.json) before the change?</summary>
    public bool HadChangesFile { get; set; }
    public bool Undone { get; set; }
}

/// <summary>
/// 0.9.11: light snapshots of a pack's mod folders around one change (a version switch, an auto-fix,
/// turning a mod off): the jars that were replaced, the mod list, and what was added. Kept in
/// &lt;pack&gt;/.mcserver-snapshots/&lt;id&gt;/ on this PC only (pack sharing never sends it); the last 10.
/// Rolling back puts the files back and bumps the pack, so friends get the rollback too.
/// </summary>
public static partial class ModSnapshots
{
    public const string Folder = ".mcserver-snapshots";
    public const int Keep = 10;
    const string InfoFile = "snapshot.json";
    const string ListCopy = "mcserver-mods.json";

    [GeneratedRegex(@"^\d{8}-\d{6}-\d{3}$")] private static partial Regex IdRx();
    public static bool IsSafeId(string? id) => id is not null && IdRx().IsMatch(id);

    public static string Root(string packDir) => Path.Combine(packDir, Folder);

    /// <summary>Start a snapshot before changing anything. Save each file before touching it; Commit when done, or Revert.</summary>
    public static Draft Begin(InstalledPack pack, string label, string kind = "version")
    {
        var root = Root(pack.Dir);
        Directory.CreateDirectory(root);
        var stamp = DateTime.Now;
        string id;
        do { id = stamp.ToString("yyyyMMdd-HHmmss-fff"); stamp = stamp.AddMilliseconds(1); }
        while (Directory.Exists(Path.Combine(root, id)));
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        var info = new ModSnapshotInfo { Id = id, At = DateTimeOffset.Now, Label = label, Kind = kind };
        var list = Path.Combine(pack.Dir, ModBrowser.ChangesFile);
        if (File.Exists(list)) { File.Copy(list, Path.Combine(dir, ListCopy)); info.HadChangesFile = true; }
        return new Draft(pack, dir, info);
    }

    public sealed class Draft
    {
        readonly InstalledPack _pack;
        public string Dir { get; }
        public ModSnapshotInfo Info { get; }
        internal Draft(InstalledPack pack, string dir, ModSnapshotInfo info) { _pack = pack; Dir = dir; Info = info; }
        public string Id => Info.Id;

        /// <summary>Copy a pack file in before it's replaced or removed (once; missing files are skipped).</summary>
        public void Save(string rel)
        {
            rel = rel.Replace('\\', '/');
            if (Info.Saved.Contains(rel) || Info.Added.Contains(rel)) return;
            var src = SafePath.SafeJoin(_pack.Dir, rel);
            if (!File.Exists(src)) return;
            var dest = SafePath.SafeJoin(Path.Combine(Dir, "files"), rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, true);
            Info.Saved.Add(rel);
        }

        /// <summary>A file the change puts in.</summary>
        public void Added(string rel)
        {
            rel = rel.Replace('\\', '/');
            if (!Info.Added.Contains(rel)) Info.Added.Add(rel);
        }

        /// <summary>A place to download into before swapping, inside the snapshot.</summary>
        public string Incoming(string fileName)
        {
            var d = Path.Combine(Dir, "incoming");
            Directory.CreateDirectory(d);
            return SafePath.SafeJoin(d, Path.GetFileName(fileName));
        }

        public void Commit()
        {
            try { Directory.Delete(Path.Combine(Dir, "incoming"), true); } catch { }
            Write(Dir, Info);
            Prune(_pack.Dir);
        }

        /// <summary>Put back whatever was done so far, and drop the snapshot.</summary>
        public void Revert()
        {
            try { PutBack(_pack, Dir, Info); } finally { try { Directory.Delete(Dir, true); } catch { } }
        }
    }

    static void Write(string dir, ModSnapshotInfo info) =>
        File.WriteAllText(Path.Combine(dir, InfoFile), JsonSerializer.Serialize(info, Http.JsonOpts));

    static ModSnapshotInfo? Read(string dir)
    {
        try
        {
            var f = Path.Combine(dir, InfoFile);
            return File.Exists(f) ? JsonSerializer.Deserialize<ModSnapshotInfo>(File.ReadAllText(f), Http.JsonOpts) : null;
        }
        catch { return null; }
    }

    static void Prune(string packDir)
    {
        var root = Root(packDir);
        var dirs = Directory.GetDirectories(root).Where(d => IsSafeId(Path.GetFileName(d))).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList();
        // Unfinished ones (no snapshot.json) are leftovers of a crash mid-change: drop them unless they're brand new.
        foreach (var d in dirs.Where(d => !File.Exists(Path.Combine(d, InfoFile)) && Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddMinutes(-30)))
            try { Directory.Delete(d, true); } catch { }
        foreach (var d in dirs.Where(d => File.Exists(Path.Combine(d, InfoFile))).Skip(Keep))
            try { Directory.Delete(d, true); } catch { }
    }

    /// <summary>The pack's snapshots, newest first.</summary>
    public static List<ModSnapshotInfo> List(string packDir)
    {
        var root = Root(packDir);
        if (!Directory.Exists(root)) return new();
        return Directory.GetDirectories(root).Where(d => IsSafeId(Path.GetFileName(d)))
            .Select(Read).OfType<ModSnapshotInfo>().OrderByDescending(s => s.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Undo a snapshot's change: take out what it added, put back what it replaced, and the mod list.
    /// The pack counts as changed so friends get it. A snapshot can be undone once.</summary>
    public static ModSnapshotInfo Rollback(InstalledPack pack, string id)
    {
        if (!IsSafeId(id)) throw new ArgumentException("Unknown snapshot.");
        var dir = Path.Combine(Root(pack.Dir), id);
        var info = Read(dir) ?? throw new FileNotFoundException("That snapshot is gone.");
        if (info.Undone) throw new InvalidOperationException("That change was already undone.");
        PutBack(pack, dir, info);
        info.Undone = true;
        Write(dir, info);
        ModBrowser.Touch(pack);
        return info;
    }

    static void PutBack(InstalledPack pack, string dir, ModSnapshotInfo info)
    {
        foreach (var rel in info.Added)
        {
            var f = SafePath.SafeJoin(pack.Dir, rel);
            if (File.Exists(f)) File.Delete(f);
        }
        foreach (var rel in info.Saved)
        {
            var src = SafePath.SafeJoin(Path.Combine(dir, "files"), rel);
            if (!File.Exists(src)) continue;
            var dest = SafePath.SafeJoin(pack.Dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, true);
        }
        var list = Path.Combine(pack.Dir, ModBrowser.ChangesFile);
        var copy = Path.Combine(dir, ListCopy);
        if (info.HadChangesFile && File.Exists(copy)) File.Copy(copy, list, true);
        else if (!info.HadChangesFile && File.Exists(list)) File.Delete(list);
    }
}
