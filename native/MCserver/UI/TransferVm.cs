using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>One mod of the "Bring mods from" list.</summary>
public partial class TransferModVm : ObservableObject
{
    public TransferMod Mod { get; init; } = null!;
    public string Title => Mod.Title;
    public string Sub => Mod.FileName;
    public string Note => Mod.Note;
    public bool CanCopy => Mod.CanCopy;
    /// <summary>good, warn, bad, done (for the dot's colour).</summary>
    public string Tone => Mod.Status switch { "ok" or "players" => "good", "swap" or "unknown" => "warn", "wrong" => "bad", _ => "done" };
    [ObservableProperty] bool _selected;
    /// <summary>0.9.19: the mod's picture (from its jar, else Modrinth), or null for the plain tile.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIcon))] ImageSource? _icon;
    public bool HasIcon => Icon is not null;
}

/// <summary>0.9.19: mod pictures for the Bring mods list, read off the UI thread, small and frozen, kept while MCserver runs.</summary>
static class TransferIcons
{
    const int Px = 64;
    static readonly ConcurrentDictionary<string, ImageSource?> Cache = new();

    /// <summary>A picture's bytes as a small frozen image, or null if it isn't one WPF can read.</summary>
    public static ImageSource? Decode(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = Px;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>The picture inside a jar (cached by file, size and time, so reopening the list is instant).</summary>
    public static ImageSource? FromJar(string jarPath, string? entry)
    {
        if (entry is null) return null;
        string key;
        try { var fi = new FileInfo(jarPath); key = $"jar|{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{entry}"; }
        catch { return null; }
        return Cache.GetOrAdd(key, _ => Decode(ModTransfer.ReadIcon(jarPath, entry)));
    }

    public static bool TryUrl(string url, out ImageSource? img) => Cache.TryGetValue("url|" + url, out img);

    /// <summary>Modrinth's picture for a mod (only from its image host, at most 512 KB).</summary>
    public static async Task<ImageSource?> FromUrlAsync(string url, CancellationToken ct)
    {
        if (Cache.TryGetValue("url|" + url, out var hit)) return hit;
        ImageSource? img = null;
        try
        {
            using var res = await Http.Client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.IsSuccessStatusCode && (res.Content.Headers.ContentLength ?? 0) <= ModTransfer.MaxIconBytes)
            {
                await using var s = await res.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                var buf = new byte[16384]; int n;
                while ((n = await s.ReadAsync(buf, ct)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > ModTransfer.MaxIconBytes) { ms.SetLength(0); break; }
                }
                img = Decode(ms.ToArray());
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        Cache["url|" + url] = img;
        return img;
    }
}

/// <summary>One thing the hosting check found.</summary>
public record HostingIssueVm(HostingIssue Issue)
{
    public string Text => Issue.Text;
    public bool IsClient => Issue.Kind == "client";
}

/// <summary>0.9.18: bring mods from another pack or a launcher's instance, start a new pack from one, and the hosting check.</summary>
public partial class MainViewModel
{
    public ObservableCollection<ModSource> TransferSources { get; } = new();
    /// <summary>The mods shown (after the search box). Every mod of the source is in _transferAll.</summary>
    public ObservableCollection<TransferModVm> TransferMods { get; } = new();
    readonly List<TransferModVm> _transferAll = new();
    /// <summary>0.9.19: the search box over the list (name, file name or mod id).</summary>
    [ObservableProperty] string _transferFilter = "";
    [ObservableProperty] string _transferFilterLine = "";
    [ObservableProperty] bool _transferNoMatch;
    [ObservableProperty] string _tickAllLabel = "Tick all that fit";
    CancellationTokenSource? _transferIconsCts;
    public ObservableCollection<HostingIssueVm> HostingIssues { get; } = new();
    [ObservableProperty] bool _transferOpen;
    [ObservableProperty] ModSource? _transferSource;
    [ObservableProperty] bool _transferLoading;
    [ObservableProperty] bool _transferBusy;
    [ObservableProperty] bool _transferConfig = true;
    [ObservableProperty] string _transferLine = "Pick a pack or a launcher's modpack to bring mods from.";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CopyLabel), nameof(CanCopyMods))] int _transferChosen;
    [ObservableProperty] bool _hasTransferMods;
    [ObservableProperty] string _hostingLine = "";
    [ObservableProperty] bool _hostingChecking;
    [ObservableProperty] bool _hasHostingIssues;
    public string CopyLabel => TransferChosen == 0 ? "Copy into this pack" : $"Copy {TransferChosen} {(TransferChosen == 1 ? "mod" : "mods")} into this pack";
    public bool CanCopyMods => TransferChosen > 0;
    int _transferSeq;

    partial void OnTransferFilterChanged(string value) => ApplyTransferFilter();

    /// <summary>Show the mods that match the search. Ticks stay on hidden mods: they're still copied.</summary>
    void ApplyTransferFilter()
    {
        var f = TransferFilter.Trim();
        TransferMods.Clear();
        foreach (var m in _transferAll.Where(m => ModTransfer.Matches(m.Mod, f))) TransferMods.Add(m);
        TransferNoMatch = f.Length > 0 && TransferMods.Count == 0 && _transferAll.Count > 0;
        UpdateTransferLabels();
    }

    bool _bulkTick;
    string? _transferFor;

    void UpdateTransferLabels()
    {
        if (_bulkTick) return;
        TransferChosen = _transferAll.Count(x => x.Selected);
        var filtered = TransferFilter.Trim().Length > 0;
        var shownFit = TransferMods.Where(m => m.CanCopy).ToList();
        var allOn = shownFit.Count > 0 && shownFit.All(m => m.Selected);
        TickAllLabel = !filtered ? (allOn ? "Untick all" : "Tick all that fit")
            : shownFit.Count == 0 ? "None shown fit"
            : allOn ? $"Untick the {shownFit.Count} shown"
            : $"Tick the {shownFit.Count} shown that fit";
        var shown = filtered ? TransferMods.ToHashSet() : null;
        var hiddenTicked = shown is null ? 0 : _transferAll.Count(m => m.Selected && !shown.Contains(m));
        TransferFilterLine = !filtered ? ""
            : $"{TransferMods.Count} of {_transferAll.Count} shown"
              + (hiddenTicked > 0 ? $" · {hiddenTicked} ticked {(hiddenTicked == 1 ? "mod is" : "mods are")} hidden by the search and still {(hiddenTicked == 1 ? "comes" : "come")} over" : "");
    }

    [RelayCommand]
    void ToggleTransfer()
    {
        TransferOpen = !TransferOpen;
        if (TransferOpen) _ = RefreshTransferSourcesAsync();
    }

    async Task RefreshTransferSourcesAsync()
    {
        var except = ModsPack?.Pack.Slug;
        var list = await Task.Run(() => ModTransfer.Sources(except));
        var keep = TransferSource;
        TransferSources.Clear();
        foreach (var s in list) TransferSources.Add(s);
        if (keep is not null) TransferSource = TransferSources.FirstOrDefault(s => s.GameDir == keep.GameDir);
        if (TransferSources.Count == 0) TransferLine = "No other packs or launcher modpacks found on this PC.";
    }

    partial void OnTransferSourceChanged(ModSource? value) => _ = LoadTransferAsync();

    async Task LoadTransferAsync()
    {
        var seq = ++_transferSeq;
        _transferIconsCts?.Cancel();
        _transferAll.Clear(); TransferMods.Clear(); HasTransferMods = false; TransferChosen = 0;
        // A new source starts with an empty search; reloading the same one (after copying) keeps it.
        if (_transferFor != TransferSource?.GameDir) TransferFilter = "";
        _transferFor = TransferSource?.GameDir;
        TransferFilterLine = ""; TransferNoMatch = false;
        if (TransferSource is not { } src || ModsPack?.Pack is not { Meta: not null } pack) return;
        TransferLoading = true;
        TransferLine = $"Checking {src.Name}'s mods against {pack.Title}…";
        try
        {
            var mods = await Task.Run(() => ModTransfer.CheckAsync(src, pack));
            if (seq != _transferSeq) return;
            foreach (var m in mods)
            {
                var vm = new TransferModVm { Mod = m };
                vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TransferModVm.Selected)) UpdateTransferLabels(); };
                _transferAll.Add(vm);
            }
            ApplyTransferFilter();
            HasTransferMods = _transferAll.Count > 0;
            _ = LoadTransferIconsAsync(seq, _transferAll.ToList());
            var fit = mods.Count(m => m.CanCopy); var have = mods.Count(m => m.Status == "inpack"); var wrong = mods.Count(m => m.Status == "wrong");
            TransferLine = mods.Count == 0 ? $"{src.Name} has no mods."
                : $"{fit} can come over" + (have > 0 ? $", {have} already in {pack.Title}" : "") + (wrong > 0 ? $", {wrong} won't work in it" : "") + ". Tick the ones you want.";
        }
        catch (Exception e) { if (seq == _transferSeq) TransferLine = "Couldn't read those mods: " + e.Message; }
        finally { if (seq == _transferSeq) TransferLoading = false; }
    }

    /// <summary>
    /// 0.9.19: each mod's picture, after the list is up so it never waits: the jar's own logo first (on this PC),
    /// then Modrinth's for the rest. Rows show a plain tile until theirs comes.
    /// </summary>
    async Task LoadTransferIconsAsync(int seq, List<TransferModVm> vms)
    {
        var cts = new CancellationTokenSource();
        _transferIconsCts = cts;
        var ct = cts.Token;
        try
        {
            var found = new List<(TransferModVm vm, ImageSource img)>();
            await Task.Run(async () =>
            {
                foreach (var vm in vms)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TransferIcons.FromJar(vm.Mod.FilePath, vm.Mod.Facts.Icon) is { } img) found.Add((vm, img));
                    if (found.Count >= 40) await Flush();
                }
                await Flush();
            }, ct);

            // The rest: Modrinth's picture, when Modrinth knows the mod.
            var rest = vms.Where(v => v.Icon is null && v.Mod.Known?.ProjectId is not null).ToList();
            if (rest.Count == 0 || seq != _transferSeq) return;
            var urls = await Task.Run(() => ModTransfer.ModrinthIconsAsync(rest.Select(v => v.Mod.Known!.ProjectId), ct), ct);
            using var gate = new SemaphoreSlim(6);
            await Task.WhenAll(rest.Select(async vm =>
            {
                if (!urls.TryGetValue(vm.Mod.Known!.ProjectId, out var url)) return;
                await gate.WaitAsync(ct);
                try
                {
                    var img = await Task.Run(() => TransferIcons.FromUrlAsync(url, ct), ct);
                    if (img is not null && seq == _transferSeq) await _ui(() => vm.Icon ??= img);
                }
                finally { gate.Release(); }
            }));

            async Task Flush()
            {
                if (found.Count == 0) return;
                var batch = found.ToList(); found.Clear();
                if (seq == _transferSeq) await _ui(() => { foreach (var (v, i) in batch) v.Icon = i; });
            }
        }
        catch { }   // no pictures is fine: the rows keep their plain tile
    }

    /// <summary>Tick (or untick) every mod that fits, or only the ones the search shows.</summary>
    [RelayCommand]
    void SelectAllFitting()
    {
        var all = TransferMods.Where(m => m.CanCopy).ToList();
        var on = !all.All(m => m.Selected);
        _bulkTick = true;
        try { foreach (var m in all) m.Selected = on; }
        finally { _bulkTick = false; }
        UpdateTransferLabels();
    }

    [RelayCommand]
    async Task CopyMods()
    {
        if (TransferSource is not { } src || ModsPack?.Pack is not { } pack) return;
        var chosen = _transferAll.Where(m => m.Selected && m.CanCopy).Select(m => m.Mod).ToList();
        if (chosen.Count == 0 || TransferBusy || ModsLocked(pack)) return;
        TransferBusy = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Saving the mods first…";
        try
        {
            await SnapshotAsync(pack, $"before bringing mods from {src.Name}");
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] + "…" : ProgressText);
            var r = await Task.Run(() => ModTransfer.CopyAsync(pack, src, chosen, TransferConfig, MyName.Length > 0 ? MyName : null, progress));
            var text = $"Brought {r.Copied.Count} {(r.Copied.Count == 1 ? "mod" : "mods")} from {src.Name}"
                + (r.Added.Count > 0 ? $", and added {string.Join(", ", r.Added)} (needed)" : "") + "."
                + (r.Failed.Count > 0 ? $" Didn't work: {string.Join("; ", r.Failed)}." : "");
            ShowFixNote(new LastFix { Pack = pack.Slug, PackTitle = pack.Title, Status = r.Failed.Count > 0 ? "partly" : "fixed", Snapshot = r.SnapshotId, Message = text + " Undo takes them back out." }, "Mods brought over");
            Toast?.Invoke("Mods brought over", text + " Your friends get them automatically.", r.Failed.Count > 0 ? "info" : "good");
            await AfterModsChanged(pack.Slug);
            await LoadTransferAsync();
            await CheckHostingCoreAsync(pack);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't bring the mods over", e.Message + " Nothing was changed.", "bad"); }
        finally { TransferBusy = false; ShowProgress = false; }
    }

    // ------------------------------------------------------------------ hosting check

    [RelayCommand]
    Task CheckHosting() => ModsPack?.Pack is { Meta: not null } pack ? CheckHostingCoreAsync(pack) : Task.CompletedTask;

    async Task CheckHostingCoreAsync(InstalledPack pack)
    {
        HostingChecking = true;
        try
        {
            var issues = await ModTransfer.CheckHostingAsync(pack);
            HostingIssues.Clear();
            foreach (var i in issues) HostingIssues.Add(new HostingIssueVm(i));
            HasHostingIssues = issues.Count > 0;
            HostingLine = issues.Count == 0 ? $"{pack.Title} has everything its mods need to host."
                : $"{issues.Count} {(issues.Count == 1 ? "thing" : "things")} would stop the server. Fix it adds the missing mods and moves players-only mods off the server.";
        }
        catch (Exception e) { HostingLine = "Couldn't check: " + e.Message; }
        finally { HostingChecking = false; }
    }

    [RelayCommand]
    async Task FixHosting()
    {
        if (ModsPack?.Pack is not { } pack || ModsLocked(pack)) return;
        var issues = HostingIssues.Select(i => i.Issue).ToList();
        if (issues.Count == 0) return;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Fixing the pack for hosting…";
        var done = new List<string>(); var failed = new List<string>();
        try
        {
            await SnapshotAsync(pack, "before the hosting fix");
            var clients = issues.Where(i => i.Kind == "client" && i.File is not null).Select(i => i.File!).ToList();
            if (clients.Count > 0)
            {
                await Task.Run(() => ModTransfer.MoveToPlayers(pack, clients, MyName.Length > 0 ? MyName : null));
                done.Add($"moved {clients.Count} players-only {(clients.Count == 1 ? "mod" : "mods")} off the server");
            }
            foreach (var need in issues.Where(i => i.Kind == "missing").Select(i => i.NeedsId!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var fresh = MCserver.Core.Packs.ListInstalled().First(p => p.Slug == pack.Slug);
                    var project = await Task.Run(() => ModFix.FindProjectAsync(fresh, need, null)) ?? throw new InvalidOperationException("not found on Modrinth");
                    var titles = await Task.Run(() => ModBrowser.AddAsync(fresh, project.id, null, MyName.Length > 0 ? MyName : null));
                    done.Add("added " + (titles.Count > 0 ? string.Join(", ", titles) : project.title));
                }
                catch (Exception e) { failed.Add($"{need} ({e.Message})"); }
            }
            var text = (done.Count > 0 ? Cap1(string.Join(", ", done)) + "." : "") + (failed.Count > 0 ? $" Couldn't add: {string.Join("; ", failed)}." : "");
            Toast?.Invoke(failed.Count == 0 ? "Ready to host" : "Partly fixed", text.Trim() + " History → Mod rollback undoes it.", failed.Count == 0 ? "good" : "info");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't fix it", e.Message, "bad"); }
        finally { ShowProgress = false; await CheckHostingCoreAsync(pack); }
    }

    // ------------------------------------------------------------------ new pack from a launcher's modpack

    [RelayCommand]
    Task NewPackFromSource() => TransferSource is { } src ? MakePackFromAsync(src) : Task.CompletedTask;

    /// <summary>0.9.22: the Launchers tab's "Make a pack" beside an instance (e.g. All the Mods 10 in Prism).</summary>
    [RelayCommand]
    async Task MakePackFromInstance(InstanceVm inst)
    {
        var i = inst.Inst;
        var src = new ModSource("instance", i.Name, $"{Launchers.DisplayName(i.Launcher)} · {(i.Loader is null ? "" : Launchers.LoaderName(i.Loader) + " ")}{i.McVersion}".TrimEnd(' ', '·'),
            i.GameDir, i.McVersion, i.Loader?.ToLowerInvariant(), i.LoaderVersion);
        inst.Busy = true;
        try { await MakePackFromAsync(src); }
        finally { inst.Busy = false; RefreshLaunchers(); }
    }

    /// <summary>A new pack from a launcher's modpack or another pack: same Minecraft and loader, every mod that works in it,
    /// and the rest of it (settings, scripts, resource packs, shader packs).</summary>
    async Task MakePackFromAsync(ModSource src)
    {
        if (src.McVersion is null || src.Loader is null || src.Loader == "vanilla")
        { Toast?.Invoke("Can't tell its version", $"{src.Name} doesn't say which Minecraft and loader it uses.", "bad"); return; }
        if (!Directory.Exists(src.ModsDir) || !Directory.EnumerateFiles(src.ModsDir, "*.jar").Any())
        { Toast?.Invoke("No mods in it", $"{src.Name} has no mods yet. Play it once in its launcher, or add mods to it first.", "bad"); return; }
        var title = PackCreator.CleanTitle(src.Name) ?? "Imported pack";
        if (title.Length > PackCreator.MaxTitle - 3) title = title[..(PackCreator.MaxTitle - 3)].TrimEnd();
        var baseTitle = title;
        for (int i = 2; MCserver.Core.Packs.ListInstalled().Any(p => string.Equals(p.Title, title, StringComparison.OrdinalIgnoreCase)); i++) title = $"{baseTitle} {i}";
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Making {title}…";
        try
        {
            var (plan, error) = await PackCreator.CheckAsync(new NewPackRequest(title, src.McVersion, src.Loader, src.LoaderVersion, false, null));
            if (plan is null && src.LoaderVersion is not null)   // that exact loader version isn't offered: take the usual one
                (plan, error) = await PackCreator.CheckAsync(new NewPackRequest(title, src.McVersion, src.Loader, null, false, null));
            if (plan is null) { Toast?.Invoke("Couldn't make the pack", error ?? "", "bad"); return; }
            PackCreator.Reserve(plan);
            var who = MyName.Length > 0 ? MyName : null;
            await Task.Run(() => PackCreator.CreateAsync(plan, p => _ui(() => OnInstallProgress(p.Stage == "done" ? p with { Stage = "made" } : p)), who));
            var pack = MCserver.Core.Packs.ListInstalled().First(p => p.Slug == plan.Slug);
            ProgressText = $"Bringing {src.Name}'s mods over…";
            var mods = await Task.Run(() => ModTransfer.CheckAsync(src, pack));
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] + "…" : ProgressText);
            var copied = 0; var skipped = mods.Count(m => !m.CanCopy && m.Status != "inpack");
            if (mods.Any(m => m.CanCopy))
            {
                var r = await Task.Run(() => ModTransfer.CopyAsync(pack, src, mods, true, who, progress));
                copied = r.Copied.Count;
                skipped += r.Failed.Count;
            }
            ProgressText = $"Bringing {src.Name}'s settings, resource packs and shaders over…";
            await Task.Run(() => CopyAllConfig(src, pack));
            RefreshPacks(); Refresh();
            ModsPack = Packs.FirstOrDefault(p => p.Pack.Slug == plan.Slug);
            LauncherPack = Packs.FirstOrDefault(p => p.Pack.Slug == plan.Slug) ?? LauncherPack;
            Toast?.Invoke("Pack made", $"{plan.Title}: {copied} mods from {src.Name}" + (skipped > 0 ? $", {skipped} left out (they won't work in it)." : ".") + " Host it to play; friends get it automatically.", "good");
            await CheckHostingCoreAsync(pack);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't make the pack", e.Message, "bad"); }
        finally { ShowProgress = false; }
    }

    /// <summary>Everything of the modpack besides its mods that the pack shares: its whole config folder, default configs and
    /// scripts, and (0.9.22) its resource packs and shader packs. Never over files the new pack already has.</summary>
    static readonly string[] WholePackFolders = { "config", "defaultconfigs", "kubejs", "scripts", "global_packs", "packmenu", "resourcepacks", "shaderpacks" };

    static void CopyAllConfig(ModSource src, InstalledPack pack)
    {
        foreach (var folder in WholePackFolders)
        {
            var from = Path.Combine(src.GameDir, folder);
            if (!Directory.Exists(from)) continue;
            foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var rel = folder + "/" + Path.GetRelativePath(from, f).Replace('\\', '/');
                if (PackSync.IsPersonal(rel)) continue;
                try
                {
                    var dest = SafePath.SafeJoin(pack.Dir, rel);
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(f, dest);
                }
                catch { }
            }
        }
    }
}
