using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>One line of the Mods tab's Updates list.</summary>
public partial class ModUpdateVm : ObservableObject
{
    public ModUpdate Update { get; init; } = null!;
    public string Title => Update.Title;
    public string Versions => $"{Update.From} → {Update.To}";
    public string Note => Update.HeldBack ?? (Update.NewDeps.Count > 0 ? $"Also adds {string.Join(", ", Update.NewDeps)} (needed)" : Update.Target.Type == "release" ? "" : Cap(Update.Target.Type));
    public bool HasNote => Note.Length > 0;
    public bool CanUpdate => Update.CanUpdate;
    public bool HeldBack => !Update.CanUpdate;
    [ObservableProperty] bool _busy;
    static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
}

/// <summary>
/// 0.9.16: mod updates from Modrinth, world backups every 30 minutes while hosting, and the console's
/// live RAM, CPU and TPS graphs.
/// </summary>
public partial class MainViewModel
{
    // ------------------------------------------------------------------ mod updates

    public ObservableCollection<ModUpdateVm> ModUpdates { get; } = new();
    [ObservableProperty] bool _checkingModUpdates;
    [ObservableProperty] bool _updatingMods;
    const string UpdatesHint = "Only versions for this pack's Minecraft and loader are offered. Every update can be undone.";
    [ObservableProperty] string _modUpdatesLine = UpdatesHint;
    [ObservableProperty] bool _hasModUpdates;
    [ObservableProperty] bool _modUpdatesOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpdateAll))] int _modUpdateCount;
    public bool CanUpdateAll => ModUpdateCount > 0;
    string? _updatesSlug;
    readonly Dictionary<string, DateTime> _updatesCheckedAt = new();
    int _updatesSeq;

    /// <summary>Check by itself when a pack is opened in the Mods tab (once every 30 minutes per pack).</summary>
    void MaybeAutoCheckModUpdates(InstalledPack pack)
    {
        if (_updatesSlug != pack.Slug) { ModUpdates.Clear(); HasModUpdates = false; ModUpdateCount = 0; ModUpdatesLine = UpdatesHint; ModUpdatesOpen = false; }
        if (_updatesCheckedAt.TryGetValue(pack.Slug, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(30) && _updatesSlug == pack.Slug) return;
        if (CheckingModUpdates && _updatesSlug == pack.Slug) return;   // 0.9.26: a check asked for from the Packs tab is already running
        _ = CheckModUpdatesCoreAsync(pack, quiet: true);
    }

    [RelayCommand]
    Task CheckModUpdates() => ModsPack?.Pack is { Meta: not null } pack ? CheckModUpdatesCoreAsync(pack, quiet: false) : Task.CompletedTask;

    async Task CheckModUpdatesCoreAsync(InstalledPack pack, bool quiet)
    {
        var seq = ++_updatesSeq;
        _updatesSlug = pack.Slug;
        CheckingModUpdates = true;
        ModUpdatesLine = "Checking Modrinth for newer versions…";
        try
        {
            var list = await Task.Run(() => MCserver.Core.ModUpdates.CheckAsync(pack));
            if (seq != _updatesSeq) return;
            _updatesCheckedAt[pack.Slug] = DateTime.UtcNow;
            ModUpdates.Clear();
            foreach (var u in list) ModUpdates.Add(new ModUpdateVm { Update = u });
            var ok = list.Count(u => u.CanUpdate);
            var held = list.Count - ok;
            ModUpdateCount = ok;
            HasModUpdates = list.Count > 0;
            ModUpdatesLine = ok == 0 && held == 0 ? "All Modrinth mods are up to date."
                : ok == 0 ? $"Up to date. {held} newer {(held == 1 ? "version is" : "versions are")} held back so the pack doesn't break."
                : $"{ok} {(ok == 1 ? "mod has" : "mods have")} a newer version for this pack" + (held > 0 ? $", {held} held back." : ".");
            if (!quiet && list.Count > 0) ModUpdatesOpen = true;
            if (!quiet && ok == 0) Toast?.Invoke("No updates", ModUpdatesLine, "info");
        }
        catch (Exception e)
        {
            if (seq != _updatesSeq) return;
            ModUpdatesLine = quiet ? UpdatesHint : "Couldn't check for updates: " + e.Message;
            if (!quiet) Toast?.Invoke("Couldn't check for updates", e.Message, "bad");
        }
        finally { if (seq == _updatesSeq) CheckingModUpdates = false; }
    }

    [RelayCommand]
    void ToggleModUpdates() => ModUpdatesOpen = !ModUpdatesOpen;

    [RelayCommand]
    Task UpdateAllMods() => ModsPack?.Pack is { } pack ? UpdateModsAsync(pack, ModUpdates.Where(u => u.CanUpdate).ToList()) : Task.CompletedTask;

    [RelayCommand]
    Task UpdateOneMod(ModUpdateVm u) => ModsPack?.Pack is { } pack ? UpdateModsAsync(pack, new() { u }) : Task.CompletedTask;

    async Task UpdateModsAsync(InstalledPack pack, List<ModUpdateVm> items)
    {
        if (items.Count == 0 || UpdatingMods) return;
        if (ModsLocked(pack)) return;
        UpdatingMods = true;
        foreach (var i in items) i.Busy = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Saving the mods first…";
        try
        {
            // A full copy of the mods first (History → Mod rollback), on top of the update's own Undo.
            await SnapshotAsync(pack, items.Count == 1 ? $"before updating {items[0].Title}" : $"before updating {items.Count} mods");
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] + "…" : ProgressText);
            var r = await Task.Run(() => MCserver.Core.ModUpdates.ApplyAsync(pack, items.Select(i => i.Update).ToList(), MyName.Length > 0 ? MyName : null, progress));
            var text = (r.Updated.Count == 1 ? $"{r.Updated[0].title} {r.Updated[0].from} → {r.Updated[0].to}" : $"Updated {r.Updated.Count} mods")
                + (r.DepsAdded.Count > 0 ? $", and added {string.Join(", ", r.DepsAdded)} (needed)." : ".");
            ShowFixNote(new LastFix { Pack = pack.Slug, PackTitle = pack.Title, Status = "fixed", Snapshot = r.SnapshotId, Message = text + " Undo puts the old versions back." }, "Mods updated");
            Toast?.Invoke("Mods updated", text + " Your friends get it automatically.", "good");
            foreach (var i in items) ModUpdates.Remove(i);
            ModUpdateCount = ModUpdates.Count(u => u.CanUpdate);
            HasModUpdates = ModUpdates.Count > 0;
            ModUpdatesLine = ModUpdateCount == 0 ? "All Modrinth mods are up to date." : $"{ModUpdateCount} more {(ModUpdateCount == 1 ? "mod has" : "mods have")} a newer version.";
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't update", e.Message + " Nothing was changed.", "bad"); }
        finally
        {
            foreach (var i in items) i.Busy = false;
            UpdatingMods = false;
            ShowProgress = false;
        }
    }

    // ------------------------------------------------------------------ backups while hosting

    static readonly TimeSpan BackupEvery = TimeSpan.FromMinutes(30);
    [ObservableProperty] bool _autoBackup = true;
    partial void OnAutoBackupChanged(bool value)
    {
        if (Core.Settings.AutoBackup == value) return;
        Core.Settings.AutoBackup = value;
        Core.Settings.Save();
    }

    DateTime _lastLiveBackup;
    bool _playersSinceBackup;
    bool _liveBackupRunning;

    /// <summary>Every 30 minutes of hosting with someone playing, copy the world without stopping the server.</summary>
    async Task LiveBackupTickAsync()
    {
        var server = Core.Server;
        if (!server.Running) { _lastLiveBackup = default; _playersSinceBackup = false; return; }
        if (!server.Ready || server.CurrentSlug is not { } slug) return;
        if (_lastLiveBackup == default) _lastLiveBackup = DateTime.UtcNow;
        if (server.Players.Count > 0) _playersSinceBackup = true;
        if (!Core.Settings.AutoBackup || _liveBackupRunning || !_playersSinceBackup || DateTime.UtcNow - _lastLiveBackup < BackupEvery) return;
        _liveBackupRunning = true;
        try
        {
            var flushed = await server.PauseSavesAsync(TimeSpan.FromSeconds(30));
            try
            {
                if (!flushed) { AppendLog("[mcserver] backup skipped: the server didn't finish saving in time"); return; }
                var dir = Path.Combine(Paths.Packs, slug);
                var b = await Task.Run(() => History.BackupWorld(dir, History.WhileHostingLabel));
                if (b is not null) AppendLog($"[mcserver] world backed up ({b.Size / 1048576.0:0.#} MB). Restore it from the pack's History.");
            }
            finally { server.ResumeSaves(); }
            _lastLiveBackup = DateTime.UtcNow;
            _playersSinceBackup = server.Players.Count > 0;
            if (_historyPack?.Pack.Slug == slug) LoadHistory();
        }
        catch (Exception e) { AppendLog($"[mcserver] world backup failed: {e.Message}"); _lastLiveBackup = DateTime.UtcNow; }
        finally { _liveBackupRunning = false; }
    }

    // ------------------------------------------------------------------ live stats

    const int StatPoints = 60;            // 2 minutes at one sample every 2 s
    readonly Series _ram = new(StatPoints), _cpu = new(StatPoints), _tps = new(StatPoints);
    [ObservableProperty] double[] _ramPoints = Array.Empty<double>();
    [ObservableProperty] double[] _cpuPoints = Array.Empty<double>();
    [ObservableProperty] double[] _tpsPoints = Array.Empty<double>();
    [ObservableProperty] double _ramMax = 1;
    [ObservableProperty] string _ramText = "-";
    [ObservableProperty] string _cpuText = "-";
    [ObservableProperty] string _tpsText = "-";
    [ObservableProperty] string _tpsTip = "Ticks per second: 20 is perfect, under 15 feels laggy.";
    [ObservableProperty] bool _tpsLow;
    DateTime _tpsAskedAt;
    int _statTicks;

    /// <summary>Lines answering MCserver's own TPS question stay out of the console.</summary>
    bool SwallowStatLine(string line)
    {
        if (ServerStats.ParseTps(line) is { } tps)
        {
            _tps.Add(tps);
            TpsPoints = _tps.ToArray();
            TpsText = tps.ToString("0.0");
            TpsLow = tps < 15;
        }
        return DateTime.UtcNow - _tpsAskedAt < TimeSpan.FromSeconds(4) && ServerStats.IsTpsReply(line);
    }

    void StatsTick()
    {
        var server = Core.Server;
        if (server.Sample() is not { } s)
        {
            if (_ram.Count > 0) { _ram.Clear(); _cpu.Clear(); _tps.Clear(); RamPoints = CpuPoints = TpsPoints = Array.Empty<double>(); }
            RamText = CpuText = TpsText = "-"; TpsLow = false;
            return;
        }
        var gb = s.ramBytes / 1073741824.0;
        _ram.Add(gb); _cpu.Add(s.cpuPct);
        var limit = server.MemoryMb / 1024.0;
        RamMax = Math.Max(limit, _ram.ToArray().DefaultIfEmpty(0).Max()) * 1.05;
        RamPoints = _ram.ToArray(); CpuPoints = _cpu.ToArray();
        RamText = limit > 0 ? $"{gb:0.0} / {limit:0.#} GB" : $"{gb:0.0} GB";
        CpuText = $"{s.cpuPct:0}%";
        if (server.Ready && ++_statTicks % 5 == 0)
        {
            if (ServerStats.TpsCommand(server.Loader, server.McVersion) is { } cmd) { _tpsAskedAt = DateTime.UtcNow; server.SendCommand(cmd); }
            else TpsTip = "This Minecraft version can't report TPS (it needs 1.20.3 or newer, or Forge/NeoForge).";
        }
    }

    /// <summary>Started once from InitAsync: stats every 2 s, the backup check every minute.</summary>
    async Task HostingLoopAsync()
    {
        AutoBackup = Core.Settings.AutoBackup;
        var t = new PeriodicTimer(TimeSpan.FromSeconds(2));
        int n = 0;
        while (await t.WaitForNextTickAsync())
        {
            try
            {
                await _ui(StatsTick);
                if (++n % 30 == 0) await _ui(() => _ = LiveBackupTickAsync());
            }
            catch { }
        }
    }
}
