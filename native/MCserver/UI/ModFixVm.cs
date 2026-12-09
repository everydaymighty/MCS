using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>One line of a mod's Version menu.</summary>
public partial class ModVersionVm : ObservableObject
{
    public ModVersionInfo Info { get; init; } = null!;
    public ModItemVm Owner { get; init; } = null!;
    public bool IsCurrent { get; init; }
    public string Number => Info.Short;
    public string Detail => (Info.Type == "release" ? "" : Cap(Info.Type) + " · ") + Info.Published.LocalDateTime.ToString("MMM d, yyyy");
    public bool CanUse => !IsCurrent;
    static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
}

/// <summary>0.9.11: a mod row's Version menu.</summary>
public partial class ModItemVm
{
    public ObservableCollection<ModVersionVm> Versions { get; } = new();
    [ObservableProperty] bool _versionsOpen;
    [ObservableProperty] bool _versionsLoading;
    [ObservableProperty] string _versionsNote = "";
}

/// <summary>
/// 0.9.11: pick a mod's version, undo it, turn a mod off, and fix "this mod needs another version" crashes
/// of the hosted server (live) and of the player's game (watched after Play, and checked again before the next Play).
/// </summary>
public partial class MainViewModel
{
    const int VersionsShown = 25;

    // ------------------------------------------------------------------ Version menu

    [RelayCommand]
    async Task ToggleModVersions(ModItemVm mod)
    {
        if (mod.VersionsOpen) { mod.VersionsOpen = false; return; }
        if (ModsPack?.Pack is not { Meta: { } meta } pack) return;
        foreach (var m in PackMods) if (m != mod) m.VersionsOpen = false;
        mod.Versions.Clear();
        mod.VersionsNote = "";
        mod.VersionsOpen = true;
        mod.VersionsLoading = true;
        try
        {
            var (inst, versions) = await Task.Run(() => ModFix.VersionsAsync(pack, mod.Entry.FileName));
            foreach (var v in versions.Take(VersionsShown))
                mod.Versions.Add(new ModVersionVm { Info = v, Owner = mod, IsCurrent = v.Id == inst.Version?.Id });
            var where = $"{Launchers.LoaderName(meta.Loader)} on Minecraft {meta.McVersion}";
            mod.VersionsNote = versions.Count == 0 ? $"No versions of {mod.Title} for {where}."
                : inst.Version is { } cur && versions.All(v => v.Id != cur.Id) ? $"Installed: {cur.Short}, which isn't made for {where}. Pick one below."
                : $"For {where}, newest first." + (versions.Count > VersionsShown ? $" Showing {VersionsShown} of {versions.Count}." : "");
        }
        catch (Exception e) { mod.VersionsNote = e.Message; }
        finally { mod.VersionsLoading = false; }
    }

    [RelayCommand]
    async Task UseModVersion(ModVersionVm v)
    {
        if (ModsPack?.Pack is not { } pack) return;
        v.Owner.Busy = true;
        try { await SetModVersionAsync(pack, v.Owner.Entry.FileName, v.Info.Id); }
        catch { }
        finally { v.Owner.Busy = false; }
    }

    /// <summary>Switch a mod to a Modrinth version. Throws when it can't (so FM's job reports why); the window gets a toast too.</summary>
    public async Task SetModVersionAsync(InstalledPack pack, string file, string versionId)
    {
        if (ModsLocked(pack)) throw new InvalidOperationException("Stop the server first. You can't change a pack's mods while you're hosting it.");
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Switching the mod's version…";
        try
        {
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] + "…" : ProgressText);
            var r = await Task.Run(() => ModFix.SetVersionAsync(pack, file, versionId, MyName.Length > 0 ? MyName : null, progress));
            var text = $"{r.Title} {r.From} → {r.To}" + (r.DepsAdded.Count > 0 ? $", and added {string.Join(", ", r.DepsAdded)} (needed)." : ".");
            ShowFixNote(new LastFix { Pack = pack.Slug, PackTitle = pack.Title, Status = "fixed", Snapshot = r.SnapshotId, Message = text }, "Version switched");
            Toast?.Invoke("Version switched", text + " Your friends get it automatically.", "good");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't switch the version", e.Message, "bad"); throw; }
        finally { ShowProgress = false; }
    }

    /// <summary>Undo a version switch, auto-fix or turn-off. Throws when it can't.</summary>
    public async Task RollbackModSnapshotAsync(InstalledPack pack, string id)
    {
        if (ModsLocked(pack)) throw new InvalidOperationException("Stop the server first. You can't change a pack's mods while you're hosting it.");
        try
        {
            var info = await Task.Run(() => MCserver.Core.ModSnapshots.Rollback(pack, id));
            ModFix.NoteRollback(pack.Dir, id);
            if (_fixNoteSnapshot == id) FixNoteVisible = false;
            Toast?.Invoke("Undone", $"{Cap1(info.Label)} is undone. Your friends get the same mods.", "good");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't undo", e.Message, "bad"); throw; }
    }

    /// <summary>Turn a mod off (its jar leaves the pack, kept for Undo). Throws when it can't.</summary>
    public async Task TurnOffModAsync(InstalledPack pack, string file, string? reason = null)
    {
        if (ModsLocked(pack)) throw new InvalidOperationException("Stop the server first. You can't change a pack's mods while you're hosting it.");
        try
        {
            var info = await Task.Run(() => ModFix.TurnOff(pack, file, MyName.Length > 0 ? MyName : null, reason));
            var title = info.Changes.FirstOrDefault()?.Title ?? file;
            ShowFixNote(new LastFix { Pack = pack.Slug, PackTitle = pack.Title, Status = "fixed", Snapshot = info.Id, Message = $"{title} is off. Play again; Undo turns it back on." }, "Mod turned off");
            Toast?.Invoke("Mod turned off", $"{title} is out of {pack.Title} for now. Undo puts it back.", "info");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't turn it off", e.Message, "bad"); throw; }
    }

    // ------------------------------------------------------------------ the "Fixed it" note

    [ObservableProperty] bool _fixNoteVisible;
    [ObservableProperty] string _fixNoteTitle = "";
    [ObservableProperty] string _fixNoteText = "";
    [ObservableProperty] bool _fixNoteGood;
    [ObservableProperty] bool _fixNoteCanUndo;
    [ObservableProperty] bool _fixNoteCanTurnOff;
    [ObservableProperty] string _fixNoteTurnOffText = "";
    [ObservableProperty] bool _fixNoteBusy;
    string? _fixNotePack, _fixNoteSnapshot, _fixNoteOffFile;

    void ShowFixNote(LastFix f, string? title = null)
    {
        _fixNotePack = f.Pack;
        _fixNoteSnapshot = f.Undone ? null : f.Snapshot;
        var off = f.CannotFix.FirstOrDefault(c => c.CanTurnOff && c.File is not null);
        _fixNoteOffFile = off?.File;
        FixNoteTitle = title ?? (f.Status switch
        {
            "fixed" => $"{f.PackTitle}: fixed a mod that stopped {(f.Source == "game" ? "the game" : "the server")}",
            "partly" => $"{f.PackTitle}: fixed part of it",
            "repeat" => $"{f.PackTitle}: still stopping",
            _ => $"{f.PackTitle}: a mod doesn't fit",
        });
        FixNoteText = f.Message;
        FixNoteGood = f.Status is "fixed" or "partly";
        FixNoteCanUndo = _fixNoteSnapshot is not null;
        FixNoteCanTurnOff = off is not null && f.Status != "locked";
        FixNoteTurnOffText = off is null ? "" : $"Turn {off.Title} off";
        FixNoteVisible = true;
    }

    InstalledPack? FixNotePack() => _fixNotePack is { } s ? MCserver.Core.Packs.ListInstalled().FirstOrDefault(p => p.Slug == s && p.Ready) : null;

    [RelayCommand]
    async Task UndoFix()
    {
        if (FixNotePack() is not { } pack || _fixNoteSnapshot is not { } id) return;
        FixNoteBusy = true;
        try { await RollbackModSnapshotAsync(pack, id); FixNoteVisible = false; } catch { }
        finally { FixNoteBusy = false; }
    }

    [RelayCommand]
    async Task TurnOffFromNote()
    {
        if (FixNotePack() is not { } pack || _fixNoteOffFile is not { } file) return;
        FixNoteBusy = true;
        try { await TurnOffModAsync(pack, file, "it stopped the game"); } catch { }
        finally { FixNoteBusy = false; }
    }

    [RelayCommand]
    void DismissFix() => FixNoteVisible = false;

    // ------------------------------------------------------------------ crashes

    bool _autoFixing;
    string? _lastServerSlug;
    readonly List<string> _serverLines = new();
    CancellationTokenSource? _gameWatch;

    /// <summary>Hook the server's log and exit. Called once from InitAsync.</summary>
    void InitModFix()
    {
        Core.Server.StateChanged += () => { if (Core.Server.CurrentSlug is { } s) _lastServerSlug = s; };
        Core.Server.LogLine += line =>
        {
            lock (_serverLines)
            {
                if (line.StartsWith("[mcserver] starting", StringComparison.Ordinal)) _serverLines.Clear();
                _serverLines.Add(line);
                if (_serverLines.Count > 6000) _serverLines.RemoveRange(0, 1000);
            }
        };
        Core.Server.Exited += (code, intentional) =>
        {
            if (intentional || _lastServerSlug is not { } slug) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);   // the last output lines can come in after the exit
                List<string> lines;
                lock (_serverLines) lines = _serverLines.ToList();
                try
                {
                    var log = Path.Combine(Paths.Packs, slug, "logs", "latest.log");
                    if (File.Exists(log) && File.GetLastWriteTimeUtc(log) > DateTime.UtcNow.AddMinutes(-10)) lines.AddRange(LoaderErrors.ReadTail(log).Split('\n'));
                }
                catch { }
                await _ui(() => _ = AutoFixAfterCrashAsync(slug, lines, "server"));
            });
        };
    }

    /// <summary>Read a crash's log and fix the mods (one attempt per crash; never restarts anything).</summary>
    async Task<bool> AutoFixAfterCrashAsync(string slug, List<string> lines, string source)
    {
        if (_autoFixing || LoaderErrors.Parse(lines).Count == 0) return false;
        var pack = MCserver.Core.Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug && p.Ready);
        if (pack?.Meta is null) return false;
        _autoFixing = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"A mod stopped {(source == "game" ? "the game" : "the server")}. Finding a version that fits…";
        try
        {
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] + "…" : ProgressText);
            var locked = Core.Server.CurrentSlug == slug;
            var fix = await Task.Run(() => ModFix.AutoFixAsync(pack, lines, source, locked, onProgress: progress));
            if (fix is null) return false;
            ShowFixNote(fix);
            Toast?.Invoke(FixNoteTitle, fix.Message, fix.Status is "fixed" or "partly" ? "good" : "bad");
            if (fix.Fixed.Count > 0) await AfterModsChanged(slug);
            return fix.Fixed.Count > 0;
        }
        catch (Exception e) { Toast?.Invoke("Couldn't fix the mods", e.Message, "bad"); return false; }
        finally { _autoFixing = false; ShowProgress = false; }
    }

    /// <summary>Watch the game just started from this folder for a mod version crash.</summary>
    void WatchGame(string gameDir, string slug)
    {
        _gameWatch?.Cancel();
        var cts = _gameWatch = new CancellationTokenSource();
        var started = DateTime.UtcNow.AddSeconds(-5);
        _ = Task.Run(async () =>
        {
            var lines = await GameLogWatch.WatchAsync(gameDir, started, cts.Token);
            if (lines is not null && !cts.IsCancellationRequested) await _ui(() => _ = AutoFixAfterCrashAsync(slug, lines, "game"));
        });
    }

    /// <summary>Before Play: did the game stop on a mod error last time (while MCserver wasn't watching)? Fix that first.</summary>
    async Task<bool> CheckLastGameAsync(string gameDir, InstalledPack pack)
    {
        try
        {
            var since = pack.Meta?.Revision ?? DateTimeOffset.MinValue;
            if (ModFix.ReadLastFix(pack.Dir) is { } last && last.At > since) since = last.At;
            var lines = await Task.Run(() => GameLogWatch.ReadSince(gameDir, since == DateTimeOffset.MinValue ? DateTime.MinValue : since.UtcDateTime));
            return lines is not null && await AutoFixAfterCrashAsync(pack.Slug, lines, "game");
        }
        catch { return false; }
    }

    /// <summary>For --show modfix (screenshots): open the first mod's Version menu and show the last fix note.</summary>
    internal async Task ShowModFixDemoAsync(string? filter = null)
    {
        if (filter is not null) ModsFilter = filter;
        if (PackMods.FirstOrDefault() is { } first) await ToggleModVersions(first);
        foreach (var p in MCserver.Core.Packs.ListInstalled())
            if (ModFix.ReadLastFix(p.Dir) is { } f) { ShowFixNote(f); break; }
    }
}
