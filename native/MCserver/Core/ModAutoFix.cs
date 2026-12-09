namespace MCserver.Core;

/// <summary>One thing an auto-fix will do: swap an installed mod for another version, or add a missing one.</summary>
public record FixStep(string Kind, ModFix.Installed? Mod, ModVersionInfo Version, (string id, string title, string serverSide, string slug)? Project, string Title, string Reason);

public class FixPlan
{
    public List<FixStep> Steps { get; } = new();
    public List<FixFail> Cannot { get; } = new();
}

/// <summary>
/// 0.9.11 auto-fix: after a crash, read the loader's errors, pick Modrinth versions that fit the pack
/// (Minecraft version, loader, and the range the error asks for), snapshot, swap, and say what changed.
/// When no version fits it doesn't guess: it offers to turn the mod off. One attempt per crash: the
/// same crash again after a fix only asks (undo, or turn the mod off). It never restarts anything.
/// </summary>
public static partial class ModFix
{
    /// <summary>Versions of a project that fit the pack (newest first). Swappable for tests.</summary>
    public delegate Task<List<ModVersionInfo>> VersionsOf(string projectId);
    /// <summary>A Modrinth project for a loader's mod id or name. Swappable for tests.</summary>
    public delegate Task<(string id, string title, string serverSide, string slug)?> FindProject(string id, string? name);

    public static string Describe(ModProblem p) => p.Kind switch
    {
        ProblemKind.WrongMinecraft => $"{p.ModName ?? p.ModId} {p.ModVersion} needs Minecraft {p.Range}".Replace("  ", " ").Trim(),
        ProblemKind.WrongDependency => $"{p.ModName ?? p.ModId} needs {p.DepName ?? p.DepId} {p.Range} (has {p.Present})",
        ProblemKind.MissingDependency => $"{p.ModName ?? p.ModId} needs {p.DepName ?? p.DepId}, which is missing",
        ProblemKind.WrongLoader => $"{p.ModName ?? p.ModId} needs {Launchers.LoaderName(LoaderKey(p.DepId))} {p.Range}",
        ProblemKind.Incompatible => $"{p.ModName ?? p.ModId} can't run with {p.DepName ?? p.DepId}",
        ProblemKind.WrongFile => $"{p.File} is for another loader or Minecraft version",
        _ => p.Key,
    };

    static string? LoaderKey(string? id) => id?.ToLowerInvariant() switch
    {
        "fabricloader" or "fabric-loader" or "fabric_loader" => "fabric", "quilt_loader" or "quilt-loader" or "quiltloader" => "quilt",
        "fml" or "javafml" => "forge", "java" => "Java", var x => x,
    };

    /// <summary>Work out what to change for these problems. Nothing is changed here.</summary>
    public static async Task<FixPlan> PlanAsync(InstalledPack pack, IReadOnlyList<ModProblem> problems, List<Installed> installed,
        VersionsOf? versionsOf = null, FindProject? findProject = null)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var loaders = ModBrowser.LoadersFor(pack);
        versionsOf ??= id => ModVersions.ListAsync(id, meta.McVersion!, loaders);
        findProject ??= (id, name) => FindProjectAsync(pack, id, name);
        var plan = new FixPlan();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mc = meta.McVersion;
        var loaderName = Launchers.LoaderName(meta.Loader);

        string TitleOf(Installed? i, string? name, string id) => i is not null && i.Entry.Title != i.Entry.FileName ? i.Entry.Title : name ?? (i is not null ? TitleFromFile(i.Entry.FileName) : id);
        void CannotOff(Installed? i, string title, string reason)
        {
            if (plan.Cannot.Any(c => c.Title == title)) return;
            plan.Cannot.Add(new FixFail(title, i?.Entry.FileName, reason, i is not null && !i.IsOwnMod));
        }

        // Swap an installed mod for the newest version that fits (and is in range). False when there's none (or it's the same).
        async Task<bool> TrySwap(Installed i, VersionRange? range, string reason, string? nameHint)
        {
            var title = TitleOf(i, nameHint, i.Entry.FileName);
            if (!done.Add("swap:" + i.Entry.FileName)) return true;
            if (i.IsOwnMod) { done.Remove("swap:" + i.Entry.FileName); return false; }
            if (i.ProjectId is not { } pid) { done.Remove("swap:" + i.Entry.FileName); return false; }
            var pick = ModVersions.Pick(await versionsOf(pid), range);
            if (pick is null || pick.Id == i.Version?.Id) { done.Remove("swap:" + i.Entry.FileName); return false; }
            plan.Steps.Add(new FixStep("swap", i, pick, null, title, reason));
            return true;
        }

        // Version wishes of other mods first, so a swap picks a version they can use too.
        foreach (var p in problems.OrderBy(p => p.Kind switch { ProblemKind.WrongDependency => 0, ProblemKind.MissingDependency => 1, _ => 2 }))
        {
            var who = Find(installed, p.ModId, p.ModName, p.Kind == ProblemKind.WrongFile ? p.File : null);
            var whoTitle = TitleOf(who, p.ModName, p.ModId);
            switch (p.Kind)
            {
                case ProblemKind.WrongMinecraft:
                case ProblemKind.WrongFile:
                {
                    var reason = p.Kind == ProblemKind.WrongMinecraft ? $"needed for Minecraft {mc}" : $"needed for {loaderName} on Minecraft {mc}";
                    if (who is null) { CannotOff(null, whoTitle, "it isn't in the pack's mods folder"); break; }
                    if (!await TrySwap(who, null, reason, p.ModName))
                        CannotOff(who, whoTitle, who.ProjectId is null ? "Modrinth doesn't know this file, so there's no other version to try"
                            : $"there's no version of it for {loaderName} on Minecraft {mc}");
                    break;
                }
                case ProblemKind.WrongDependency:
                {
                    var dep = Find(installed, p.DepId, p.DepName);
                    var depTitle = TitleOf(dep, p.DepName, p.DepId!);
                    var range = VersionRange.Parse(p.Range);
                    if (dep is not null && await TrySwap(dep, range, $"{whoTitle} needs that version", p.DepName))
                    {
                        // Already being swapped for another reason, to a version this mod can't use: update this mod too.
                        var planned = plan.Steps.FirstOrDefault(s => s.Mod == dep)?.Version;
                        if (planned is null || range is null || range.Contains(planned.Short)) break;
                        if (who is not null && await TrySwap(who, null, $"to work with {depTitle} {planned.Short}", p.ModName)) break;
                        CannotOff(who, whoTitle, $"it needs {depTitle} {p.Range}, which doesn't fit with the rest");
                        break;
                    }
                    // No version of the dependency fits: a newer (or older) build of the mod that asked may want what's there.
                    if (who is not null && await TrySwap(who, null, $"to work with {depTitle} {p.Present}".TrimEnd(), p.ModName)) break;
                    CannotOff(who, whoTitle, $"it needs {depTitle} {p.Range}, and no version of either fits {loaderName} on Minecraft {mc}");
                    break;
                }
                case ProblemKind.MissingDependency:
                {
                    var key = "add:" + p.DepId;
                    if (!done.Add(key)) break;
                    if (Find(installed, p.DepId, p.DepName) is { } there)
                    {
                        // It's there but the loader didn't take it (wrong loader or version): try another build.
                        if (!await TrySwap(there, VersionRange.Parse(p.Range), $"{whoTitle} needs it", p.DepName)) CannotOff(who, whoTitle, $"it needs {p.DepName ?? p.DepId}, which doesn't load");
                        break;
                    }
                    var proj = await findProject(p.DepId!, p.DepName);
                    var range = VersionRange.Parse(p.Range);
                    var pick = proj is null ? null : ModVersions.Pick(await versionsOf(proj.Value.id), range);
                    if (proj is null || pick is null)
                    {
                        CannotOff(who, whoTitle, $"it needs {p.DepName ?? p.DepId}, which {(proj is null ? "isn't on Modrinth" : $"has no version for {loaderName} on Minecraft {mc}")}");
                        break;
                    }
                    plan.Steps.Add(new FixStep("add", null, pick, proj, proj.Value.title, $"{whoTitle} needs it"));
                    break;
                }
                case ProblemKind.WrongLoader:
                    CannotOff(who, whoTitle, $"it needs {Launchers.LoaderName(LoaderKey(p.DepId))} {p.Range}{(p.Present is { } pr ? $" (this pack has {pr})" : "")}");
                    break;
                case ProblemKind.Incompatible:
                    CannotOff(who, whoTitle, $"it can't run with {p.DepName ?? p.DepId}");
                    break;
            }
        }
        // A mod both fixed and listed as unfixable (two problems about it): the fix wins.
        plan.Cannot.RemoveAll(c => plan.Steps.Any(s => s.Mod?.Entry.FileName == c.File && c.File is not null));
        return plan;
    }

    /// <summary>A Modrinth project for a loader's mod id: the id as a slug, with - for _, then a search by name.</summary>
    public static async Task<(string id, string title, string serverSide, string slug)?> FindProjectAsync(InstalledPack pack, string id, string? name)
    {
        foreach (var guess in new[] { id, id.Replace('_', '-') }.Distinct())
            try { if (await ModVersions.ProjectAsync(guess) is { } p) return p; } catch { }
        try
        {
            var q = name ?? id;
            var hits = await ModBrowser.SearchAsync(pack, q);
            var hit = hits.FirstOrDefault(h => Norm(h.Title) == Norm(q) || h.Slug.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return await ModVersions.ProjectAsync(hit.ProjectId);
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Read a crash log and fix what can be fixed. Null when the log has no mod version errors.
    /// locked: the pack is in use (hosted right now), so nothing may change: just say what's wrong.
    /// </summary>
    public static async Task<LastFix?> AutoFixAsync(InstalledPack pack, IEnumerable<string> log, string source, bool locked = false,
        VersionsOf? versionsOf = null, FindProject? findProject = null, Action<Progress>? onProgress = null)
    {
        var problems = LoaderErrors.Parse(log);
        if (problems.Count == 0) return null;
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var sig = LoaderErrors.Signature(problems);
        var prev = ReadLastFix(pack.Dir);
        var fix = new LastFix
        {
            At = DateTimeOffset.Now, Pack = pack.Slug, PackTitle = pack.Title, Source = source, Signature = sig,
            Problems = problems.Select(Describe).ToList(),
        };
        var installed = await InstalledAsync(pack);

        if (prev is not null && prev.Signature == sig)
        {
            // The same crash after a fix: never try again by itself. Offer undo and turning the mods off.
            fix.Status = "repeat";
            fix.Snapshot = prev.Undone ? null : prev.Snapshot;
            foreach (var p in problems)
                if (Find(installed, p.ModId, p.ModName, p.File) is { } i && !i.IsOwnMod && fix.CannotFix.All(c => c.File != i.Entry.FileName))
                    fix.CannotFix.Add(new FixFail(i.Entry.Title != i.Entry.FileName ? i.Entry.Title : TitleFromFile(i.Entry.FileName), i.Entry.FileName, Describe(p), true));
            fix.Message = $"{pack.Title} still stops with the same mod error" + (prev.Undone ? "." : " after the last fix.")
                + (fix.CannotFix.Count > 0 ? $" Turn {string.Join(" or ", fix.CannotFix.Select(c => c.Title))} off?" : "")
                + (fix.Snapshot is not null ? " Or undo the fix." : "");
            WriteLastFix(pack.Dir, fix);
            return fix;
        }

        var plan = await PlanAsync(pack, problems, installed, versionsOf, findProject);
        if (locked)
        {
            fix.Status = "locked";
            fix.CannotFix.AddRange(plan.Cannot);
            fix.Message = $"{string.Join("; ", fix.Problems.Take(3))}. Stop the server, then play again and MCserver fixes it.";
            WriteLastFix(pack.Dir, fix);
            return fix;
        }

        if (plan.Steps.Count > 0)
        {
            var draft = ModSnapshots.Begin(pack, "auto-fix after a crash", "autofix");
            var changes = ModBrowser.ReadChanges(pack.Dir);
            foreach (var step in plan.Steps)
            {
                try
                {
                    if (step.Kind == "swap")
                    {
                        var from = step.Mod!.ShownVersion;
                        var deps = await SwapCoreAsync(pack, draft, changes, step.Mod, step.Version, installed, onProgress);
                        fix.Fixed.Add(new FixItem(step.Title, step.Version.ProjectId, Path.GetFileName(step.Version.File!.FileName), from, step.Version.Short, step.Reason));
                        foreach (var d in deps) fix.Fixed.Add(new FixItem(d, null, null, null, "added", $"{step.Title} needs it"));
                    }
                    else
                    {
                        var (title, _, v) = await AddProjectAsync(pack, draft, changes, step.Project!.Value, null, step.Version.Id, onProgress, default);
                        fix.Fixed.Add(new FixItem(title, v.ProjectId, Path.GetFileName(v.File!.FileName), null, v.Short, step.Reason));
                        installed.Add(new Installed { Entry = new ModEntry("mods/" + v.File.FileName, v.File.FileName, null, false, false) { ProjectId = v.ProjectId, Title = title }, Version = v });
                    }
                }
                catch (Exception e)
                {
                    fix.CannotFix.Add(new FixFail(step.Title, step.Mod?.Entry.FileName, $"couldn't get the new version ({e.Message})", step.Mod is not null));
                }
            }
            if (fix.Fixed.Count > 0)
            {
                changes.LastChange = "MCserver fixed a crash: " + string.Join(", ", fix.Fixed.Select(ShortLine));
                ModBrowser.WriteChanges(pack.Dir, changes);
                foreach (var f in fix.Fixed) draft.Info.Changes.Add(new ModChange(f.Title, f.From, f.To, f.Reason));
                draft.Commit();
                ModBrowser.Touch(pack);
                fix.Snapshot = draft.Id;
            }
            else draft.Revert();
        }
        fix.CannotFix.AddRange(plan.Cannot.Where(c => fix.CannotFix.All(x => x.Title != c.Title)));
        fix.Status = fix.Fixed.Count == 0 ? "cannot" : fix.CannotFix.Count > 0 ? "partly" : "fixed";
        fix.Message = MessageOf(fix, meta);
        WriteLastFix(pack.Dir, fix);
        return fix;
    }

    static string ShortLine(FixItem f) => f.From is null ? $"added {f.Title} {f.To}" : $"{f.Title} {f.From} → {f.To}";

    /// <summary>"Fixed it: Sodium 0.5.8 → 0.6.13 (needed for Minecraft 1.21.1)." and what couldn't be fixed.</summary>
    public static string MessageOf(LastFix fix, PackMeta meta)
    {
        var parts = new List<string>();
        if (fix.Fixed.Count > 0)
            parts.Add("Fixed it: " + string.Join("; ", fix.Fixed.Select(f => f.From is null ? $"added {f.Title} {f.To} ({f.Reason})" : $"{f.Title} {f.From} → {f.To} ({f.Reason})")) + ".");
        foreach (var c in fix.CannotFix)
            parts.Add($"{c.Title} can't be fixed: {c.Reason}." + (c.CanTurnOff ? $" Turn {c.Title} off?" : ""));
        return string.Join(" ", parts);
    }
}
