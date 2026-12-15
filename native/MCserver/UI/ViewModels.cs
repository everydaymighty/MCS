using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCserver.Core;
using Microsoft.Win32;

namespace MCserver.UI;

public partial class FriendVm : ObservableObject
{
    [ObservableProperty] string _displayName = "";
    [ObservableProperty] string _subName = "";
    [ObservableProperty] string _activity = "";
    [ObservableProperty] Brush _statusBrush = Brushes.Gray;
    [ObservableProperty] Brush _activityBrush = Brushes.Gray;
    [ObservableProperty] string _avatarUrl = "";
    [ObservableProperty] bool _canHandOff;
    [ObservableProperty] bool _isHost;
    [ObservableProperty] bool _isOffline;
    [ObservableProperty] bool _busy;
    /// <summary>0.9.23: badges shown next to their name, like LogsPC's Co-creator.</summary>
    [ObservableProperty] List<BadgeVm> _badges = new();
    [ObservableProperty] bool _hasBadges;
    internal string BadgeSig = "";
    public FriendInfo Info { get; set; } = null!;
    public string Key => Info.Ip ?? Info.Name;
}

public partial class PackVm : ObservableObject
{
    public InstalledPack Pack { get; init; } = null!;
    public string Title => Pack.Title;
    public string Loader => Pack.Meta is { } m ? $"{Launchers.LoaderName(m.Loader)} {m.LoaderVersion}" : "Install incomplete";
    public string Mc => Pack.Meta?.McVersion is { } v ? $"Minecraft {v}" : "";
    public string Version => Pack.Meta?.VersionNumber is { } v ? $"v{v}" : Pack.Meta?.Revision is { } r && r > DateTimeOffset.MinValue ? $"Updated {r.LocalDateTime:MMM d, h:mm tt}" : "";
    public bool FromModrinth => Pack.Meta?.ModrinthProject is not null;
    /// <summary>0.9.26: made by us (New pack, Make a pack, or a friend's made pack). These come first, with a "Made by us" tag.</summary>
    public bool Made => MCserver.Core.Packs.IsMade(Pack);
    /// <summary>The pack's own icon (icon.png, e.g. from New pack), or null for the cube.</summary>
    public ImageSource? IconImage { get; } 
    public bool HasIcon => IconImage is not null;

    public PackVm() { }
    public PackVm(InstalledPack pack)
    {
        Pack = pack;
        IconImage = LoadIcon(Path.Combine(pack.Dir, PackCreator.IconFile));
    }

    static ImageSource? LoadIcon(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > PackCreator.MaxIconBytes) return null;
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;   // don't keep the file open
            bmp.UriSource = new Uri(file);
            bmp.DecodePixelWidth = 80;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
    [ObservableProperty] bool _updating;
    /// <summary>"Only Logan, Ben" when the pack is shared with chosen friends; empty for everyone.</summary>
    [ObservableProperty] string _shareLabel = "";
    [ObservableProperty] bool _isPrivate;
    [ObservableProperty] string _shareTip = "Share: everyone on your network has this pack";
    public void SetShare(PackShare share)
    {
        IsPrivate = !share.Everyone;
        ShareLabel = IsPrivate ? PackSharing.Describe(share) : "";
        ShareTip = IsPrivate ? $"Share: {PackSharing.Describe(share)} can see and get this pack" : "Share: everyone on your network can see and get this pack";
    }
    public bool Ready => Pack.Ready;
    [ObservableProperty] bool _isRunning;
    [ObservableProperty] bool _canHost;
    /// <summary>Who has this pack (you and friends), live ones first.</summary>
    public ObservableCollection<PackPersonVm> People { get; } = new();
    [ObservableProperty] string _peopleLine = "";
    [ObservableProperty] bool _hasPeople;
    string _peopleKey = "";

    public void SetPeople(List<PackPersonVm> people)
    {
        var key = string.Join(",", people.Select(p => p.Name + (p.Live ? "*" : "")));
        if (key == _peopleKey) return;
        _peopleKey = key;
        People.Clear();
        foreach (var p in people) People.Add(p);
        HasPeople = people.Count > 0;
        var live = people.Count(p => p.Live);
        PeopleLine = (people.Count == 1 ? "1 has it" : $"{people.Count} have it") + (live > 0 ? $" · {live} on it now" : "");
    }
    static string Cap(string? s) => string.IsNullOrEmpty(s) ? "" : char.ToUpper(s[0]) + s[1..];
}

public partial class HistoryItemVm : ObservableObject
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string When { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool IsWorld { get; init; }
    [ObservableProperty] bool _busy;
}

public record PackPersonVm(string Name, string HeadUrl, bool Live, string Tip, bool IsMe, string? McName = null);

/// <summary>One line of the Tailscale check in Add a friend.</summary>
public class TsRowVm
{
    public TsRow Row { get; }
    public TsRowVm(TsRow row) => Row = row;
    public string Text => Row.Text;
    public bool Ok => Row.Ok;
    public bool HasFix => Row.Fix != TsFix.None && Row.FixLabel is not null;
    public string FixLabel => Row.FixLabel ?? "";
}

/// <summary>A friend in the Share picker.</summary>
public partial class ShareFriendVm : ObservableObject
{
    public string Name { get; init; } = "";
    public string Sub { get; init; } = "";
    public string Ip { get; init; } = "";
    public string HeadUrl { get; init; } = "";
    [ObservableProperty] bool _selected;
}

public partial class HitVm : ObservableObject
{
    public SearchHit Hit { get; init; } = null!;
    public string Title => Hit.Title;
    public string Description => Hit.Description;
    public string Downloads => Hit.Downloads >= 1_000_000 ? $"{Hit.Downloads / 1_000_000.0:0.#}M downloads"
        : Hit.Downloads >= 1000 ? $"{Hit.Downloads / 1000.0:0.#}K downloads" : $"{Hit.Downloads} downloads";
    public string? Icon => Hit.Icon;
    [ObservableProperty] bool _installing;
}

public partial class OfferVm : ObservableObject
{
    public PackOffer Offer { get; init; } = null!;
    public string Title => Offer.Title;
    public string Detail => $"{(Offer.IsUpdate ? "Newer copy" : "Shared")} by {Offer.FromName}" + (Offer.McVersion is { } v ? $" · Minecraft {v}" : "");
    public string Action => Offer.IsUpdate ? "Update" : "Get";
    [ObservableProperty] bool _busy;
}

public partial class InstanceVm : ObservableObject
{
    public LauncherInstance Inst { get; init; } = null!;
    public string Name => Inst.Name;
    public string Detail => Inst.McVersion is null ? "Version unknown"
        : $"{(Inst.Loader is { } l && l != "vanilla" ? Launchers.LoaderName(l) + " · " : "")}Minecraft {Inst.McVersion}";
    public string LinkedTo { get; init; } = "";
    public bool IsLinked => LinkedTo.Length > 0;
    /// <summary>0.9.22: a modded instance not set up by MCserver can be made into a pack, whole.</summary>
    public bool CanMakePack => !IsLinked && Inst.McVersion is not null && Inst.Loader is { } l && l != "vanilla";
    [ObservableProperty] bool _busy;
}

public partial class LauncherVm : ObservableObject
{
    public LauncherInfo Info { get; init; } = null!;
    public string Name => Info.Name;
    public string Count => Info.Instances.Count switch { 0 => "No instances yet", 1 => "1 instance", var n => $"{n} instances" };
    public List<InstanceVm> Instances { get; init; } = new();
    public bool CanCreate => Info.Kind is LauncherKind.Prism or LauncherKind.MultiMC or LauncherKind.Official or LauncherKind.ModrinthApp;
    public string CreateLabel => Info.Kind switch
    {
        LauncherKind.Official => "Add profile",
        LauncherKind.ModrinthApp => "Import pack",
        _ => "New instance",
    };
    [ObservableProperty] bool _busy;
}

public partial class ModItemVm : ObservableObject
{
    public ModEntry Entry { get; init; } = null!;
    public string Title => Entry.Title;
    public string Sub => Entry.ClientOnly ? $"{Entry.FileName} · only on players' PCs" : Entry.FileName;
    public string? Icon => Entry.Icon;
    public string Description => Entry.Description ?? "";
    // 0.9.13: click a mod to open its details.
    [ObservableProperty] bool _detailsOpen;
    public string DetailsText => string.IsNullOrWhiteSpace(Entry.Description) ? "No description for this mod." : Entry.Description!;
    public bool HasPage => !string.IsNullOrEmpty(Entry.ProjectId);
    [ObservableProperty] bool _busy;
}

public partial class ModHitVm : ObservableObject
{
    ModHit _hit = null!;
    public ModHit Hit { get => _hit; init { _hit = value; Blocked = value.Blocked; } }
    public string Title => Hit.Title;
    public string Description => Hit.Description;
    public string? Icon => Hit.Icon;
    public string Note { get; init; } = "";
    /// <summary>Its top categories, as names.</summary>
    public List<string> Tags { get; init; } = new();
    public bool HasTags => Tags.Count > 0;
    public string Downloads => Hit.Downloads >= 1_000_000 ? $"{Hit.Downloads / 1_000_000.0:0.#}M downloads"
        : Hit.Downloads >= 1000 ? $"{Hit.Downloads / 1000.0:0.#}K downloads" : $"{Hit.Downloads} downloads";
    [ObservableProperty] bool _busy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAdd), nameof(ShowOpen))] bool _added;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAdd), nameof(ShowOpen))] bool _blocked;
    public bool CanAdd => !Added && !Blocked;
    /// <summary>Blocked CurseForge mods: open the website instead of Add.</summary>
    public bool ShowOpen => !Added && Blocked && Hit.Url is not null;
}

public record ModSortOption(string Id, string Name);
public record ModSourceOption(string Id, string Name);

public record LogLine(string Text, Brush Brush);

public enum HeroState { NeedTailscale, Idle, Hosting, FriendHosting }

public partial class MainViewModel : ObservableObject
{
    public AppCore Core { get; } = new();
    readonly Func<Action, Task> _ui;

    public ObservableCollection<FriendVm> Friends { get; } = new();
    public ObservableCollection<PackVm> Packs { get; } = new();
    public ObservableCollection<HitVm> SearchResults { get; } = new();
    /// <summary>0.9.26: popular modpacks on Modrinth, under your own packs (ones you already have are left out).</summary>
    public ObservableCollection<HitVm> PopularPacks { get; } = new();
    List<SearchHit> _popularAll = new();
    [ObservableProperty] bool _hasPopular;
    [ObservableProperty] bool _popularLoading;
    [ObservableProperty] string _popularNote = "";
    const int PopularShown = 10;
    public ObservableCollection<LogLine> Log { get; } = new();
    public ObservableCollection<OfferVm> Offers { get; } = new();
    public ObservableCollection<LauncherVm> LaunchersList { get; } = new();

    // --- mods
    public ObservableCollection<ModItemVm> PackMods { get; } = new();
    public ObservableCollection<ModHitVm> ModHits { get; } = new();
    List<ModItemVm> _allMods = new();
    string? _modsSlug;
    [ObservableProperty] PackVm? _modsPack;
    [ObservableProperty] string _modsFilter = "";
    [ObservableProperty] string _modSearchText = "";
    [ObservableProperty] bool _modsLoading;
    [ObservableProperty] bool _modsSearching;
    [ObservableProperty] string _modsHeader = "";
    [ObservableProperty] string _modsLoaderNote = "";
    [ObservableProperty] string _modsLastChange = "";
    [ObservableProperty] bool _hasModHits;
    [ObservableProperty] bool _canLoadMoreMods;
    public event Action? ShowModsTab;
    partial void OnModsPackChanged(PackVm? value)
    {
        if (value?.Pack.Slug != _modsSlug) _ = LoadModsAsync();
        // 0.9.18: the "bring mods from" list is checked against this pack, and the hosting check is per pack.
        HostingIssues.Clear(); HasHostingIssues = false; HostingLine = "";
        if (TransferOpen) { _ = RefreshTransferSourcesAsync(); _ = LoadTransferAsync(); }
    }
    partial void OnModsFilterChanged(string value) => ApplyModsFilter();
    [ObservableProperty] PackVm? _launcherPack;
    [ObservableProperty] bool _noLaunchers;
    [ObservableProperty] string _launcherPackNote = "";
    partial void OnLauncherPackChanged(PackVm? value) => LauncherPackNote = value?.Pack.Meta is not { } m ? ""
        : ClientPack.HasExactClientList(value.Pack.Dir)
            ? $"Needs {Launchers.LoaderName(m.Loader)} {m.LoaderVersion} on Minecraft {m.McVersion}. Client-only mods from the pack are included."
            : $"Needs {Launchers.LoaderName(m.Loader)} on Minecraft {m.McVersion}. This came from a server pack, so it copies the server's mods. Add client-only extras (minimaps, shaders) yourself.";
    static string Cap(string? s) => string.IsNullOrEmpty(s) ? "" : char.ToUpper(s[0]) + s[1..];
    [ObservableProperty] bool _hasOffers;
    [ObservableProperty] bool _autoUpdatePacks = true;

    public event Action<string, string, string>? Toast;   // title, body, kind
    public event Action? LogAppended;
    public event Action<byte[]?, bool>? SkinLoaded;
    /// <summary>The skin texture shown in the window (FM's 3D character uses it too).</summary>
    public byte[]? SkinPng { get; private set; }
    public bool SkinSlim { get; private set; }

    // --- me
    [ObservableProperty] string _myName = "";
    [ObservableProperty] string _myStatus = "";
    [ObservableProperty] Brush _myStatusBrush = Brushes.Gray;
    [ObservableProperty] bool _editingName;
    [ObservableProperty] string _nameDraft = "";
    [ObservableProperty] bool _skinMissing = true;
    [ObservableProperty] string _skinHint = "Loading your character…";
    [ObservableProperty] string _tailscaleLine = "Checking Tailscale…";

    // --- hero
    [ObservableProperty] HeroState _hero = HeroState.Idle;
    [ObservableProperty] string _heroTitle = "";
    [ObservableProperty] string _heroSub = "";
    [ObservableProperty] string _address = "";
    [ObservableProperty] bool _showAddress;
    [ObservableProperty] bool _canPlay;
    [ObservableProperty] string _hostLine = "Nobody is hosting";
    [ObservableProperty] bool _someoneHosting;
    [ObservableProperty] string _playLabel = "Play";
    [ObservableProperty] bool _launching;
    [ObservableProperty] PackVm? _selectedPack;
    [ObservableProperty] bool _busy;
    [ObservableProperty] string _onlineCount = "";
    [ObservableProperty] bool _noFriends;
    [ObservableProperty] bool _hasPacks;
    [ObservableProperty] bool _hasSearchResults;
    public bool ShowGettingStarted => NoFriends || !HasPacks;
    public Wpf.Ui.Controls.SymbolRegular Step1Icon => NoFriends ? Wpf.Ui.Controls.SymbolRegular.Circle24 : Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24;
    public Wpf.Ui.Controls.SymbolRegular Step2Icon => HasPacks ? Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24 : Wpf.Ui.Controls.SymbolRegular.Circle24;
    partial void OnHasPacksChanged(bool value) { OnPropertyChanged(nameof(ShowGettingStarted)); OnPropertyChanged(nameof(Step2Icon)); }
    partial void OnNoFriendsChanged(bool value) { OnPropertyChanged(nameof(ShowGettingStarted)); OnPropertyChanged(nameof(Step1Icon)); }

    [RelayCommand]
    void ClearSearch() { SearchResults.Clear(); SearchText = ""; SearchEmpty = ""; HasSearchResults = false; }
    [ObservableProperty] string _playersLine = "";

    // --- progress strip
    [ObservableProperty] bool _showProgress;
    [ObservableProperty] string _progressText = "";
    [ObservableProperty] double _progressValue;
    [ObservableProperty] bool _progressIndeterminate = true;

    // --- search / console
    [ObservableProperty] string _searchText = "";
    [ObservableProperty] bool _searching;
    [ObservableProperty] string _searchEmpty = "";
    [ObservableProperty] string _command = "";
    [ObservableProperty] bool _serverRunning;
    [ObservableProperty] string _serverPill = "Not running";

    public string Version => "v" + AppInfo.Version + (AppUpdate.Build > DateTimeOffset.MinValue ? $" · built {AppUpdate.Build.LocalDateTime:MMM d, h:mm tt}" : "");

    // --- settings / add friend
    [ObservableProperty] string _settingsName = "";
    [ObservableProperty] double _memoryGb;          // 0 = automatic
    [ObservableProperty] string _memoryLabel = "Automatic";
    [ObservableProperty] bool _tailscaleInstalled;
    [ObservableProperty] bool _tailscaleOnline;
    /// <summary>"Get Tailscale" only when it isn't on this PC; else "Sign in to Tailscale" or "Connect Tailscale".</summary>
    [ObservableProperty] string _tailscaleButton = "Sign in to Tailscale";
    [ObservableProperty] string _tailscaleAccount = "";
    /// <summary>Which Tailscale network this PC is on, e.g. "On bob@gmail.com's network".</summary>
    [ObservableProperty] string _networkLine = "";
    /// <summary>False when this account only joined someone else's network: then it can't make invite keys.</summary>
    [ObservableProperty] bool _isNetworkOwner = true;
    [ObservableProperty] string _manualFriendText = "";
    public ObservableCollection<string> ManualFriends { get; } = new();
    /// <summary>Friends (users or their PCs) waiting for the owner to approve them on Tailscale.</summary>
    public ObservableCollection<TailscaleInvites.Pending> PendingFriends { get; } = new();
    public bool HasPendingFriends => PendingFriends.Count > 0;
    DateTime _pendingChecked = DateTime.MinValue;
    readonly HashSet<string> _pendingSeen = new();

    /// <summary>With the owner's key saved, look for people waiting for approval (every 30 s, or now).</summary>
    public async Task CheckPendingAsync(bool now = false)
    {
        if (!now && DateTime.UtcNow - _pendingChecked < TimeSpan.FromSeconds(30)) return;
        _pendingChecked = DateTime.UtcNow;
        if (TailscaleInvites.Unprotect(Core.Settings.TailscaleKey) is not { } key) { if (PendingFriends.Count > 0) { PendingFriends.Clear(); OnPropertyChanged(nameof(HasPendingFriends)); } return; }
        List<TailscaleInvites.Pending> list;
        try { list = await TailscaleInvites.ListPendingAsync(key); } catch { return; }
        if (Core.Settings.AutoApproveFriends && list.Count > 0)
        {
            // The owner said yes to approving people they invite: approve everyone waiting.
            var left = new List<TailscaleInvites.Pending>();
            foreach (var p in list)
            {
                try
                {
                    await TailscaleInvites.ApproveAsync(key, p);
                    _ui(() => Toast?.Invoke("Approved " + p.Label, "They show up in Friends once they connect.", "good"));
                }
                catch { left.Add(p); }
            }
            list = left;
        }
        _ui(() =>
        {
            PendingFriends.Clear();
            foreach (var p in list) PendingFriends.Add(p);
            OnPropertyChanged(nameof(HasPendingFriends));
            foreach (var p in list.Where(p => _pendingSeen.Add(p.Kind + p.Id)))
                Toast?.Invoke("A friend is waiting", $"{p.Label} wants to join. Approve them in Friends → Add a friend.", "info");
        });
    }

    [RelayCommand]
    async Task ApproveFriend(TailscaleInvites.Pending? p)
    {
        if (p is null || TailscaleInvites.Unprotect(Core.Settings.TailscaleKey) is not { } key) return;
        try
        {
            await TailscaleInvites.ApproveAsync(key, p);
            PendingFriends.Remove(p);
            OnPropertyChanged(nameof(HasPendingFriends));
            Toast?.Invoke("Approved", $"{p.Label} is in. They show up in Friends once they connect.", "good");
            await CheckPendingAsync(now: true);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't approve", e.Message, "bad"); }
    }
    [ObservableProperty] string _myIp = "";
    [ObservableProperty] string _friendsSummary = "";
    public string DataFolder => Paths.Data;
    public string ProfileHead => MinecraftClient.HeadUrl(string.IsNullOrEmpty(MyName) ? null : MyName);
    partial void OnMyNameChanged(string value) => OnPropertyChanged(nameof(ProfileHead));

    partial void OnMemoryGbChanged(double value) =>
        MemoryLabel = value < 1 ? "Automatic (what the pack asks for)" : $"{(int)value} GB";

    // FM (Praeco's app) sends its theme; the window can match it.
    [ObservableProperty] bool _matchFm = true;
    public bool HasFmTheme => Core.Settings.FmTheme is not null;
    public string FmThemeName => Core.Settings.FmTheme is { } ft ? $"Use the colours of your FM theme{(ft.Name is { } n ? $" ({n})" : "")} for this window." : "";
    public event Action? ThemeChanged;
    public void NotifyThemeChanged() { OnPropertyChanged(nameof(HasFmTheme)); OnPropertyChanged(nameof(FmThemeName)); MatchFm = Core.Settings.MatchFm; }

    // 0.9.12: night and day. The title bar's sun/moon button goes Night → Day → Auto (follows the clock).
    public Wpf.Ui.Controls.SymbolRegular LookIcon => Core.Settings.Look switch
    {
        "day" => Wpf.Ui.Controls.SymbolRegular.WeatherSunny24,
        "auto" => Wpf.Ui.Controls.SymbolRegular.Clock24,
        _ => Wpf.Ui.Controls.SymbolRegular.WeatherMoon24,
    };
    public string LookTip => Core.Settings.Look switch
    {
        "day" => "Day look. Click for Auto (day from 7 AM to 7 PM).",
        "auto" => $"Auto: {(MCserver.UI.FmLook.IsDaytime(MCserver.UI.FmLook.Now()) ? "day" : "night")} right now. Click for Night.",
        _ => "Night look. Click for Day.",
    };
    public void RefreshLook() { OnPropertyChanged(nameof(LookIcon)); OnPropertyChanged(nameof(LookTip)); }

    [RelayCommand]
    void CycleLook()
    {
        var next = Core.Settings.Look switch { "night" => "day", "day" => "auto", _ => "night" };
        Core.Settings.Look = next;
        // Picking a look means MCserver's own, not FM's colours.
        if (Core.Settings.MatchFm && Core.Settings.FmTheme is not null) { Core.Settings.MatchFm = false; MatchFm = false; }
        Core.Settings.Save();
        ThemeChanged?.Invoke();
        RefreshLook();
        Toast?.Invoke(next switch { "day" => "Day look", "auto" => "Auto look", _ => "Night look" },
            next == "auto" ? "Day from 7 AM to 7 PM, night the rest." : "", "good");
    }

    [ObservableProperty] bool _autoPassHost = true;
    [ObservableProperty] bool _autoApproveFriends = true;
    [ObservableProperty] bool _notifyFriends = true;

    public void LoadSettingsForm()
    {
        MatchFm = Core.Settings.MatchFm;
        AutoPassHost = Core.Settings.AutoPassHost;
        AutoApproveFriends = Core.Settings.AutoApproveFriends;
        NotifyFriends = Core.Settings.NotifyFriends;
        OnPropertyChanged(nameof(HasFmTheme)); OnPropertyChanged(nameof(FmThemeName));
        SettingsName = MyName;
        MemoryGb = Core.Settings.MemoryGb ?? 0;
        AutoUpdatePacks = Core.Settings.AutoUpdatePacks;
    }

    [RelayCommand]
    void SaveSettings()
    {
        var n = SettingsName.Trim();
        if (n.Length > 0 && !MinecraftClient.ValidName().IsMatch(n))
        {
            Toast?.Invoke("That isn't a Minecraft name", "Names are 3–16 letters, numbers or underscores.", "bad");
            return;
        }
        Core.Settings.MemoryGb = MemoryGb < 1 ? null : (int)MemoryGb;
        Core.Settings.AutoUpdatePacks = AutoUpdatePacks;
        var themeChanged = Core.Settings.MatchFm != MatchFm;
        Core.Settings.MatchFm = MatchFm;
        Core.Settings.AutoPassHost = AutoPassHost;
        Core.Settings.AutoApproveFriends = AutoApproveFriends;
        Core.Settings.NotifyFriends = NotifyFriends;
        var nameChanged = !string.Equals(n, MyName, StringComparison.Ordinal);
        Core.Settings.MinecraftName = n.Length > 0 ? n : null;
        Core.Settings.Save();
        if (themeChanged) ThemeChanged?.Invoke();
        if (nameChanged) { MyName = n; SkinHint = "Loading your character…"; _ = LoadSkinAsync(); }
        Toast?.Invoke("Settings saved", "", "good");
        SettingsSaved?.Invoke();
    }

    public event Action? SettingsSaved;

    [RelayCommand]
    void DetectName()
    {
        if (MinecraftClient.DetectLauncherName() is { } n) SettingsName = n;
        else Toast?.Invoke("Couldn't find it", "The Minecraft Launcher isn't signed in on this PC. Type your name instead.", "info");
    }

    [RelayCommand]
    static void OpenDataFolder() { try { System.Diagnostics.Process.Start("explorer.exe", Paths.Data); } catch { } }

    [RelayCommand]
    static void OpenTailscaleAdmin() => Deps.OpenUrl("https://login.tailscale.com/admin/machines");

    /// <summary>The host's pack has BlueMap and its map answers: show the Live map button.</summary>
    [ObservableProperty] bool _hasMap;

    [RelayCommand]
    void OpenMap()
    {
        if (Core.OpenMap() is { } why) Toast?.Invoke("No live map", why, "info");
    }

    [RelayCommand]
    void CopyMyIp()
    {
        if (string.IsNullOrEmpty(MyIp)) return;
        try { Clipboard.SetText(MyIp); Toast?.Invoke("Copied", MyIp, "good"); } catch { }
    }

    public MainViewModel(Func<Action, Task> ui) { _ui = ui; }

    public async Task InitAsync()
    {
        Core.Notice += n => { var p = n.Split('|'); _ = _ui(() => Toast?.Invoke(p[0], p.ElementAtOrDefault(1) ?? "", p.ElementAtOrDefault(2) ?? "info")); };
        Core.NetworkChanged += () => _ = _ui(Refresh);
        Core.HandoffPhase += t => _ = _ui(() => { ShowProgress = true; ProgressIndeterminate = true; ProgressText = t; });
        Core.WorldProgress += (stage, pct, detail) => _ = _ui(() => OnWorldProgress(stage, pct, detail));
        // 0.9.16: the answers to MCserver's own TPS question feed the graph instead of the console.
        Core.Server.LogLine += l => _ = _ui(() => { if (!SwallowStatLine(l)) AppendLog(l); });
        InitModFix();
        Core.Server.StateChanged += () => _ = _ui(Refresh);
        Core.PacksChanged += () => _ = _ui(() => { RefreshPacks(); Refresh(); });
        Core.PackProgress += (stage, pct, detail) => _ = _ui(() => OnPackProgress(stage, pct, detail));
        // World backups: after hosting stops, and before a friend's world replaces ours.
        string? hostedSlug = null;
        Core.Server.StateChanged += () =>
        {
            if (Core.Server.Running) hostedSlug = Core.Server.CurrentSlug ?? hostedSlug;
            else if (hostedSlug is { } s) { hostedSlug = null; _ = BackupWorldAsync(s, "after hosting"); }
        };
        Core.WorldSync.Received += slug => _ = BackupWorldAsync(slug, "before friends world", "world.previous");

        MyName = Core.Settings.MinecraftName ?? "";
        RefreshPacks();
        _ = LoadPopular();
        RefreshLaunchers();
        _ = LoadSkinAsync();
        _ = UpdateLoopAsync();
        _ = HostingLoopAsync();
        await Core.StartAsync();
        Refresh();
    }

    // ------------------------------------------------------------------ refresh

    internal void Refresh()
    {
        var ts = Core.Tailscale;
        var lh = Core.Handoff.LocalHost;
        var rh = Core.Handoff.RemoteHost;
        ServerRunning = Core.Server.Running;
        ServerPill = !Core.Server.Running ? "Not running" : Core.Server.Ready ? "Ready" : "Starting…";

        TailscaleInstalled = ts.Installed;
        TailscaleOnline = ts.LoggedIn;
        TailscaleAccount = !ts.Installed ? "Not installed" : !ts.LoggedIn ? "Not signed in"
            : ts.Account is { } acc ? $"Signed in as {acc}" : "Signed in";
        MyIp = ts.Ip ?? "";
        IsNetworkOwner = global::MCserver.Core.Tailscale.LooksLikeOwner(ts);
        if (IsNetworkOwner && ts.LoggedIn) _ = CheckPendingAsync();
        NetworkLine = !ts.LoggedIn || ts.Tailnet is null ? ""
            : IsNetworkOwner ? $"On your network ({ts.Tailnet})"
            : $"On {ts.Tailnet}'s network";
        if (!ManualFriends.SequenceEqual(Core.Settings.ManualFriends))
        {
            ManualFriends.Clear();
            foreach (var f in Core.Settings.ManualFriends) ManualFriends.Add(f);
        }
        var fc = Core.Friends.Count;
        FriendsSummary = fc == 0 ? "Nobody else is on your network yet."
            : $"{fc} {(fc == 1 ? "device" : "devices")} on your network, {Core.Friends.Count(f => f.HasApp)} with MCserver open.";

        TailscaleLine = !ts.Installed ? "Tailscale isn't installed"
            : !ts.LoggedIn ? (ts.BackendState == "Stopped" ? "Tailscale is installed but not connected" : "Tailscale is installed but not signed in")
                + (ts.Problem is { } why ? $" · Tailscale says: {why}" : "")
            : $"{ts.Hostname} · {ts.Ip}";

        var tsRows = TailscaleRowsFor(Core.TailscaleFacts ?? new TsFacts(ts.Installed, null, ts.LoggedIn, ts));
        SyncTailscaleRows(tsRows);
        var tsMissing = tsRows.FirstOrDefault(r => !r.Ok && r.Fix != TsFix.None);
        var tsStep = global::MCserver.Core.Tailscale.NextStep(ts, ts.Installed || (Core.TailscaleFacts?.OnDisk ?? false));
        TailscaleButton = tsMissing?.Fix switch
        {
            TsFix.Install => "Get Tailscale", TsFix.StartService => "Start Tailscale", TsFix.StartApp => "Open Tailscale",
            TsFix.Connect => "Connect Tailscale", TsFix.Retry => "Check again", TsFix.SignIn => "Sign in to Tailscale",
            _ => "Sign in to Tailscale",
        };
        if (!ts.Installed || !ts.LoggedIn)
        {
            Hero = HeroState.NeedTailscale;
            HeroTitle = tsStep switch { TailscaleStep.Install => "Start by getting Tailscale", TailscaleStep.Connect => "Connect Tailscale", _ => "Sign in to Tailscale" };
            // Say exactly what's missing (from the Tailscale check), not just "get Tailscale".
            HeroSub = tsMissing is { } miss && tsStep != TailscaleStep.Install
                ? miss.Text + "."
                : "Tailscale puts you and your friends on one private network, so the server address never changes. It's free.";
            ShowAddress = false;
        }
        else if (lh is not null)
        {
            Hero = HeroState.Hosting;
            HeroTitle = $"You're hosting {Core.HostPackTitle ?? lh.PackSlug}";
            HeroSub = Core.Server.Ready ? "The server is ready. Friends join with the address below."
                : "The server is starting up. This can take a few minutes for big packs.";
            Address = $"{ts.Ip ?? "localhost"}:25565";
            ShowAddress = true;
        }
        else if (rh is not null)
        {
            Hero = HeroState.FriendHosting;
            var host = Core.Friends.FirstOrDefault(f => f.Ip == rh.Ip);
            HeroTitle = $"{host?.McName ?? host?.Name ?? rh.Name} is hosting {Core.HostPackTitle ?? rh.PackSlug}";
            HeroSub = "In Minecraft go to Multiplayer → Direct Connection and paste the address.";
            Address = $"{rh.Ip}:25565";
            ShowAddress = true;
        }
        else
        {
            Hero = HeroState.Idle;
            HeroTitle = "Nobody is hosting yet";
            HeroSub = Packs.Any(p => p.Ready) ? "Pick a pack and start hosting. Friends can take over any time." : "Install a modpack first. Every friend needs the same pack.";
            ShowAddress = false;
        }
        CanPlay = Hero == HeroState.FriendHosting || (Hero != HeroState.NeedTailscale && Packs.Any(p => p.Ready));
        SomeoneHosting = lh is not null || rh is not null;
        HostLine = lh is not null ? $"You're the host · {Core.HostPackTitle ?? lh.PackSlug}"
            : rh is not null ? $"{(Core.Friends.FirstOrDefault(f => f.Ip == rh.Ip) is { } hf ? hf.McName ?? hf.Name : rh.Name)} is the host · {Core.HostPackTitle ?? rh.PackSlug}"
            : "Nobody is hosting";
        PlayLabel = Hero is HeroState.Hosting or HeroState.FriendHosting ? "Play and join" : "Play";
        PlayersLine = Core.HostPlayers.Count > 0 ? "On the server: " + string.Join(", ", Core.HostPlayers) : "";
        HasMap = Core.CurrentMap() is { } map && (bool?)map["ready"] == true;

        // me
        if (lh is not null) { MyStatus = $"Hosting {Core.HostPackTitle}"; MyStatusBrush = Palette.Hosting; }
        else if (Core.GameTitle is { } g) { MyStatus = MinecraftClient.DescribeGame(g); MyStatusBrush = Palette.InGame; }
        else if (ts.LoggedIn) { MyStatus = "Online"; MyStatusBrush = Palette.Online; }
        else { MyStatus = "Not connected"; MyStatusBrush = Palette.Offline; }

        // packs
        foreach (var p in Packs)
        {
            p.IsRunning = Core.Server.CurrentSlug == p.Pack.Slug;
            p.CanHost = p.Ready && lh is null && rh is null && !Core.Server.Running && ts.LoggedIn;
        }

        SyncFriends();
        SyncOffers();
        SyncPackPeople();
        WatchFriends();
    }

    /// <summary>
    /// The heads on each pack card: who has the pack (from friends' presence), and who is on it
    /// right now (the host and the players on the server being hosted with it).
    /// </summary>
    void SyncPackPeople()
    {
        foreach (var p in Packs) { p.SetPeople(PackPeople(p.Pack.Slug)); p.SetShare(Core.ShareOf(p.Pack.Slug)); }
    }

    // ------------------------------------------------------------------ sharing a pack with chosen friends

    public ObservableCollection<ShareFriendVm> ShareFriends { get; } = new();
    PackVm? _sharePack;
    [ObservableProperty] string _shareTitle = "";
    [ObservableProperty] bool _shareEveryone = true;
    [ObservableProperty] bool _shareNoFriends;
    public bool ShareChosen { get => !ShareEveryone; set => ShareEveryone = !value; }
    partial void OnShareEveryoneChanged(bool value) => OnPropertyChanged(nameof(ShareChosen));
    public event Action? ShowShareDialog;
    public event Action? CloseShareDialog;

    [RelayCommand]
    void OpenShare(PackVm? pack)
    {
        if (pack is null) return;
        _sharePack = pack;
        var share = Core.ShareOf(pack.Pack.Slug);
        ShareTitle = $"Share {pack.Title}";
        ShareEveryone = share.Everyone;
        ShareFriends.Clear();
        foreach (var f in Core.Friends.Where(f => f.Ip is not null && !f.Name.Equals(Core.Tailscale.Hostname, StringComparison.OrdinalIgnoreCase)))
            ShareFriends.Add(new ShareFriendVm
            {
                Name = f.McName ?? f.Name, Sub = f.McName is not null ? $"{f.Name} · {f.Ip}" : f.Ip!, Ip = f.Ip!,
                HeadUrl = MinecraftClient.HeadUrl(f.McName),
                Selected = !share.Everyone && PackSharing.Allows(new PackShare { Everyone = false, With = share.With }, f.Ip),
            });
        // Friends it's shared with who aren't around right now stay on the list.
        foreach (var t in share.With.Where(t => !ShareFriends.Any(x => x.Ip == t.Ip)))
            ShareFriends.Add(new ShareFriendVm { Name = t.Name, Sub = $"{t.Ip} · not on your network now", Ip = t.Ip, HeadUrl = MinecraftClient.HeadUrl(null), Selected = true });
        ShareNoFriends = ShareFriends.Count == 0;
        ShowShareDialog?.Invoke();
    }

    [RelayCommand]
    void SaveShare()
    {
        if (_sharePack is not { } pack) return;
        var chosen = ShareFriends.Where(f => f.Selected).Select(f => new ShareTarget { Name = f.Name, Ip = f.Ip }).ToList();
        Core.SetShare(pack.Pack.Slug, ShareEveryone, chosen);
        CloseShareDialog?.Invoke();
        Toast?.Invoke("Sharing saved", ShareEveryone ? $"Everyone on your network can see and get {pack.Title}."
            : chosen.Count == 0 ? $"{pack.Title} is just yours now. Friends don't see it."
            : $"Only {string.Join(", ", chosen.Select(c => c.Name))} can see and get {pack.Title}.", "good");
        Refresh();
    }

    // ------------------------------------------------------------------ friend notifications

    readonly FriendWatch _watch = new();
    /// <summary>A friend started playing, started hosting, or joined my server (Settings can turn these off).</summary>
    public event Action<FriendEvent>? FriendNotify;

    void WatchFriends()
    {
        if (!Core.Polled) return;
        var lh = Core.Handoff.LocalHost;
        var mine = Core.MyPlaying is not null ? Core.HostPlayers : Array.Empty<string>();
        var title = lh is not null ? Core.HostPackTitle : Core.MyPlaying is not null ? Core.HostPackTitle : null;
        var events = _watch.Update(Core.Friends, MyName, Core.Tailscale.Ip, mine, title, lh is not null,
            slug => Packs.FirstOrDefault(p => p.Pack.Slug == slug)?.Title ?? slug, DateTimeOffset.UtcNow);
        if (!Core.Settings.NotifyFriends) return;
        foreach (var e in events) FriendNotify?.Invoke(e);
    }

    /// <summary>Clicking a notification: pick that pack so Play is one click away.</summary>
    public void FocusPack(string? slug)
    {
        if (slug is not null && Packs.FirstOrDefault(p => p.Pack.Slug == slug && p.Ready) is { } p) SelectedPack = p;
    }

    internal List<PackPersonVm> PackPeople(string slug)
    {
        var hostSlug = Core.Handoff.LocalHost?.PackSlug ?? Core.Handoff.RemoteHost?.PackSlug;
        var onIt = hostSlug == slug ? Core.HostPlayers.ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<PackPersonVm>();
        var me = MyName.Length > 0 ? MyName : "You";
        var meLive = (Core.Handoff.LocalHost?.PackSlug == slug) || (MyName.Length > 0 && onIt.Contains(MyName));
        list.Add(new PackPersonVm(me, MinecraftClient.HeadUrl(MyName.Length > 0 ? MyName : null), meLive,
            $"{me} (you)" + (Core.Handoff.LocalHost?.PackSlug == slug ? " · hosting it" : meLive ? " · playing it now" : ""), true, MyName.Length > 0 ? MyName : null));
        foreach (var f in Core.Friends)
        {
            if (f.Ip is null || !f.Online) continue;
            var pres = Core.PresenceOf(f.Ip);
            var has = pres?["packs"] is System.Text.Json.Nodes.JsonArray arr && arr.Any(n => (string?)n?["slug"] == slug);
            var hostingIt = (Core.Handoff.RemoteHost?.Ip == f.Ip && hostSlug == slug) || (f.Kind == ActivityKind.Hosting && f.PlayingSlug == slug);
            // On the server we see, or (0.9.6+) their own word for what they're playing.
            var playing = !hostingIt && ((f.McName is not null && onIt.Contains(f.McName)) || f.PlayingSlug == slug);
            if (!has && !hostingIt && !playing) continue;
            var name = f.McName ?? f.Name;
            list.Add(new PackPersonVm(name, MinecraftClient.HeadUrl(f.McName), hostingIt || playing,
                name + (hostingIt ? " · hosting it" : playing ? " · playing it now" : " · has it"), false, f.McName));
        }
        return list.OrderByDescending(p => p.Live).ThenByDescending(p => p.IsMe).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    void SyncOffers()
    {
        var offers = Core.PackOffers;
        var key = (PackOffer o) => o.Slug + "|" + o.FromIp + "|" + o.Revision.ToUnixTimeMilliseconds();
        for (int i = Offers.Count - 1; i >= 0; i--)
            if (!offers.Any(o => key(o) == key(Offers[i].Offer))) Offers.RemoveAt(i);
        foreach (var o in offers)
            if (!Offers.Any(x => key(x.Offer) == key(o))) Offers.Add(new OfferVm { Offer = o, Busy = Core.IsFetching(o.Slug) });
        HasOffers = Offers.Count > 0;
    }

    [RelayCommand]
    async Task GetOffer(OfferVm offer)
    {
        offer.Busy = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Getting {offer.Title} from {offer.Offer.FromName}…";
        try
        {
            if (offer.Offer.IsUpdate && MCserver.Core.Packs.ListInstalled().FirstOrDefault(p => p.Slug == offer.Offer.Slug) is { } have)
                await SnapshotAsync(have, $"before {offer.Offer.FromName}s update");
            var (ok, reason) = await Core.GetPackAsync(offer.Offer);
            if (ok) Toast?.Invoke(offer.Offer.IsUpdate ? "Pack updated" : "Pack added", $"{offer.Title}, the same copy {offer.Offer.FromName} has.", "good");
            else Toast?.Invoke("Couldn't get the pack", reason ?? "", "bad");
        }
        finally { offer.Busy = false; ShowProgress = false; RefreshPacks(); Refresh(); }
    }

    [RelayCommand]
    async Task UpdatePack(PackVm pack)
    {
        var meta = pack.Pack.Meta;
        if (meta?.ModrinthProject is null) return;
        if (Core.Server.CurrentSlug == pack.Pack.Slug) { Toast?.Invoke("Stop the server first", "You can't update a pack while it's running.", "bad"); return; }
        pack.Updating = true;
        try
        {
            var latest = await MCserver.Core.Packs.LatestModrinthVersionAsync(meta);
            if (latest is null || latest.Value.id == meta.ModrinthVersionId)
            {
                Toast?.Invoke("Already up to date", $"{pack.Title} {pack.Version}", "info");
                return;
            }
            await SnapshotAsync(pack.Pack, "before update");
            await RunInstall(pack.Title, p => MCserver.Core.Packs.InstallPackAsync(meta.ModrinthProject, p));
            Toast?.Invoke("Friends will get it too", "Their MCserver picks up the new version automatically the next time it's open.", "info");
        }
        catch (Exception e) { Toast?.Invoke("Update failed", e.Message, "bad"); }
        finally { pack.Updating = false; }
    }

    void OnPackProgress(string stage, int? pct, string? detail)
    {
        switch (stage)
        {
            case "connect": case "prepare":
                ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Asking {detail} for the pack… (they pack it up first)"; break;
            case "download":
                ShowProgress = true; ProgressIndeterminate = false; ProgressValue = pct ?? 0; ProgressText = $"Downloading the pack · {detail}"; break;
            case "install":
                ProgressIndeterminate = true; ProgressText = "Installing the pack…"; break;
            case "done":
                ShowProgress = false; break;
        }
    }

    void SyncFriends()
    {
        var hosting = Core.Handoff.LocalHost is not null;
        var list = Core.Friends;
        // Update in place to keep the list from flickering.
        for (int i = Friends.Count - 1; i >= 0; i--)
            if (!list.Any(f => (f.Ip ?? f.Name) == Friends[i].Key)) Friends.RemoveAt(i);
        for (int i = 0; i < list.Count; i++)
        {
            var f = list[i];
            var key = f.Ip ?? f.Name;
            var vm = Friends.FirstOrDefault(x => x.Key == key);
            if (vm is null) { vm = new FriendVm { Info = f }; Friends.Insert(Math.Min(i, Friends.Count), vm); }
            else
            {
                vm.Info = f;
                var at = Friends.IndexOf(vm);
                if (at != i && i < Friends.Count) Friends.Move(at, i);
            }
            vm.DisplayName = f.McName ?? f.Name;
            vm.SubName = f.McName is not null ? f.Name : (f.Os ?? "");
            vm.Activity = f.Activity;
            vm.AvatarUrl = MinecraftClient.HeadUrl(f.McName);
            vm.IsHost = f.IsHost;
            vm.IsOffline = !f.Online;
            vm.CanHandOff = hosting && f.Online && f.HasApp && f.Kind != ActivityKind.Hosting;
            vm.StatusBrush = Palette.For(f.Kind);
            vm.ActivityBrush = f.Kind is ActivityKind.Hosting or ActivityKind.Playing or ActivityKind.InGame ? Palette.For(f.Kind) : Palette.Muted;
        }
        RefreshNameBadges();
        var online = list.Count(f => f.Online);
        OnlineCount = list.Count == 0 ? "" : $"{online} online";
        NoFriends = list.Count == 0;
    }

    internal void RefreshPacks()
    {
        var keep = SelectedPack?.Pack.Slug ?? Core.Settings.LastPack;
        Packs.Clear();
        foreach (var p in MCserver.Core.Packs.OrderForPage(MCserver.Core.Packs.ListInstalled())) Packs.Add(new PackVm(p));
        SelectedPack = Packs.FirstOrDefault(p => p.Pack.Slug == keep && p.Ready) ?? Packs.FirstOrDefault(p => p.Ready);
        HasPacks = Packs.Count > 0;
        ShowPopular();
        LauncherPack = Packs.FirstOrDefault(p => p.Pack.Slug == LauncherPack?.Pack.Slug && p.Ready) ?? SelectedPack;
        ModsPack = Packs.FirstOrDefault(p => p.Pack.Slug == _modsSlug && p.Ready) ?? Packs.FirstOrDefault(p => p.Ready);
    }

    // ------------------------------------------------------------------ app updates from friends

    AppUpdate.Offer? _updateOffer;
    public AppUpdate.Offer? UpdateOffer => _updateOffer;
    static bool OwnExeMissing => AppUpdate.OwnExe is null;
    /// <summary>Set while FM (Praeco) drives an action: FM asked the person already, so skip our own confirm boxes.</summary>
    internal bool FromFm;
    [ObservableProperty] bool _updateReady;
    [ObservableProperty] string _updateText = "";
    public event Action? QuitForUpdate;

    public Task CheckUpdateNowAsync() => CheckPeerUpdateAsync(forceOnline: true);
    AppUpdate.OnlineOffer? _onlineOffer;
    public AppUpdate.OnlineOffer? OnlineOffer => _onlineOffer;
    DateTimeOffset _lastOnlineCheck = DateTimeOffset.MinValue;

    async Task CheckPeerUpdateAsync(bool forceOnline = false)
    {
        var peers = Core.Friends.Where(f => f.Online && f.HasApp && f.Ip is not null).Select(f => (f.Ip!, f.McName ?? f.Name)).ToList();
        var offer = peers.Count == 0 ? null : await AppUpdate.FindNewerAsync(peers);
        // Also the published copy (the one FM installs); GitHub allows few checks, so every 30 minutes.
        if (forceOnline || DateTimeOffset.UtcNow - _lastOnlineCheck > TimeSpan.FromMinutes(30))
        {
            _lastOnlineCheck = DateTimeOffset.UtcNow;
            try { _onlineOffer = await AppUpdate.FindOnlineAsync(); } catch { }
        }
        await _ui(() =>
        {
            _updateOffer = offer;
            UpdateReady = offer is not null || _onlineOffer is not null;
            UpdateText = offer is not null ? $"Update from {offer.From}" : _onlineOffer is { } o ? $"Update to {o.Version}" : "";
        });
    }

    async Task UpdateLoopAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        while (true)
        {
            try { await CheckPeerUpdateAsync(); } catch { }
            await Task.Delay(TimeSpan.FromMinutes(2));
        }
    }

    [RelayCommand]
    async Task ApplyUpdate()
    {
        var offer = _updateOffer;
        if (offer is null && _onlineOffer is null) return;
        if (Core.Server.Running)
        {
            Toast?.Invoke("Stop hosting first", "The app restarts to update, which would stop the server.", "bad");
            return;
        }
        if (offer is null && _onlineOffer is { } online)
        {
            ShowProgress = true; ProgressIndeterminate = false; ProgressText = $"Downloading MCserver {online.Version}…";
            try
            {
                await AppUpdate.InstallOnlineAsync(online, pct => _ui(() => { ProgressValue = pct; ProgressText = $"Downloading MCserver {online.Version} · {pct}%"; }), FmApi.FmMode);
                QuitForUpdate?.Invoke();
            }
            catch (Exception e) { Toast?.Invoke("Update failed", e.Message, "bad"); ShowProgress = false; }
            return;
        }
        if (offer is null) return;
        ShowProgress = true; ProgressIndeterminate = false; ProgressText = $"Getting the new MCserver from {offer.From}…";
        try
        {
            await AppUpdate.InstallFromAsync(offer, pct => _ui(() => { ProgressValue = pct; ProgressText = $"Getting the new MCserver from {offer.From} · {pct}%"; }), FmApi.FmMode);
            QuitForUpdate?.Invoke();
        }
        catch (Exception e) { Toast?.Invoke("Update failed", e.Message, "bad"); ShowProgress = false; }
    }

    // ------------------------------------------------------------------ pack version

    public ObservableCollection<string> LoaderVersions { get; } = new();
    PackVm? _versionPack;
    [ObservableProperty] string _versionTitle = "";
    [ObservableProperty] string _versionMc = "";
    [ObservableProperty] string _versionLoaderLabel = "";
    [ObservableProperty] string? _selectedLoaderVersion;
    [ObservableProperty] bool _loadingVersions;
    public event Action? ShowVersionDialog;

    [RelayCommand]
    async Task OpenVersion(PackVm pack)
    {
        var m = pack.Pack.Meta;
        if (m is null) return;
        _versionPack = pack;
        VersionTitle = $"{pack.Title} version";
        VersionMc = $"{m.McVersion}. " + (m.Loader == "neoforge" && m.McVersion == "1.21.1"
            ? "This stays at 1.21.1: Mono and Sinytra Connector only exist for 1.21.1. For another Minecraft version, make a new pack."
            : "A pack's mods are built for one Minecraft version, so it can't change here. For another version, make a new pack.");
        VersionLoaderLabel = $"{Launchers.LoaderName(m.Loader)} version (now {m.LoaderVersion})";
        LoaderVersions.Clear();
        SelectedLoaderVersion = null;
        ShowVersionDialog?.Invoke();
        LoadingVersions = true;
        try
        {
            foreach (var v in await MCserver.Core.Packs.LoaderVersionsAsync(m)) LoaderVersions.Add(v);
            if (m.LoaderVersion is { } cur && !LoaderVersions.Contains(cur)) LoaderVersions.Insert(0, cur);
            SelectedLoaderVersion = m.LoaderVersion;
        }
        catch (Exception e) { Toast?.Invoke("Couldn't list versions", e.Message, "bad"); }
        finally { LoadingVersions = false; }
    }

    [RelayCommand]
    async Task ApplyLoaderVersion()
    {
        var pack = _versionPack?.Pack;
        var v = SelectedLoaderVersion;
        if (pack?.Meta is null || v is null || v == pack.Meta.LoaderVersion) return;
        await ChangeLoaderAsync(pack, v);
    }

    public async Task ChangeLoaderAsync(InstalledPack pack, string v)
    {
        if (pack.Meta is null) return;
        if (Core.Server.CurrentSlug == pack.Slug) { Toast?.Invoke("Stop the server first", "You can't change a pack's version while you're hosting it.", "bad"); return; }
        await SnapshotAsync(pack, $"before {Launchers.LoaderName(pack.Meta.Loader)} {v}");
        await RunInstall($"{Launchers.LoaderName(pack.Meta.Loader)} {v}", p => MCserver.Core.Packs.ChangeLoaderVersionAsync(pack, v, p));
    }

    // ------------------------------------------------------------------ new pack

    public record LoaderChoice(string Id, string Name);
    public ObservableCollection<string> NewPackMcVersions { get; } = new();
    public List<LoaderChoice> NewPackLoaders { get; } = PackCreator.Loaders.Select(l => new LoaderChoice(l.Id, l.Name)).ToList();
    public ObservableCollection<string> NewPackLoaderVersions { get; } = new();
    public string NewPackStarterText { get; } = $"Start with {string.Join(", ", PackCreator.Starter.Take(PackCreator.Starter.Length - 1).Select(s => s.Title))} and {PackCreator.Starter[^1].Title}";
    [ObservableProperty] string _newPackName = "";
    [ObservableProperty] string? _newPackMc;
    [ObservableProperty] LoaderChoice? _newPackLoader;
    [ObservableProperty] string? _newPackLoaderVersion;
    [ObservableProperty] bool _newPackStarter = true;
    [ObservableProperty] bool _newPackStarterVisible;
    [ObservableProperty] bool _newPackLoadingVersions;
    [ObservableProperty] bool _newPackCreating;
    [ObservableProperty] string _newPackIconLabel = "None: the pack gets its first letter";
    [ObservableProperty] ImageSource? _newPackIconPreview;
    [ObservableProperty] bool _newPackHasIcon;
    byte[]? _newPackIcon;
    int _newPackVersionsSeq;
    public event Action? ShowNewPackDialog;
    public event Action? CloseNewPackDialog;

    [RelayCommand]
    async Task OpenNewPack()
    {
        NewPackName = "";
        ClearNewPackIcon();
        NewPackStarter = true;
        ShowNewPackDialog?.Invoke();
        if (NewPackMcVersions.Count <= 1)
        {
            var mcs = await PackCreator.McVersionsAsync();
            NewPackMcVersions.Clear();
            foreach (var v in mcs) NewPackMcVersions.Add(v);
        }
        var changed = NewPackLoader != NewPackLoaders[0] || NewPackMc != PackCreator.DefaultMc;
        NewPackLoader = NewPackLoaders[0];
        NewPackMc = PackCreator.DefaultMc;
        if (!changed) await LoadNewPackVersionsAsync();
    }

    partial void OnNewPackMcChanged(string? value) => _ = LoadNewPackVersionsAsync();
    partial void OnNewPackLoaderChanged(LoaderChoice? value) => _ = LoadNewPackVersionsAsync();

    async Task LoadNewPackVersionsAsync()
    {
        var mc = NewPackMc; var loader = NewPackLoader?.Id;
        NewPackStarterVisible = PackCreator.StarterFits(mc, loader);
        if (mc is null || loader is null) return;
        var seq = ++_newPackVersionsSeq;
        NewPackLoadingVersions = true;
        NewPackLoaderVersions.Clear();
        NewPackLoaderVersion = null;
        try
        {
            var list = await PackCreator.LoaderVersionsAsync(mc, loader);
            if (seq != _newPackVersionsSeq) return;
            foreach (var v in list) NewPackLoaderVersions.Add(v);
            NewPackLoaderVersion = PackCreator.DefaultLoaderVersion(mc, loader, list);
        }
        finally { if (seq == _newPackVersionsSeq) NewPackLoadingVersions = false; }
    }

    [RelayCommand]
    void ChooseNewPackIcon()
    {
        var dlg = new OpenFileDialog { Title = "Pick an image for the pack", Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg" };
        if (FmApi.ShowInFront(dlg) != true) return;
        try
        {
            var raw = File.ReadAllBytes(dlg.FileName);
            var png = PackCreator.MakeIcon(raw);
            _newPackIcon = raw;
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            bmp.Freeze();
            NewPackIconPreview = bmp;
            NewPackHasIcon = true;
            NewPackIconLabel = Path.GetFileName(dlg.FileName);
        }
        catch (Exception e) { Toast?.Invoke("Can't use that image", e.Message, "bad"); }
    }

    [RelayCommand]
    void ClearNewPackIcon()
    {
        _newPackIcon = null;
        NewPackIconPreview = null;
        NewPackHasIcon = false;
        NewPackIconLabel = "None: the pack gets its first letter";
    }

    [RelayCommand]
    async Task CreateNewPack()
    {
        if (NewPackCreating) return;
        NewPackCreating = true;
        try
        {
            var (plan, error) = await PackCreator.CheckAsync(new NewPackRequest(NewPackName, NewPackMc, NewPackLoader?.Id, NewPackLoaderVersion,
                NewPackStarter && NewPackStarterVisible, _newPackIcon));
            if (plan is null) { Toast?.Invoke("Can't make that pack", error ?? "", "bad"); return; }
            try { PackCreator.Reserve(plan); }
            catch (Exception e) { Toast?.Invoke("Can't make that pack", e.Message, "bad"); return; }
            CloseNewPackDialog?.Invoke();
            await CreatePackAsync(plan);
        }
        finally { NewPackCreating = false; }
    }

    /// <summary>Make the pack (the window's Create, or FM's /v2/packs/create), then open it on the Mods tab.</summary>
    public async Task CreatePackAsync(NewPackPlan plan)
    {
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Making {plan.Title}…";
        try
        {
            var who = MyName.Length > 0 ? MyName : null;
            await Task.Run(() => PackCreator.CreateAsync(plan, p => _ui(() => OnInstallProgress(p.Stage == "done" ? p with { Stage = "made" } : p)), who));
            Toast?.Invoke("Pack made", $"{plan.Title} ({PackCreator.LoaderName(plan.Loader)} {plan.LoaderVersion}, Minecraft {plan.McVersion}). Add mods here; your friends get them too.", "good");
        }
        catch (Exception e) { Toast?.Invoke("Couldn't make the pack", e.Message, "bad"); }
        finally
        {
            ShowProgress = false;
            RefreshPacks(); Refresh();
            if (Packs.FirstOrDefault(p => p.Pack.Slug == plan.Slug && p.Ready) is { } made)
            {
                SelectedPack = made;
                ModsPack = made;
                ShowModsTab?.Invoke();
            }
        }
    }

    // ------------------------------------------------------------------ mods

    // Browsing: source (Modrinth or CurseForge), category chip and sort.
    public static readonly ModCategory AllCategory = new("", "All");
    public ObservableCollection<ModCategory> ModCategories { get; } = new() { AllCategory };
    public IReadOnlyList<ModSortOption> ModSorts { get; } = ModBrowser.Sorts.Select(s => new ModSortOption(s.Id, s.Name)).ToList();
    public IReadOnlyList<ModSourceOption> ModSources { get; } = new[] { new ModSourceOption("modrinth", "Modrinth"), new ModSourceOption("curseforge", "CurseForge") };
    [ObservableProperty] ModCategory? _modCategory = AllCategory;
    [ObservableProperty] ModSortOption? _modSort;
    [ObservableProperty] ModSourceOption? _modSourceOption;
    [ObservableProperty] string _modsSourceNote = "";
    [ObservableProperty] string _modsResultsTitle = "On Modrinth";
    List<ModCategory> _modrinthCategories = ModBrowser.DefaultCategories.ToList();
    Dictionary<string, int>? _cfCategories;
    bool _sortTouched, _quietBrowse;
    int _modsPage, _modsSearchSeq;
    string ModSourceId => ModSourceOption?.Id ?? "modrinth";

    /// <summary>Chips shown before "More": All and the first seven categories.</summary>
    public const int ChipsBeforeMore = 8;
    public static readonly ModCategory MoreChip = new("__more", "More…"), LessChip = new("__less", "Less");
    List<ModCategory> _chips = new();
    bool _chipsOpen;
    ModCategory? _lastCategory = AllCategory;

    partial void OnModCategoryChanged(ModCategory? value)
    {
        if (_quietBrowse) return;
        if (value == MoreChip || value == LessChip)
        {
            // Expand or fold the chips in place; the picked category stays picked.
            // After the list box finishes its own selection change.
            _chipsOpen = value == MoreChip;
            var keep = _lastCategory?.Id ?? "";
            _ = _ui(() => ShowChips(keep));
            return;
        }
        _lastCategory = value;
        _ = SearchMods();
    }

    /// <summary>New chips for the source, folded again (unless the picked one is past the first eight).</summary>
    internal void SetChips(List<ModCategory> chips, string keep)
    {
        _chips = chips;
        _chipsOpen = false;
        ShowChips(keep);
    }

    /// <summary>Fill the chip row: All plus the first seven, then More… (or every chip and Less once opened).
    /// A picked chip past the first eight keeps the row open.</summary>
    void ShowChips(string keep)
    {
        var all = new List<ModCategory> { AllCategory };
        all.AddRange(_chips);
        var keepIndex = all.FindIndex(c => c.Id == keep);
        if (keepIndex >= ChipsBeforeMore) _chipsOpen = true;
        _quietBrowse = true;
        ModCategories.Clear();
        var shown = all.Count <= ChipsBeforeMore + 1 ? all : _chipsOpen ? all : all.Take(ChipsBeforeMore).ToList();
        foreach (var c in shown) ModCategories.Add(c);
        if (shown.Count < all.Count) ModCategories.Add(MoreChip);
        else if (all.Count > ChipsBeforeMore + 1) ModCategories.Add(LessChip);
        ModCategory = ModCategories.FirstOrDefault(c => c.Id == keep) ?? AllCategory;
        _lastCategory = ModCategory;
        _quietBrowse = false;
    }
    partial void OnModSortChanged(ModSortOption? value) { if (_quietBrowse) return; _sortTouched = true; _ = SearchMods(); }
    partial void OnModSourceOptionChanged(ModSourceOption? value)
    {
        if (_quietBrowse) return;
        ModsResultsTitle = ModSourceId == "curseforge" ? "On CurseForge" : "On Modrinth";
        _ = RefreshBrowseAsync();
    }
    partial void OnModSearchTextChanged(string value)
    {
        // 0.9.17: results come up as you type (after a short pause), no Search press needed.
        _ = SearchAsYouTypeAsync(value);
        if (_sortTouched) return;
        // Typed text sorts by best match; back to popular when the box is cleared.
        var want = string.IsNullOrWhiteSpace(value) ? "downloads" : "relevance";
        if (ModSort?.Id == want) return;
        _quietBrowse = true;
        ModSort = ModSorts.First(s => s.Id == want);
        _quietBrowse = false;
    }

    /// <summary>The chips for the chosen source (CurseForge shows only the ones it has), then search again.</summary>
    async Task RefreshBrowseAsync()
    {
        ModsSourceNote = "";
        var chips = _modrinthCategories;
        try { _modrinthCategories = chips = await ModBrowser.CategoriesAsync(); } catch { }
        if (ModSourceId == "curseforge")
        {
            try { _cfCategories ??= await CurseForge.CategoriesAsync(); }
            catch (CurseForgeUnavailableException e) { ModsSourceNote = e.Message; }
            catch (Exception e) { ModsSourceNote = "Couldn't reach CurseForge: " + e.Message; }
            chips = _cfCategories is { } map ? chips.Where(c => map.ContainsKey(c.Id)).ToList() : new();
        }
        SetChips(chips, _lastCategory?.Id ?? "");
        await SearchMods();
    }

    async Task LoadModsAsync()
    {
        var pack = ModsPack?.Pack;
        _modsSlug = pack?.Slug;
        _allMods.Clear(); PackMods.Clear(); ModHits.Clear(); HasModHits = false; CanLoadMoreMods = false;
        if (pack?.Meta is null) { ModsHeader = ""; ModsLoaderNote = ""; return; }
        if (ModSort is null || ModSourceOption is null)
        {
            _quietBrowse = true;
            ModSort ??= ModSorts[0];
            ModSourceOption ??= ModSources[0];
            _quietBrowse = false;
        }
        var loaders = ModBrowser.LoadersFor(pack);
        ModsLoaderNote = $"Showing mods for {string.Join(" and ", loaders.Select(Launchers.LoaderName))} on Minecraft {pack.Meta.McVersion}."
            + (loaders.Count > 1 && pack.Meta.Loader == "neoforge" ? " Fabric mods run through Sinytra Connector, so a few may not work." : "");
        ModsLoading = true;
        try
        {
            var mods = await Task.Run(() => ModBrowser.ListMods(pack));
            _allMods = mods.Select(m => new ModItemVm { Entry = m }).ToList();
            ModsLastChange = ModBrowser.ReadChanges(pack.Dir).LastChange is { } lc ? $"Last change: {lc}. Anyone in the group can add or remove mods here; everyone gets it." : "Anyone in the group can add or remove mods here, and everyone gets the change.";
            ApplyModsFilter();
            try { await Task.Run(() => ModBrowser.DescribeAsync(pack, mods)); } catch { }
            if (_modsSlug != pack.Slug) return;
            _allMods = mods.OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).Select(m => new ModItemVm { Entry = m }).ToList();
            ApplyModsFilter();
            MaybeAutoCheckModUpdates(pack);
            await RefreshBrowseAsync();
        }
        finally { ModsLoading = false; }
    }

    void ApplyModsFilter()
    {
        PackMods.Clear();
        var f = ModsFilter.Trim();
        foreach (var m in _allMods.Where(m => f.Length == 0 || m.Title.Contains(f, StringComparison.OrdinalIgnoreCase) || m.Entry.FileName.Contains(f, StringComparison.OrdinalIgnoreCase)))
            PackMods.Add(m);
        var n = _allMods.Count;
        ModsHeader = f.Length > 0 && PackMods.Count != n
            ? $"In this pack · {PackMods.Count} of {n} {(n == 1 ? "mod" : "mods")}"
            : $"In this pack · {n} {(n == 1 ? "mod" : "mods")}";
    }

    int _typeSeq;
    async Task SearchAsYouTypeAsync(string value)
    {
        var seq = ++_typeSeq;
        await Task.Delay(350);
        if (seq != _typeSeq || ModSearchText != value || ModsPack?.Pack.Meta is null) return;
        var t = value.Trim();
        if (t.Length is > 0 and < 2) return;
        await SearchMods();
    }

    [RelayCommand]
    Task SearchMods() { ModHits.Clear(); HasModHits = false; CanLoadMoreMods = false; _modsPage = 0; return SearchModsCore(); }

    [RelayCommand]
    Task MoreMods() => SearchModsCore();

    async Task SearchModsCore()
    {
        var pack = ModsPack?.Pack;
        if (pack?.Meta is null) return;
        var seq = ++_modsSearchSeq;
        var (source, query, category, sort, offset) = (ModSourceId, ModSearchText.Trim(), _lastCategory?.Id, ModSort?.Id, _modsPage * 30);
        ModsSearching = true;
        try
        {
            List<ModHit> hits; bool more;
            if (source == "curseforge")
            {
                (hits, more) = await Task.Run(() => CurseForge.SearchAsync(pack, query, offset, category, sort));
                ModsSourceNote = "";
            }
            else
            {
                // 0.9.17: close spellings find the mod too (the first page only; more pages are Modrinth's own).
                hits = offset == 0 ? await Task.Run(() => FuzzySearch.SearchAsync(pack, query, category, sort))
                    : await Task.Run(() => ModBrowser.SearchAsync(pack, query, offset, category, sort));
                more = hits.Count >= 20;
            }
            if (seq != _modsSearchSeq) return;   // a newer search took over
            var names = ModBrowser.DefaultCategories.Concat(_modrinthCategories).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Name);
            var have = _allMods.Select(m => m.Entry.ProjectId).OfType<string>().ToHashSet();
            var haveCf = _allMods.Select(m => m.Entry.CurseForgeId).OfType<string>().ToHashSet();
            foreach (var h in hits)
            {
                if (ModHits.Any(x => x.Hit.ProjectId == h.ProjectId)) continue;
                var note = h.Blocked ? "Author blocks downloads from other apps"
                    : h.ServerSide == "unsupported" ? "Only on players' PCs"
                    : h.ClientSide == "unsupported" ? "Server only"
                    : "";
                if (!h.Loaders.Contains(pack.Meta.Loader!) && h.Loaders.Contains("fabric") && pack.Meta.Loader == "neoforge")
                    note = (note.Length > 0 ? note + " · " : "") + "Fabric mod, runs through Connector";
                ModHits.Add(new ModHitVm
                {
                    Hit = h, Note = note,
                    Tags = h.Categories.Where(names.ContainsKey).Take(3).Select(c => names[c]).ToList(),
                    Added = h.Source == "curseforge" ? haveCf.Contains(h.ProjectId) : have.Contains(h.ProjectId),
                });
            }
            _modsPage++;
            HasModHits = ModHits.Count > 0;
            CanLoadMoreMods = more;
        }
        catch (CurseForgeUnavailableException e) { if (seq == _modsSearchSeq) ModsSourceNote = e.Message; }
        catch (Exception e) { if (seq == _modsSearchSeq) Toast?.Invoke("Mod search failed", e.Message, "bad"); }
        finally { if (seq == _modsSearchSeq) ModsSearching = false; }
    }

    bool ModsLocked(InstalledPack pack)
    {
        if (Core.Server.CurrentSlug != pack.Slug) return false;
        Toast?.Invoke("Stop the server first", "You can't change a pack's mods while you're hosting it.", "bad");
        return true;
    }

    [RelayCommand]
    async Task AddMod(ModHitVm hit)
    {
        if (ModsPack?.Pack is { } pack) await AddModAsync(pack, hit.Hit.ProjectId, hit.Title, hit, hit.Hit.Source);
    }

    [RelayCommand]
    void ToggleModDetails(ModItemVm mod) => mod.DetailsOpen = !mod.DetailsOpen;

    [RelayCommand]
    void OpenModItemPage(ModItemVm mod)
    {
        if (mod.Entry.ProjectId is { Length: > 0 } id && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://modrinth.com/mod/{id}") { UseShellExecute = true }); } catch { }
    }

    [RelayCommand]
    void ShowModFile(ModItemVm mod)
    {
        if (File.Exists(mod.Entry.Path))
            try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{mod.Entry.Path}\""); } catch { }
    }

    [RelayCommand]
    void OpenModPage(ModHitVm hit)
    {
        if (hit.Hit.Url is { } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ 0.9.26: a mod's details window

    [ObservableProperty] ModDetailsVm? _openModDetails;
    public event Action? ShowModDetailsDialog;
    int _modDetailsSeq;

    /// <summary>Press a mod in the Modrinth / CurseForge list: open its photos, description and details.</summary>
    [RelayCommand]
    async Task ShowModDetails(ModHitVm hit)
    {
        var pack = ModsPack?.Pack;
        var details = ModDetailsVm.From(hit, hit.Tags);
        OpenModDetails = details;
        ShowModDetailsDialog?.Invoke();
        var seq = ++_modDetailsSeq;
        if (!Browse.IsProjectId(hit.Hit.ProjectId, hit.Hit.Source)) return;
        details.Loading = true;
        try
        {
            var reply = await Task.Run(() => Browse.ProjectAsync(hit.Hit.ProjectId, hit.Hit.Source, pack));
            if (seq == _modDetailsSeq) details.Fill(reply, pack, DateTimeOffset.Now);
        }
        catch (Exception e) { if (seq == _modDetailsSeq) details.Error = $"Couldn't load the rest from {details.SourceName}. {e.Message}"; }
        finally { details.Loading = false; }
    }

    [RelayCommand]
    void PickModPhoto(ModPhotoVm photo) { if (OpenModDetails is { } d && d.Photos.Contains(photo)) d.Photo = photo; }

    [RelayCommand]
    void NextModPhoto() => OpenModDetails?.Step(1);

    [RelayCommand]
    void PrevModPhoto() => OpenModDetails?.Step(-1);

    [RelayCommand]
    void OpenModLink(ModLink link)
    {
        if (ModDetails.Https(link.Url) is { } url)
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public async Task AddModAsync(InstalledPack pack, string projectId, string title, ModHitVm? hit = null, string source = "modrinth")
    {
        if (ModsLocked(pack)) return;
        await SnapshotAsync(pack, $"before adding {title}");
        if (hit is not null) hit.Busy = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Adding {title}…";
        try
        {
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] : ProgressText);
            var who = MyName.Length > 0 ? MyName : null;
            var added = source == "curseforge"
                ? await Task.Run(() => CurseForge.AddAsync(pack, projectId, progress, who))
                : await Task.Run(() => ModBrowser.AddAsync(pack, projectId, progress, who));
            if (hit is not null) hit.Added = true;
            Toast?.Invoke(added.Count > 1 ? $"Added {added.Count} mods" : "Mod added",
                (added.Count > 1 ? string.Join(", ", added) + " (needed). " : "") + "Your friends get it automatically, and your game gets it next time you play.", "good");
            await AfterModsChanged(pack.Slug);
        }
        catch (CurseForgeBlockedException e)
        {
            if (hit is not null && hit.Hit.ProjectId == projectId) hit.Blocked = true;
            Toast?.Invoke("Can't add that one here", e.Message, "bad");
        }
        catch (Exception e) { Toast?.Invoke("Couldn't add the mod", e.Message, "bad"); }
        finally { if (hit is not null) hit.Busy = false; ShowProgress = false; }
    }

    /// <summary>0.9.9: add a Modrinth shader pack to the pack (and Iris or Oculus first if it has no shader loader).
    /// Throws when it can't, so FM's job reports why.</summary>
    public async Task AddShaderAsync(InstalledPack pack, string projectId, string title)
    {
        if (ModsLocked(pack)) throw new InvalidOperationException("Stop the server first. You can't change a pack while you're hosting it.");
        await SnapshotAsync(pack, $"before adding {title}");
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Adding {title}…";
        try
        {
            Action<Progress> progress = p => _ui(() => ProgressText = p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] : ProgressText);
            var who = MyName.Length > 0 ? MyName : null;
            var (name, loaderAdded) = await Task.Run(() => Shaders.AddAsync(pack, projectId, progress, who));
            Toast?.Invoke("Shader pack added",
                (loaderAdded.Count > 0 ? $"{string.Join(", ", loaderAdded)} came too, to run it. " : "") + $"{name} is in {pack.Title}. Your friends get it automatically. Pick it in Options, Video Settings, Shader Packs.", "good");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't add the shader pack", e.Message, "bad"); throw; }
        finally { ShowProgress = false; }
    }

    public async Task RemoveShaderAsync(InstalledPack pack, string file)
    {
        if (ModsLocked(pack)) throw new InvalidOperationException("Stop the server first. You can't change a pack while you're hosting it.");
        await SnapshotAsync(pack, "before removing a shader pack");
        var title = await Task.Run(() => Shaders.Remove(pack, file, MyName.Length > 0 ? MyName : null));
        Toast?.Invoke("Shader pack removed", $"{title} is out of {pack.Title}.", "info");
        await AfterModsChanged(pack.Slug);
    }

    [RelayCommand]
    async Task RemoveMod(ModItemVm mod)
    {
        if (ModsPack?.Pack is { } pack) await RemoveModAsync(pack, mod.Entry, mod);
    }

    public async Task RemoveModAsync(InstalledPack pack, ModEntry entry, ModItemVm? mod = null)
    {
        if (ModsLocked(pack)) return;
        var title = entry.Title;
        if (!FromFm)
        {
        var r = System.Windows.MessageBox.Show($"Remove {title} from {pack.Title}? Your friends' copies lose it too.\n\nWorlds that use it may lose its blocks and items.",
            "Remove mod", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (r != System.Windows.MessageBoxResult.Yes) return;
        }
        await SnapshotAsync(pack, $"before removing {title}");
        if (mod is not null) mod.Busy = true;
        try
        {
            await Task.Run(() => ModBrowser.Remove(pack, entry, MyName.Length > 0 ? MyName : null));
            Toast?.Invoke("Mod removed", $"{title} is out of {pack.Title}.", "info");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't remove the mod", e.Message, "bad"); if (mod is not null) mod.Busy = false; }
    }

    async Task AfterModsChanged(string slug)
    {
        _modsSlug = null;          // force a reload of the list
        RefreshPacks();
        Refresh();
        _ = Core.ResyncLinkedAsync(slug).ContinueWith(_ => _ui(RefreshLaunchers));
        await Task.CompletedTask;
    }

    [RelayCommand]
    void OpenMods(PackVm pack)
    {
        ModsPack = Packs.FirstOrDefault(p => p.Pack.Slug == pack.Pack.Slug);
        ShowModsTab?.Invoke();
    }

    // 0.9.26: the small buttons on each pack in the Packs tab open the Mods tab on that pack, with the part asked for.

    [RelayCommand]
    async Task PackModUpdates(PackVm pack)
    {
        OpenMods(pack);
        if (ModsPack?.Pack is not { Meta: not null } p) return;
        await CheckModUpdatesCoreAsync(p, quiet: false);
        if (ModsPack?.Pack.Slug == p.Slug && HasModUpdates) ModUpdatesOpen = true;
    }

    [RelayCommand]
    void PackBringMods(PackVm pack)
    {
        OpenMods(pack);
        if (!TransferOpen) ToggleTransfer();
    }

    [RelayCommand]
    Task PackReadyToHost(PackVm pack)
    {
        OpenMods(pack);
        return CheckHosting();
    }

    // ------------------------------------------------------------------ history: world backups, mod snapshots, passing the host

    /// <summary>
    /// Who should take over when I stop hosting with friends still playing: a friend with the
    /// pack and MCserver open, preferring someone on the server, then the most memory, then cores.
    /// Null when nobody else is playing (then stopping is fine) or the setting is off.
    /// </summary>
    public FriendInfo? PickNextHost()
    {
        if (!Core.Settings.AutoPassHost || Core.Handoff.LocalHost is not { } lh) return null;
        var others = Core.Server.Players.Where(p => !string.Equals(p, MyName, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (others.Count == 0) return null;
        return Core.Friends
            .Where(f => f is { Online: true, HasApp: true } && f.Ip is not null && f.Kind != ActivityKind.Hosting)
            .Select(f => (f, pres: Core.PresenceOf(f.Ip!)))
            .Where(x => x.pres?["packs"] is System.Text.Json.Nodes.JsonArray a && a.Any(n => (string?)n?["slug"] == lh.PackSlug))
            .OrderByDescending(x => x.f.McName is not null && others.Contains(x.f.McName))
            .ThenByDescending(x => (double?)x.pres?["pc"]?["ramGb"] ?? 0)
            .ThenByDescending(x => (int?)x.pres?["pc"]?["cores"] ?? 0)
            .Select(x => x.f).FirstOrDefault();
    }

    /// <summary>Hand the server to a friend so the game keeps going. False if it didn't work (the caller then just stops).</summary>
    public async Task<bool> PassHostAsync(FriendInfo next)
    {
        var name = next.McName ?? next.Name;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Passing the host to {name} so the game keeps going…";
        var (ok, reason) = await Core.HandOffToAsync(next);
        ShowProgress = false;
        if (ok) Toast?.Invoke($"{name} is the host now", "Friends were still playing, so the server moved to their PC instead of stopping.", "good");
        else Toast?.Invoke($"Couldn't pass the host to {name}", (reason ?? "") + " Stopping the server instead.", "bad");
        Refresh();
        return ok;
    }

    async Task BackupWorldAsync(string slug, string label, string? worldFolder = null)
    {
        if (!SafePath.IsSafeSlug(slug)) return;
        var dir = Path.Combine(Paths.Packs, slug);
        try { await Task.Run(() => History.BackupWorld(dir, label, worldFolder is null ? null : Path.Combine(dir, worldFolder))); }
        catch (Exception e) { await _ui(() => Toast?.Invoke("World backup failed", e.Message, "bad")); }
        await _ui(() => { if (_historyPack?.Pack.Slug == slug) LoadHistory(); });
    }

    async Task SnapshotAsync(InstalledPack pack, string label)
    {
        try { await Task.Run(() => History.SnapshotMods(pack, label)); }
        catch (Exception e) { Toast?.Invoke("Couldn't save the mod list first", e.Message, "info"); }
    }

    public ObservableCollection<HistoryItemVm> WorldBackups { get; } = new();
    public ObservableCollection<HistoryItemVm> ModSnapshots { get; } = new();
    PackVm? _historyPack;
    [ObservableProperty] string _historyTitle = "";
    [ObservableProperty] bool _noWorldBackups;
    [ObservableProperty] bool _noModSnapshots;
    public event Action? ShowHistoryDialog;

    static string Cap1(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];

    [RelayCommand]
    void OpenHistory(PackVm pack)
    {
        _historyPack = pack;
        HistoryTitle = $"{pack.Title} history";
        LoadHistory();
        ShowHistoryDialog?.Invoke();
    }

    void LoadHistory()
    {
        if (_historyPack is not { } pv) return;
        WorldBackups.Clear(); ModSnapshots.Clear();
        foreach (var b in History.ListWorldBackups(pv.Pack.Dir))
            WorldBackups.Add(new HistoryItemVm { Id = b.Id, IsWorld = true, Title = Cap1(b.Label), When = b.At.LocalDateTime.ToString("MMM d, h:mm tt"), Detail = $"{b.Size / 1048576.0:0.#} MB" });
        foreach (var s in History.ListModSnapshots(pv.Pack.Dir))
            ModSnapshots.Add(new HistoryItemVm { Id = s.Id, Title = Cap1(s.Label), When = s.At.LocalDateTime.ToString("MMM d, h:mm tt"),
                Detail = $"{s.Mods} {(s.Mods == 1 ? "mod" : "mods")}" + (s.LoaderVersion is { } lv ? $" · {Launchers.LoaderName(pv.Pack.Meta?.Loader)} {lv}" : "") });
        NoWorldBackups = WorldBackups.Count == 0;
        NoModSnapshots = ModSnapshots.Count == 0;
    }

    [RelayCommand]
    async Task BackupNow()
    {
        if (_historyPack is not { } pv) return;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Backing up {pv.Title}'s world…";
        try
        {
            var b = await Task.Run(() => History.BackupWorld(pv.Pack.Dir, "by hand"));
            Toast?.Invoke(b is null ? "No world yet" : "World backed up", b is null ? "Host the pack once to make a world." : $"{b.Size / 1048576.0:0.#} MB, kept on this PC.", b is null ? "info" : "good");
        }
        catch (Exception e) { Toast?.Invoke("Backup failed", e.Message, "bad"); }
        finally { ShowProgress = false; LoadHistory(); }
    }

    [RelayCommand]
    Task RestoreHistory(HistoryItemVm item) => _historyPack is { } pv
        ? (item.IsWorld ? RestoreWorldAsync(pv.Pack, item.Id) : RestoreModsAsync(pv.Pack, item.Id))
        : Task.CompletedTask;

    public async Task RestoreWorldAsync(InstalledPack pack, string id)
    {
        if (Core.Server.CurrentSlug == pack.Slug) { Toast?.Invoke("Stop the server first", "You can't swap the world while it's running.", "bad"); return; }
        if (!FromFm && MessageBox.Show($"Put this backup back as {pack.Title}'s world?\n\nThe world you have now is backed up first, so you can undo this.",
                "Restore world", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Restoring the world…";
        try
        {
            await Task.Run(() => History.RestoreWorld(pack.Dir, id));
            Toast?.Invoke("World restored", $"{pack.Title} has the backed-up world. Host it to play.", "good");
        }
        catch (Exception e) { Toast?.Invoke("Couldn't restore the world", e.Message, "bad"); }
        finally { ShowProgress = false; LoadHistory(); }
    }

    public async Task RestoreModsAsync(InstalledPack pack, string id)
    {
        if (ModsLocked(pack)) return;
        if (!FromFm && MessageBox.Show($"Roll {pack.Title}'s mods back to this point?\n\nYour friends get the same mods. The mods you have now are saved first, so you can undo this.",
                "Roll back mods", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Rolling the mods back…";
        try
        {
            var oldLoader = await Task.Run(() => History.RestoreMods(pack, id));
            var fresh = MCserver.Core.Packs.ListInstalled().First(p => p.Slug == pack.Slug);
            if (oldLoader is not null)
                await RunInstall($"{Launchers.LoaderName(fresh.Meta?.Loader)} {oldLoader}", p => MCserver.Core.Packs.ChangeLoaderVersionAsync(fresh, oldLoader, p));
            Toast?.Invoke("Mods rolled back", $"{pack.Title} is back to how it was. Friends get it automatically.", "good");
            await AfterModsChanged(pack.Slug);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't roll back", e.Message, "bad"); }
        finally { ShowProgress = false; LoadHistory(); }
    }

    // ------------------------------------------------------------------ launchers

    [RelayCommand]
    public void RefreshLaunchers() => _ = RefreshLaunchersAsync();

    // Looking through launcher folders touches the disk a lot, so it runs off the UI thread.
    async Task RefreshLaunchersAsync()
    {
        var items = await Task.Run(() =>
        {
            var titles = MCserver.Core.Packs.ListInstalled().ToDictionary(p => p.Slug, p => p.Title);
            return Launchers.Detect().Select(l => new LauncherVm
            {
                Info = l,
                Instances = l.Instances.OrderByDescending(i => i.Linked is not null).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(i => new InstanceVm { Inst = i, LinkedTo = i.Linked is { } k ? "Linked to " + (titles.GetValueOrDefault(k.slug) ?? k.slug) : "" }).ToList(),
            }).ToList();
        });
        LaunchersList.Clear();
        foreach (var l in items) LaunchersList.Add(l);
        NoLaunchers = LaunchersList.Count == 0;
    }

    bool PickedPack(out InstalledPack pack)
    {
        pack = LauncherPack?.Pack!;
        if (pack is { Ready: true, Meta: not null }) return true;
        Toast?.Invoke("Pick a pack first", "Choose which pack to set up at the top of the Launchers tab.", "bad");
        return false;
    }

    [RelayCommand]
    async Task CreateInLauncher(LauncherVm launcher)
    {
        if (!PickedPack(out var pack)) return;
        launcher.Busy = true; ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Setting up {pack.Title} in {launcher.Name}…";
        try
        {
            switch (launcher.Info.Kind)
            {
                case LauncherKind.ModrinthApp:
                    Launchers.OpenInModrinthApp(pack);
                    Toast?.Invoke("Opening the Modrinth App", "Click Import when it asks. After that, use Put the mods in to keep it in sync.", "info");
                    break;
                case LauncherKind.Official:
                    var note = await Task.Run(() => Launchers.AddToOfficialAsync(pack, p => _ui(() => OnInstallProgress(p))));
                    Toast?.Invoke("Profile added", note ?? "", "good");
                    break;
                default:
                    await Task.Run(() => Launchers.CreateMmcInstanceAsync(launcher.Info, pack, p => _ui(() => OnInstallProgress(p))));
                    Toast?.Invoke("Instance ready", $"Open {launcher.Name} and play \"{pack.Title}\". It downloads Minecraft and the loader the first time.", "good");
                    break;
            }
        }
        catch (Exception e) { Toast?.Invoke("Couldn't set it up", e.Message, "bad"); }
        finally { launcher.Busy = false; ShowProgress = false; RefreshLaunchers(); }
    }

    [RelayCommand]
    async Task SyncInstance(InstanceVm inst)
    {
        if (!PickedPack(out var pack)) return;
        if (Launchers.Matches(inst.Inst, pack.Meta!) == false)
        {
            var r = System.Windows.MessageBox.Show(
                $"\"{inst.Name}\" runs {inst.Detail}, but {pack.Title} needs {pack.Meta!.Loader} on Minecraft {pack.Meta.McVersion}.\n\nThe mods won't load unless you change the instance's version in {Launchers.DisplayName(inst.Inst.Launcher)}. Put them in anyway?",
                "Different version", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
            if (r != System.Windows.MessageBoxResult.Yes) return;
        }
        inst.Busy = true; ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Putting {pack.Title}'s mods into {inst.Name}…";
        try
        {
            await Task.Run(() => Launchers.InstallPackAsync(pack, inst.Inst.GameDir, p => _ui(() => OnInstallProgress(p))));
            Toast?.Invoke("Mods in place", $"{inst.Name} now has {pack.Title}'s mods. Your old mods folder was kept as mods.before-mcserver.", "good");
        }
        catch (Exception e) { Toast?.Invoke("Couldn't copy the mods", e.Message + " Is Minecraft running from that instance?", "bad"); }
        finally { inst.Busy = false; ShowProgress = false; RefreshLaunchers(); }
    }

    [RelayCommand]
    static void OpenInstanceFolder(InstanceVm inst)
    {
        try { System.Diagnostics.Process.Start("explorer.exe", inst.Inst.GameDir); } catch { }
    }

    // ------------------------------------------------------------------ skin

    /// <summary>Show the skin again after the skin editor saved or chose one.</summary>
    public void RefreshSkin() => _ = LoadSkinAsync();

    async Task LoadSkinAsync()
    {
        // 0.9.10: a skin made in the skin editor wins over the Minecraft account's.
        if (Skins.Current() is { } mine)
        {
            await _ui(() => { SkinPng = mine.png; SkinSlim = mine.slim; SkinMissing = false; SkinLoaded?.Invoke(mine.png, mine.slim); });
            return;
        }
        var name = Core.Settings.MinecraftName;
        if (string.IsNullOrWhiteSpace(name))
        {
            await _ui(() => { SkinMissing = true; SkinHint = "Add your Minecraft name to see your character."; SkinLoaded?.Invoke(null, false); });
            name = "MHF_Steve";
        }
        var skin = await MinecraftClient.FetchSkinAsync(name);
        await _ui(() =>
        {
            SkinPng = skin?.Png; SkinSlim = skin?.Slim ?? false;
            SkinLoaded?.Invoke(skin?.Png, skin?.Slim ?? false);
            SkinMissing = skin is null;
            if (skin is null) SkinHint = "Couldn't load that skin. Check the name, or your internet.";
            if (skin is not null && Core.Settings.MinecraftName is { } n && !string.Equals(n, skin.Name, StringComparison.Ordinal) && skin.Name != "MHF_Steve")
            {
                Core.Settings.MinecraftName = skin.Name; Core.Settings.Save(); MyName = skin.Name;
            }
        });
    }

    [RelayCommand]
    void EditName() { NameDraft = MyName; EditingName = true; }

    [RelayCommand]
    void CancelName() => EditingName = false;

    [RelayCommand]
    void SaveName()
    {
        var n = NameDraft.Trim();
        if (n.Length > 0 && !MinecraftClient.ValidName().IsMatch(n))
        {
            Toast?.Invoke("That isn't a Minecraft name", "Names are 3–16 letters, numbers or underscores.", "bad");
            return;
        }
        Core.Settings.MinecraftName = n.Length > 0 ? n : null;
        Core.Settings.Save();
        MyName = n;
        EditingName = false;
        SkinHint = "Loading your character…";
        _ = LoadSkinAsync();
        _ = UpdateLoopAsync();
        _ = HostingLoopAsync();
    }

    // ------------------------------------------------------------------ hosting

    [RelayCommand]
    async Task StartHosting(PackVm? pack)
    {
        pack ??= SelectedPack;
        if (pack is null) { Toast?.Invoke("Pick a pack", "Install a modpack first.", "bad"); return; }
        Busy = true;
        try
        {
            var (ok, reason) = await Core.ClaimHostAsync(pack.Pack.Slug);
            if (ok) Toast?.Invoke("You're the host", $"{pack.Title} is starting. Share the address with friends.", "good");
            else Toast?.Invoke("Couldn't start hosting", reason ?? "", "bad");
        }
        finally { Busy = false; Refresh(); }
    }

    [RelayCommand]
    async Task StopHosting()
    {
        Busy = true;
        try
        {
            if (PickNextHost() is { } next && await PassHostAsync(next)) return;
            await Core.StopHostingAsync();
            Toast?.Invoke("Server stopped", "You're no longer hosting.", "info");
        }
        finally { Busy = false; ShowProgress = false; Refresh(); }
    }

    [RelayCommand]
    async Task HandOff(FriendVm friend)
    {
        if (!FromFm)
        {
            var r = MessageBox.Show($"Hand the server to {friend.DisplayName}?\n\nYour server will save and stop, and the world will be sent to their PC.",
                "Hand off", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;
        }
        friend.Busy = true; Busy = true;
        try
        {
            var (ok, reason) = await Core.HandOffToAsync(friend.Info);
            if (ok) Toast?.Invoke("Handoff done", $"{friend.DisplayName} is hosting now.", "good");
            else Toast?.Invoke("Handoff didn't work", reason ?? "", "bad");
        }
        finally { friend.Busy = false; Busy = false; ShowProgress = false; Refresh(); }
    }

    /// <summary>
    /// One click to play: pick the pack being hosted (or the selected one), make sure a launcher
    /// instance has its mods (creating a Prism instance if needed), then start the game and join.
    /// Sign-in stays with the launcher.
    /// </summary>
    [RelayCommand]
    async Task Play()
    {
        var slug = Core.Handoff.LocalHost?.PackSlug ?? Core.Handoff.RemoteHost?.PackSlug ?? SelectedPack?.Pack.Slug;
        string? server = Core.Handoff.LocalHost is not null ? "localhost:25565"
            : Core.Handoff.RemoteHost is { } rh ? $"{rh.Ip}:25565" : null;
        Launching = true; ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Getting ready to play…";
        try
        {
            // 1. The pack: if a friend is hosting one we don't have (or have an older copy of), get theirs first.
            var offer = Core.PackOffers.FirstOrDefault(o => o.Slug == slug);
            var pack = MCserver.Core.Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug && p.Ready);
            if (offer is not null && (pack is null || offer.IsUpdate) && Core.Server.CurrentSlug != slug)
            {
                ProgressText = $"Getting {offer.Title} from {offer.FromName}…";
                var (ok, reason) = await Core.GetPackAsync(offer);
                if (!ok) { Toast?.Invoke("Couldn't get the pack", reason ?? "", "bad"); return; }
                RefreshPacks();
                pack = MCserver.Core.Packs.ListInstalled().FirstOrDefault(p => p.Slug == slug && p.Ready);
            }
            if (pack?.Meta is null)
            {
                Toast?.Invoke("No pack yet", "Get a pack on the Packs tab, or wait until a friend is hosting and click Play again.", "bad");
                return;
            }

            // 2. The launcher: use Prism (downloaded for you if you don't have it).
            var linked = await Task.Run(() => Launchers.LinkedTo(pack.Slug).ToList());
            var inst = linked.FirstOrDefault(Launchers.CanLaunchDirectly);
            var prism = Launchers.Detect().FirstOrDefault(l => l.Kind is LauncherKind.Prism or LauncherKind.MultiMC);
            if (prism is null)
            {
                ProgressText = "Getting Prism Launcher (one time only)…";
                prism = await Task.Run(() => Launchers.EnsurePrismAsync(p => _ui(() => { ProgressText = "Getting Prism Launcher (one time only)…"; ProgressIndeterminate = p.Pct is null; if (p.Pct is { } v) ProgressValue = v; })));
            }

            // 3. One-time sign-in with the Microsoft account that owns Minecraft.
            if (prism.Kind == LauncherKind.Prism && !Launchers.PrismHasAccount(prism))
            {
                Launchers.OpenLauncher(prism);
                System.Windows.MessageBox.Show(
                    "Prism Launcher is open. Sign in once with the Microsoft account you play Minecraft with:\n\n" +
                    "1. Click \"Accounts\" at the top right, then \"Manage Accounts\".\n" +
                    "2. Click \"Add Microsoft\" and follow the steps in your browser.\n" +
                    "3. Close that window, come back here and click Play again.\n\n" +
                    "You only do this once. MCserver never sees your password.",
                    "Sign in to play", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }

            // 0.9.11: the game stopped on a mod version error last time? Fix the pack first.
            if (inst is not null && await CheckLastGameAsync(inst.GameDir, pack))
            {
                ShowProgress = true; ProgressIndeterminate = true;
                var fixedSlug = pack.Slug;
                pack = MCserver.Core.Packs.ListInstalled().First(p => p.Slug == fixedSlug);
            }

            // 4. The instance with the pack's mods, kept up to date.
            if (inst is null)
            {
                ProgressText = $"Setting up {pack.Title} in {prism.Name}…";
                await Task.Run(() => Launchers.CreateMmcInstanceAsync(prism, pack, p => _ui(() => OnInstallProgress(p))));
                inst = Launchers.LinkedTo(pack.Slug).FirstOrDefault(Launchers.CanLaunchDirectly)
                    ?? throw new InvalidOperationException("The instance was made but couldn't be found.");
            }
            else if (inst.Linked?.installedAt != pack.Meta.InstalledAt)
            {
                ProgressText = "Updating the mods first…";
                await Task.Run(() => Launchers.InstallPackAsync(pack, inst.GameDir, p => _ui(() => OnInstallProgress(p))));
            }
            // Always make sure our own mod is the current one (it updates with the app).
            try { ClientPack.PlaceOwnMod(Path.Combine(inst.GameDir, "mods"), pack.Meta); } catch { }

            // 5. Start the game and join.
            Launchers.Launch(inst, server);
            WatchGame(inst.GameDir, pack.Slug);
            Toast?.Invoke("Starting Minecraft", $"{pack.Title} is starting" + (server is not null ? " and joins the server when it loads." : ".") + " The first start takes a few minutes.", "good");
        }
        catch (Exception e) { Toast?.Invoke("Couldn't start the game", e.Message, "bad"); }
        finally { Launching = false; ShowProgress = false; RefreshLaunchers(); }
    }

    [RelayCommand]
    void CopyAddress()
    {
        try { Clipboard.SetText(Address); Toast?.Invoke("Copied", Address, "good"); } catch { }
    }

    [RelayCommand]
    async Task GetTailscale()
    {
        var ts = Core.Tailscale;
        // Do the first thing the Tailscale check says is missing. Never a download when it's on this PC.
        var facts = Core.TailscaleFacts ?? global::MCserver.Core.Tailscale.Facts(ts);
        var fix = TailscaleRowsFor(facts).FirstOrDefault(r => !r.Ok && r.Fix != TsFix.None)?.Fix ?? TsFix.None;
        if (fix == TsFix.None) { await Core.PollAsync(); Refresh(); return; }
        if (fix != TsFix.Install) { await RunTailscaleFix(fix); return; }
        Busy = true; ShowProgress = true; ProgressIndeterminate = false;
        try
        {
            var (ok, reason) = await Deps.InstallTailscaleAsync(t => _ui(() => { ProgressText = t; var m = System.Text.RegularExpressions.Regex.Match(t, "(\\d+)%"); if (m.Success) ProgressValue = int.Parse(m.Groups[1].Value); }));
            Toast?.Invoke(ok ? "Tailscale installer opened" : "Opened the Tailscale download page",
                ok ? "Click through it, then sign in. This screen updates by itself." : reason ?? "", ok ? "good" : "info");
        }
        finally { Busy = false; ShowProgress = false; }
    }

    /// <summary>The Tailscale check's lines for the window: what's true, what's missing, each with its fix.</summary>
    public ObservableCollection<TsRowVm> TailscaleRows { get; } = new();
    string _tsRowsKey = "";

    List<TsRow> TailscaleRowsFor(TsFacts f) =>
        global::MCserver.Core.Tailscale.Checklist(f, global::MCserver.Core.Tailscale.LooksLikeOwner(f.Cli),
            Core.Polled && f.Cli.LoggedIn ? Core.Friends.Count(x => x.Online) : -1,
            Core.Polled && f.Cli.LoggedIn ? Core.Friends.Count(x => x.Online && x.HasApp) : -1,
            Core.Polled && f.Cli.LoggedIn ? Core.Friends.Count : -1);

    void SyncTailscaleRows(List<TsRow> rows)
    {
        var key = string.Join("|", rows.Select(r => r.Text + r.Ok + r.Fix));
        if (key == _tsRowsKey) return;
        _tsRowsKey = key;
        TailscaleRows.Clear();
        foreach (var r in rows) TailscaleRows.Add(new TsRowVm(r));
    }

    [RelayCommand]
    async Task FixTailscaleRow(TsRowVm? row)
    {
        if (row is null || row.Row.Fix == TsFix.None) return;
        if (row.Row.Fix == TsFix.Install) { await GetTailscale(); return; }
        await RunTailscaleFix(row.Row.Fix);
    }

    async Task RunTailscaleFix(TsFix fix)
    {
        Busy = true;
        try
        {
            var (ok, message) = await global::MCserver.Core.Tailscale.FixAsync(fix, Core.Tailscale, Deps.OpenUrl);
            Toast?.Invoke(ok ? "Tailscale" : "Tailscale needs a click", message, ok ? "info" : "bad");
            await Task.Delay(1500);
            await Core.PollAsync();
            Refresh();
        }
        finally { Busy = false; }
    }

    [RelayCommand]
    static void InviteFriends() => Deps.OpenUrl("https://login.tailscale.com/admin/users");

    // ------------------------------------------------------------------ easy invites

    public bool HasInviteKey => TailscaleInvites.Unprotect(Core.Settings.TailscaleKey) is not null;
    [ObservableProperty] string _inviteLink = "";
    [ObservableProperty] string _inviteEmail = "";
    [ObservableProperty] string _joinLink = "";
    [ObservableProperty] bool _showEmailInvite;

    [RelayCommand]
    static void OpenKeysPage() => Deps.OpenUrl(TailscaleInvites.KeysPage);

    /// <summary>Sign in to (or switch to) a friend's Tailscale network.</summary>
    [RelayCommand]
    async Task SwitchNetwork()
    {
        if (global::MCserver.Core.Tailscale.NeedsInstall(Core.Tailscale, global::MCserver.Core.Tailscale.IsInstalledOnDisk())) { await GetTailscale(); return; }
        var ok = await global::MCserver.Core.Tailscale.SwitchNetworkAsync(Deps.OpenUrl);
        Toast?.Invoke(ok ? "Pick your friend's network" : "Use the Tailscale tray icon",
            ok ? "Sign in on the page that opened and choose your friend's network. This screen updates by itself."
               : "Click the Tailscale icon by the clock, then Switch account and pick your friend's network.", ok ? "info" : "bad");
    }

    /// <summary>Add a friend by Tailscale IP or PC name, for one who doesn't show up by themselves.</summary>
    [RelayCommand]
    async Task AddManualFriend()
    {
        var typed = ManualFriendText.Trim();
        var why = await Core.AddManualFriendAsync(typed);
        if (why is not null) { Toast?.Invoke("Couldn't add them", why, "bad"); return; }
        ManualFriendText = "";
        Refresh();
        Toast?.Invoke("Friend added", $"{typed} is in your Friends list now. They show as online while their MCserver is open.", "good");
    }

    [RelayCommand]
    void RemoveManualFriend(string? entry)
    {
        if (string.IsNullOrEmpty(entry)) return;
        Core.RemoveManualFriend(entry);
        Refresh();
    }

    /// <summary>Save the Tailscale key the owner pastes once (encrypted for this Windows user).</summary>
    public bool SaveInviteKey(string key)
    {
        key = key.Trim();
        if (!TailscaleInvites.LooksLikeKey(key))
        {
            Toast?.Invoke("That isn't an access key", "It starts with tskey-api-. On the keys page, use Generate access token (not an auth key).", "bad");
            return false;
        }
        Core.Settings.TailscaleKey = TailscaleInvites.Protect(key);
        Core.Settings.Save();
        OnPropertyChanged(nameof(HasInviteKey));
        _ = CheckPendingAsync(now: true);
        Toast?.Invoke("Key saved", "Now click Invite and paste the message to your friend.", "good");
        return true;
    }

    [RelayCommand]
    void ForgetInviteKey()
    {
        Core.Settings.TailscaleKey = null;
        Core.Settings.Save();
        InviteLink = "";
        OnPropertyChanged(nameof(HasInviteKey));
    }

    /// <summary>The message the owner pastes to a friend.</summary>
    public static string InviteMessage(string link) =>
        "Join my Minecraft group:\n" +
        $"1. Open this invite and sign in (a Google, Microsoft or GitHub account works): {link}\n" +
        "2. Open MCserver.exe (I'll send it), click Add a friend, paste this same link under \"Got an invite\" and click Join. It sets up Tailscale for you.\n" +
        "3. Sign in to Tailscale with the same account. Then we show up in each other's friends list.";

    /// <summary>Invite one friend: make a join code and copy the message to paste to them.</summary>
    [RelayCommand]
    public async Task<string?> MakeInvite()
    {
        if (TailscaleInvites.Unprotect(Core.Settings.TailscaleKey) is not { } key)
        {
            Toast?.Invoke("Paste a Tailscale key first", "In Add a friend, click Get a key, then paste it once.", "bad");
            return null;
        }
        try
        {
            var code = await TailscaleInvites.CreateJoinKeyAsync(key);
            // Our own clipboard is about to hold it: don't offer to join it here.
            RememberJoinCode(code);
            var msg = TailscaleInvites.JoinMessage(code, await AppUpdate.DownloadUrlAsync());
            InviteLink = msg;
            try { Clipboard.SetText(msg); } catch { }
            Toast?.Invoke("Invite copied", "Paste it to your friend (Discord, a text). It works for one PC, for 7 days.", "good");
            return msg;
        }
        catch (Exception e) { Toast?.Invoke("Couldn't make an invite", e.Message, "bad"); return null; }
    }

    /// <summary>The old way: a Tailscale user invite, emailed by Tailscale.</summary>
    [RelayCommand]
    public async Task<string?> SendEmailInvite()
    {
        if (TailscaleInvites.Unprotect(Core.Settings.TailscaleKey) is not { } key) return null;
        var email = InviteEmail.Trim();
        if (!TailscaleInvites.LooksLikeEmail(email))
        {
            Toast?.Invoke("Check the email", "That doesn't look like an email address.", "bad");
            return null;
        }
        try
        {
            var link = await TailscaleInvites.CreateInviteAsync(key, email);
            InviteLink = InviteMessage(link);
            try { Clipboard.SetText(InviteMessage(link)); } catch { }
            Toast?.Invoke("Invite sent", $"Tailscale emailed {email}. The message with the link is copied too, in case it lands in spam.", "good");
            InviteEmail = "";
            return link;
        }
        catch (Exception e) { Toast?.Invoke("Couldn't make an invite", e.Message, "bad"); return null; }
    }

    public bool JoinCodeSeen(string code) => Core.Settings.SeenJoinCodes.Contains(TailscaleInvites.CodeId(code));

    public void RememberJoinCode(string code)
    {
        var id = TailscaleInvites.CodeId(code);
        if (Core.Settings.SeenJoinCodes.Contains(id)) return;
        Core.Settings.SeenJoinCodes.Add(id);
        if (Core.Settings.SeenJoinCodes.Count > 200) Core.Settings.SeenJoinCodes.RemoveAt(0);
        Core.Settings.Save();
    }

    bool _joining;

    /// <summary>Join a friend's network with their code: get Tailscale if needed, then sign in with the code.</summary>
    public async Task JoinWithCodeAsync(string code)
    {
        if (_joining) return;
        _joining = true;
        RememberJoinCode(code);
        try
        {
            // Only install when Tailscale's files really aren't here; a failing "tailscale status" doesn't count.
            if (global::MCserver.Core.Tailscale.NeedsInstall(Core.Tailscale, global::MCserver.Core.Tailscale.IsInstalledOnDisk()))
            {
                await GetTailscale();
                Toast?.Invoke("Install Tailscale", "Click through its installer. MCserver joins your friend's network as soon as it's done.", "info");
                Busy = true; ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Waiting for Tailscale to install…";
                try
                {
                    for (var i = 0; i < 300 && !global::MCserver.Core.Tailscale.IsInstalledOnDisk() && !(await global::MCserver.Core.Tailscale.QueryAsync()).status.Installed; i++)
                        await Task.Delay(2000);
                }
                finally { Busy = false; ShowProgress = false; ProgressIndeterminate = false; }
                if (!global::MCserver.Core.Tailscale.IsInstalledOnDisk() && !(await global::MCserver.Core.Tailscale.QueryAsync()).status.Installed)
                {
                    Toast?.Invoke("Tailscale isn't installed yet", "Install it, then copy your friend's message again and come back to MCserver.", "bad");
                    Core.Settings.SeenJoinCodes.Remove(TailscaleInvites.CodeId(code)); Core.Settings.Save();
                    return;
                }
            }
            Busy = true; ShowProgress = true; ProgressIndeterminate = true; ProgressText = "Joining your friend's network…";
            global::MCserver.Core.Tailscale.JoinResult r;
            try
            {
                // Get Tailscale running first, by itself: its service, then its app (no commands for anyone).
                var facts = await Task.Run(() => global::MCserver.Core.Tailscale.Facts(Core.Tailscale));
                if (facts.Service == "stopped")
                {
                    ProgressText = "Starting Tailscale…";
                    await global::MCserver.Core.Tailscale.FixAsync(TsFix.StartService, Core.Tailscale, Deps.OpenUrl);
                    for (var i = 0; i < 15 && global::MCserver.Core.Tailscale.ServiceState() != "running"; i++) await Task.Delay(1000);
                }
                if (!facts.AppRunning) await global::MCserver.Core.Tailscale.FixAsync(TsFix.StartApp, Core.Tailscale, Deps.OpenUrl);
                ProgressText = "Joining your friend's network…";
                r = await global::MCserver.Core.Tailscale.JoinAsync(code);
                if (!r.Ok && r.NeedsAdmin)
                {
                    // Tailscale belongs to another Windows user or needs admin here: run just the join as admin.
                    Toast?.Invoke("Windows asks first", "Tailscale on this PC only lets an admin switch networks. Choose Yes in the box Windows shows, and MCserver finishes joining.", "info");
                    ProgressText = "Waiting for your OK in Windows' box…";
                    r = await global::MCserver.Core.Tailscale.JoinElevatedAsync(code);
                }
            }
            finally { Busy = false; ShowProgress = false; ProgressIndeterminate = false; }
            if (!r.Ok)
            {
                Toast?.Invoke("Couldn't join", r.Error ?? "", "bad");
                // Let the same code be tried again (pasting it, or the clipboard prompt).
                Core.Settings.SeenJoinCodes.Remove(TailscaleInvites.CodeId(code)); Core.Settings.Save();
                await Core.PollAsync(); Refresh();
                return;
            }
            await Core.PollAsync();
            Refresh();
            var net = Core.Tailscale.Tailnet;
            Toast?.Invoke(net is null ? "Connected to your friend's network ✓" : $"Connected to {net}'s network ✓", "Your friends appear here while their MCserver is open.", "good");
        }
        finally { _joining = false; }
    }

    [RelayCommand]
    public async Task JoinInvite()
    {
        var text = JoinLink.Trim();
        if (TailscaleInvites.ParseJoinCode(text) is { } code)
        {
            JoinLink = "";
            await JoinWithCodeAsync(code);
            return;
        }
        var link = text;
        var m = System.Text.RegularExpressions.Regex.Match(link, @"https://\S+");
        if (m.Success) link = m.Value.TrimEnd('.', ',', ')');
        if (!TailscaleInvites.IsInviteLink(link))
        {
            Toast?.Invoke("That isn't an invite", "Paste the whole message your friend sent (it has a Code: mcserver-join:… line).", "bad");
            return;
        }
        Deps.OpenUrl(link);
        var needsInstall = global::MCserver.Core.Tailscale.NeedsInstall(Core.Tailscale, global::MCserver.Core.Tailscale.IsInstalledOnDisk());
        Toast?.Invoke("Accept the invite in your browser", !needsInstall
            ? "Then sign in to Tailscale (its tray icon) with the same account. Your friend shows up here by themselves."
            : "Getting Tailscale for you now. When it's installed, sign in with the same account.", "info");
        JoinLink = "";
        if (needsInstall) await GetTailscale();
    }

    [RelayCommand]
    async Task CheckUpdate()
    {
        Toast?.Invoke("Checking for updates…", "", "info");
        await CheckPeerUpdateAsync(forceOnline: true);
        if (_updateOffer is not null || _onlineOffer is not null) { await ApplyUpdate(); return; }
        if (OwnExeMissing) { Toast?.Invoke("Updates", "Updating only works in MCserver.exe.", "info"); return; }
        Toast?.Invoke("You're up to date", $"MCserver {AppInfo.Version} is the newest.", "good");
    }

    // ------------------------------------------------------------------ packs

    [RelayCommand]
    async Task Search()
    {
        var q = SearchText.Trim();
        if (q.Length == 0) return;
        Searching = true; SearchResults.Clear(); SearchEmpty = ""; HasSearchResults = false;
        try
        {
            var hits = await MCserver.Core.Packs.SearchAsync(q);
            foreach (var h in hits) SearchResults.Add(new HitVm { Hit = h });
            HasSearchResults = SearchResults.Count > 0;
            if (hits.Count == 0) SearchEmpty = "No modpacks found.";
        }
        catch (Exception e) { SearchEmpty = "Search failed: " + e.Message; }
        finally { Searching = false; }
    }

    /// <summary>0.9.26: fills Popular on Modrinth at the bottom of the Packs page.</summary>
    [RelayCommand]
    async Task LoadPopular()
    {
        if (PopularLoading) return;
        PopularLoading = true; PopularNote = "";
        try
        {
            _popularAll = await MCserver.Core.Packs.PopularAsync(PopularShown + 10);
            ShowPopular();
            if (_popularAll.Count == 0) PopularNote = "Modrinth didn't list any popular packs just now.";
        }
        catch (Exception e) { PopularNote = "Couldn't load popular packs: " + e.Message; }
        finally { PopularLoading = false; }
    }

    void ShowPopular()
    {
        var shown = MCserver.Core.Packs.PopularNotInstalled(_popularAll, Packs.Select(p => p.Pack), PopularShown);
        var busy = PopularPacks.Where(h => h.Installing).Select(h => h.Hit.Id).ToHashSet();
        if (PopularPacks.Select(h => h.Hit.Id).SequenceEqual(shown.Select(h => h.Id))) { HasPopular = PopularPacks.Count > 0; return; }
        PopularPacks.Clear();
        foreach (var h in shown) PopularPacks.Add(new HitVm { Hit = h, Installing = busy.Contains(h.Id) });
        HasPopular = PopularPacks.Count > 0;
    }

    [RelayCommand]
    Task Install(HitVm hit) => RunInstall(hit.Title, p => MCserver.Core.Packs.InstallPackAsync(hit.Hit.Id, p), hit);

    [RelayCommand]
    async Task InstallMrpack()
    {
        var dlg = new OpenFileDialog { Title = "Pick a .mrpack file", Filter = "Modrinth pack (*.mrpack)|*.mrpack" };
        if (FmApi.ShowInFront(dlg) != true) return;
        await RunInstall(Path.GetFileNameWithoutExtension(dlg.FileName), p => MCserver.Core.Packs.InstallFromFileAsync(dlg.FileName, p));
    }

    [RelayCommand]
    async Task ImportServerPack()
    {
        var dlg = new OpenFileDialog { Title = "Pick a server pack .zip (e.g. All the Mods 10 server files)", Filter = "Server pack (*.zip)|*.zip" };
        if (FmApi.ShowInFront(dlg) != true) return;
        await RunInstall(Path.GetFileNameWithoutExtension(dlg.FileName), p => MCserver.Core.Packs.ImportServerPackAsync(dlg.FileName, p));
    }

    /// <summary>0.9.22: one button for any modpack file. It works out whether it's a .mrpack, a CurseForge modpack
    /// or a server pack, and brings the whole pack in.</summary>
    [RelayCommand]
    async Task ImportPackFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Pick a modpack file (.mrpack, or a CurseForge modpack or server pack .zip)",
            Filter = "Modpacks (*.mrpack;*.zip)|*.mrpack;*.zip|All files (*.*)|*.*",
        };
        if (FmApi.ShowInFront(dlg) != true) return;
        var file = dlg.FileName;
        var title = Path.GetFileNameWithoutExtension(file);
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Importing {title}…";
        try
        {
            var who = MyName.Length > 0 ? MyName : null;
            var r = await Task.Run(() => MCserver.Core.Packs.ImportFileAsync(file, p => _ui(() => OnInstallProgress(p)), who));
            RefreshPacks(); Refresh();
            var vm = Packs.FirstOrDefault(p => p.Pack.Slug == r.Meta.Slug);
            if (vm is not null) { ModsPack = vm; LauncherPack = vm; }
            _ = Core.ResyncLinkedAsync(r.Meta.Slug).ContinueWith(_ => _ui(RefreshLaunchers));
            var line = $"{r.Meta.Title} ({Launchers.LoaderName(r.Meta.Loader)} {r.Meta.McVersion}): {r.Files} files"
                + (r.FromPc > 0 ? $", {r.FromPc} of them found on your PC" : "") + ".";
            if (r.Missing.Count == 0)
                Toast?.Invoke("Pack imported", line + " Host it to play; friends get it automatically.", "good");
            else
                ShowMissing(r, line);
            if (vm?.Pack is { Meta: not null } pack) await CheckHostingCoreAsync(pack);
        }
        catch (Exception e) { Toast?.Invoke("Couldn't import the pack", e.Message, "bad"); }
        finally { ShowProgress = false; }
    }

    /// <summary>Files whose makers only allow downloads on CurseForge's site: say which, and offer the folder to put them in.</summary>
    void ShowMissing(PackImportResult r, string line)
    {
        const int Shown = 15;
        var names = r.Missing.Take(Shown).Select(m => "• " + m.Title + (m.Title == m.FileName ? "" : $"  ({m.FileName})"));
        var more = r.Missing.Count > Shown ? $"\n…and {r.Missing.Count - Shown} more." : "";
        var text = $"{line}\n\n{r.Missing.Count} {(r.Missing.Count == 1 ? "file" : "files")} couldn't be downloaded, because the makers only allow it on CurseForge's website:\n\n"
            + string.Join("\n", names) + more
            + "\n\nDownload them from CurseForge and put them in the pack's mods folder (resource packs in resourcepacks). Open the pack's folder now?";
        var answer = System.Windows.MessageBox.Show(text, "Some files need downloading by hand", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Information);
        if (answer == System.Windows.MessageBoxResult.Yes)
            try { System.Diagnostics.Process.Start("explorer.exe", Path.Combine(Paths.Packs, r.Meta.Slug)); } catch { }
    }

    [RelayCommand]
    static void OpenPackFolder(PackVm pack)
    {
        try { System.Diagnostics.Process.Start("explorer.exe", pack.Pack.Dir); } catch { }
    }

    async Task RunInstall(string title, Func<Action<Progress>, Task<PackMeta>> work, HitVm? hit = null)
    {
        if (hit is not null) hit.Installing = true;
        ShowProgress = true; ProgressIndeterminate = true; ProgressText = $"Installing {title}…";
        try
        {
            var meta = await Task.Run(() => work(p => _ui(() => OnInstallProgress(p))));
            Toast?.Invoke("Installed", $"{meta.Title} ({meta.Loader} {meta.McVersion})", "good");
            RefreshPacks(); Refresh();
            _ = Core.ResyncLinkedAsync(meta.Slug).ContinueWith(_ => _ui(RefreshLaunchers));
        }
        catch (Exception e) { Toast?.Invoke("Install failed", e.Message, "bad"); }
        finally
        {
            if (hit is not null) hit.Installing = false;
            ShowProgress = false;
        }
    }

    void OnInstallProgress(Progress p)
    {
        var label = p.Stage switch
        {
            "metadata" => "Getting pack details",
            "download" => "Downloading the modpack",
            "extract" => "Unpacking",
            "overrides" => "Copying config files",
            "mods" => $"Downloading mods · {p.Detail?.Split('/').Last()}",
            "loader" => p.Detail is { } d ? char.ToUpper(d[0]) + d[1..] : "Setting up the mod loader",
            "java" => p.Detail ?? "Getting Java",
            "done" => "Installed",
            "made" => "Pack made",
            _ => p.Stage,
        };
        ProgressText = label;
        ProgressIndeterminate = p.Pct is null;
        if (p.Pct is { } v) ProgressValue = v;
    }

    void OnWorldProgress(string stage, int? pct, string? detail)
    {
        var label = stage switch
        {
            "zip" => "Packing up the world…",
            "connect" => "Connecting to your friend…",
            "send" => $"Sending the world · {detail}",
            "recv-start" => "Receiving the world…",
            "recv" => $"Receiving the world · {detail}",
            "recv-done" => "World received",
            "error" => "World transfer problem: " + detail,
            _ => stage,
        };
        ShowProgress = stage is not ("recv-done" or "error");
        ProgressText = label;
        ProgressIndeterminate = pct is null;
        if (pct is { } v) ProgressValue = v;
        if (stage == "error") Toast?.Invoke("World transfer", detail ?? "", "bad");
    }

    // ------------------------------------------------------------------ console

    [RelayCommand]
    void SendCommand()
    {
        var c = Command.Trim().TrimStart('/');
        if (c.Length == 0) return;
        if (Core.Server.SendCommand(c)) AppendLog("> " + c);
        Command = "";
    }

    void AppendLog(string line)
    {
        var brush = line.Contains("[mcserver]") ? Palette.Accent
            : System.Text.RegularExpressions.Regex.IsMatch(line, @"Done \([0-9.]+s\)!") ? Palette.Hosting
            : System.Text.RegularExpressions.Regex.IsMatch(line, @"\bERROR\b|exception|caused by", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? Palette.Bad
            : System.Text.RegularExpressions.Regex.IsMatch(line, @"\bWARN\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? Palette.Warn
            : Palette.LogText;
        Log.Add(new LogLine(line, brush));
        while (Log.Count > 1500) Log.RemoveAt(0);
        LogAppended?.Invoke();
    }
}

public static class Palette
{
    static SolidColorBrush B(uint argb) { var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)); b.Freeze(); return b; }
    public static readonly Brush Hosting = B(0xFF6CCB5F);   // grass green
    public static readonly Brush Playing = B(0xFF4CC2FF);
    public static readonly Brush InGame = B(0xFF9D8CFF);
    public static readonly Brush Online = B(0xFF6CCB5F);
    public static readonly Brush Offline = B(0xFF5C5F66);
    public static readonly Brush NoApp = B(0xFFE0B341);
    public static readonly Brush Muted = B(0xFF9EA3AE);
    public static readonly Brush Accent = B(0xFF4CC2FF);
    public static readonly Brush Bad = B(0xFFFF8A80);
    public static readonly Brush Warn = B(0xFFF2C14E);
    public static readonly Brush LogText = B(0xFFD4D7DD);

    public static Brush For(ActivityKind k) => k switch
    {
        ActivityKind.Hosting => Hosting,
        ActivityKind.Playing => Playing,
        ActivityKind.InGame => InGame,
        ActivityKind.Online => Online,
        ActivityKind.NoApp => NoApp,
        _ => Offline,
    };
}

