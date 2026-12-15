using System.Text;
using System.Text.Json.Nodes;

namespace MCserver.Core;

/// <summary>A newer Modrinth version of one of the pack's mods. HeldBack says why it isn't offered (null = safe to update).</summary>
public record ModUpdate(string File, string Title, string ProjectId, string From, string To, ModVersionInfo Target, List<string> NewDeps, string? HeldBack)
{
    public bool CanUpdate => HeldBack is null;
}

/// <summary>What updating did.</summary>
public record ModUpdateResult(List<(string title, string from, string to)> Updated, List<string> DepsAdded, string SnapshotId);

/// <summary>
/// 0.9.16: newer versions of a pack's mods on Modrinth, picked so they don't break the pack:
/// same Minecraft version and loader, the same release channel (a release only moves to a release),
/// never a lower version number, and nothing another mod pins or that clashes with a mod in the pack.
/// Updating takes a snapshot first, so one click undoes it.
/// </summary>
public static class ModUpdates
{
    const string Api = "https://api.modrinth.com/v2";

    /// <summary>Channels a mod may move to: a release stays on releases, a beta may go to beta or release.</summary>
    public static bool SameChannelOrSafer(string current, string candidate) => current switch
    {
        "release" => candidate == "release",
        "beta" => candidate is "release" or "beta",
        _ => true,
    };

    /// <summary>Is the candidate a real step up from what's installed?</summary>
    public static bool IsUpgrade(ModVersionInfo current, ModVersionInfo candidate) =>
        candidate.Id != current.Id
        && candidate.Published > current.Published
        && ModVersions.Compare(candidate.Short, current.Short) >= 0
        && SameChannelOrSafer(current.Type, candidate.Type);

    /// <summary>The loaders an update may use: the pack's loaders this mod's installed build is for (keeps a Fabric build on Connector a Fabric build).</summary>
    public static List<string> LoadersFor(ModVersionInfo current, IList<string> packLoaders)
    {
        var both = packLoaders.Where(current.Loaders.Contains).ToList();
        return both.Count > 0 ? both : packLoaders.ToList();
    }

    /// <summary>Why a candidate would break the pack, or null. installedIds are the Modrinth project ids in the pack.</summary>
    public static string? WhyHeldBack(ModUpdate u, ModVersionInfo current, IReadOnlyList<ModFix.Installed> installed)
    {
        var titles = installed.Where(i => i.ProjectId is not null).GroupBy(i => i.ProjectId!).ToDictionary(g => g.Key, g => g.First().Entry.Title);
        // The new version says it doesn't work with a mod we have.
        foreach (var d in u.Target.Deps.Where(d => d.Type == "incompatible" && d.ProjectId is not null))
            if (titles.TryGetValue(d.ProjectId!, out var t) && d.ProjectId != u.ProjectId) return $"Doesn't work with {t}";
        // Another mod in the pack needs exactly the installed version.
        foreach (var other in installed.Where(i => i.Version is not null && i.ProjectId != u.ProjectId))
            if (other.Version!.Deps.Any(d => d.ProjectId == u.ProjectId && d.VersionId is not null && d.VersionId != u.Target.Id && d.Type is "required" or "embedded"))
                return $"{other.Entry.Title} needs {current.Short}";
        // A mod in the pack says it doesn't work with the new version.
        foreach (var other in installed.Where(i => i.Version is not null && i.ProjectId != u.ProjectId))
            if (other.Version!.Deps.Any(d => d.Type == "incompatible" && d.VersionId == u.Target.Id))
                return $"{other.Entry.Title} doesn't work with {u.To}";
        return null;
    }

    /// <summary>Newest version of each hash for these loaders and Minecraft version (POST /version_files/update).</summary>
    static async Task<Dictionary<string, ModVersionInfo>> LatestAsync(IEnumerable<string> sha1s, IList<string> loaders, string mc, CancellationToken ct)
    {
        var list = sha1s.Distinct().ToList();
        var result = new Dictionary<string, ModVersionInfo>();
        if (list.Count == 0) return result;
        var body = new JsonObject
        {
            ["hashes"] = new JsonArray(list.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
            ["algorithm"] = "sha1",
            ["loaders"] = new JsonArray(loaders.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
            ["game_versions"] = new JsonArray(JsonValue.Create(mc)!),
        };
        using var res = await Http.Client.PostAsync($"{Api}/version_files/update", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Modrinth answered {(int)res.StatusCode}");
        foreach (var (hash, v) in JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsObject())
            if (v is not null) result[hash] = ModVersions.Parse(v);
        return result;
    }

    /// <summary>Check every Modrinth mod of the pack for a newer version that fits. Updates first, held-back ones after.</summary>
    public static async Task<List<ModUpdate>> CheckAsync(InstalledPack pack, CancellationToken ct = default)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var mc = meta.McVersion ?? throw new InvalidOperationException("The pack has no Minecraft version.");
        var packLoaders = ModBrowser.LoadersFor(pack);
        var installed = await ModFix.InstalledAsync(pack, ct);
        var candidates = installed.Where(i => i.Version is not null && i.Sha1 is not null && !i.IsOwnMod).ToList();

        // One request per loader set (usually just one).
        var latest = new Dictionary<string, ModVersionInfo>();
        foreach (var g in candidates.GroupBy(i => string.Join(",", LoadersFor(i.Version!, packLoaders))))
            foreach (var (k, v) in await LatestAsync(g.Select(i => i.Sha1!), g.Key.Split(','), mc, ct)) latest[k] = v;

        var have = installed.Select(i => i.ProjectId).OfType<string>().ToHashSet();
        var updates = new List<ModUpdate>();
        foreach (var inst in candidates)
        {
            var cur = inst.Version!;
            var loaders = LoadersFor(cur, packLoaders);
            if (!latest.TryGetValue(inst.Sha1!, out var target)) continue;
            // Modrinth answers with the newest of any channel: look further when that's a beta for a release.
            if (!IsUpgrade(cur, target) || !ModVersions.Fits(target, mc, loaders))
            {
                if (target.Id == cur.Id || target.Published <= cur.Published) continue;
                try
                {
                    var all = await ModVersions.ListAsync(cur.ProjectId, mc, loaders, ct);
                    target = all.FirstOrDefault(v => IsUpgrade(cur, v))!;
                }
                catch { target = null!; }
                if (target is null) continue;
            }
            var newDeps = new List<string>();
            string? held = null;
            foreach (var d in target.Deps.Where(d => d.Type == "required" && d.ProjectId is not null && !have.Contains(d.ProjectId!)))
            {
                try
                {
                    var p = await ModVersions.ProjectAsync(d.ProjectId!, ct);
                    if (p is null) continue;   // not a mod: nothing to add
                    var vs = await ModVersions.ListAsync(p.Value.id, mc, packLoaders, ct);
                    if (vs.Count == 0) { held = $"Needs {p.Value.title}, which isn't made for this pack"; break; }
                    newDeps.Add(p.Value.title);
                }
                catch { held = "Couldn't check what it needs"; break; }
            }
            var u = new ModUpdate(inst.Entry.FileName, inst.Entry.Title, cur.ProjectId, cur.Short, target.Short, target, newDeps, held);
            updates.Add(u with { HeldBack = held ?? WhyHeldBack(u, cur, installed) });
        }
        return updates.OrderBy(u => u.CanUpdate ? 0 : 1).ThenBy(u => u.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Update these mods (by file name) together, in one snapshot: if any download or hash check fails,
    /// everything goes back as it was. Undo with ModSnapshots.Rollback(snapshotId).
    /// </summary>
    public static async Task<ModUpdateResult> ApplyAsync(InstalledPack pack, IReadOnlyList<ModUpdate> updates, string? who = null, Action<Progress>? onProgress = null, CancellationToken ct = default)
    {
        var meta = pack.Meta ?? throw new InvalidOperationException("That pack isn't fully installed.");
        var todo = updates.Where(u => u.CanUpdate).ToList();
        if (todo.Count == 0) throw new InvalidOperationException("Nothing to update.");
        var packLoaders = ModBrowser.LoadersFor(pack);
        foreach (var u in todo)
            if (!ModVersions.Fits(u.Target, meta.McVersion!, packLoaders))
                throw new InvalidOperationException($"{u.Title} {u.To} isn't for {Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}.");
        var installed = await ModFix.InstalledAsync(pack, ct);
        var label = todo.Count == 1 ? $"{todo[0].Title} {todo[0].From} → {todo[0].To}" : $"updated {todo.Count} mods";
        var draft = ModSnapshots.Begin(pack, label, "update");
        var done = new List<(string, string, string)>();
        var deps = new List<string>();
        try
        {
            var changes = ModBrowser.ReadChanges(pack.Dir);
            int n = 0;
            foreach (var u in todo)
            {
                var inst = installed.FirstOrDefault(i => i.Entry.FileName.Equals(u.File, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"{u.Title} isn't in the pack any more. Check again.");
                if (inst.Version?.Id == u.Target.Id) continue;
                if (inst.ProjectId is { } pid && pid != u.ProjectId) throw new InvalidOperationException($"{u.Title} changed since the check. Check again.");
                n++;
                onProgress?.Invoke(new("mods", $"updating {u.Title} ({n} of {todo.Count})"));
                deps.AddRange(await ModFix.SwapCoreAsync(pack, draft, changes, inst, u.Target, installed, onProgress, ct));
                done.Add((u.Title, u.From, u.To));
                draft.Info.Changes.Add(new ModChange(u.Title, u.From, u.To));
            }
            if (done.Count == 0) throw new InvalidOperationException("Those mods are up to date already.");
            foreach (var d in deps) draft.Info.Changes.Add(new ModChange(d, null, "added", "needed"));
            changes.LastChange = $"{who ?? "Someone"} updated {(done.Count == 1 ? done[0].Item1 : $"{done.Count} mods")}" + (deps.Count > 0 ? $" (and added {string.Join(", ", deps)})" : "");
            ModBrowser.WriteChanges(pack.Dir, changes);
            draft.Commit();
        }
        catch { draft.Revert(); throw; }
        ModBrowser.Touch(pack);
        return new ModUpdateResult(done, deps, draft.Id);
    }
}
