using System.Collections.ObjectModel;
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
    public ObservableCollection<TransferModVm> TransferMods { get; } = new();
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
        TransferMods.Clear(); HasTransferMods = false; TransferChosen = 0;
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
                vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TransferModVm.Selected)) TransferChosen = TransferMods.Count(x => x.Selected); };
                TransferMods.Add(vm);
            }
            HasTransferMods = TransferMods.Count > 0;
            var fit = mods.Count(m => m.CanCopy); var have = mods.Count(m => m.Status == "inpack"); var wrong = mods.Count(m => m.Status == "wrong");
            TransferLine = mods.Count == 0 ? $"{src.Name} has no mods."
                : $"{fit} can come over" + (have > 0 ? $", {have} already in {pack.Title}" : "") + (wrong > 0 ? $", {wrong} won't work in it" : "") + ". Tick the ones you want.";
        }
        catch (Exception e) { if (seq == _transferSeq) TransferLine = "Couldn't read those mods: " + e.Message; }
        finally { if (seq == _transferSeq) TransferLoading = false; }
    }

    [RelayCommand]
    void SelectAllFitting()
    {
        var all = TransferMods.Where(m => m.CanCopy).ToList();
        var on = !all.All(m => m.Selected);
        foreach (var m in all) m.Selected = on;
    }

    [RelayCommand]
    async Task CopyMods()
    {
        if (TransferSource is not { } src || ModsPack?.Pack is not { } pack) return;
        var chosen = TransferMods.Where(m => m.Selected && m.CanCopy).Select(m => m.Mod).ToList();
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
    async Task NewPackFromSource()
    {
        if (TransferSource is not { } src) return;
        if (src.McVersion is null || src.Loader is null || src.Loader == "vanilla")
        { Toast?.Invoke("Can't tell its version", $"{src.Name} doesn't say which Minecraft and loader it uses.", "bad"); return; }
        var title = src.Name;
        for (int i = 2; MCserver.Core.Packs.ListInstalled().Any(p => string.Equals(p.Title, title, StringComparison.OrdinalIgnoreCase)); i++) title = $"{src.Name} {i}";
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
            await Task.Run(() => CopyAllConfig(src, pack));
            RefreshPacks(); Refresh();
            ModsPack = Packs.FirstOrDefault(p => p.Pack.Slug == plan.Slug);
            Toast?.Invoke("Pack made", $"{plan.Title}: {copied} mods from {src.Name}" + (skipped > 0 ? $", {skipped} left out (they won't work in it)." : ".") + " Host it to play; friends get it automatically.", "good");
            await CheckHostingCoreAsync(pack);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't make the pack", e.Message, "bad"); }
        finally { ShowProgress = false; }
    }

    /// <summary>A new pack takes the modpack's whole config folder (and its default configs), never over files it already has.</summary>
    static void CopyAllConfig(ModSource src, InstalledPack pack)
    {
        foreach (var folder in new[] { "config", "defaultconfigs", "kubejs" })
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
