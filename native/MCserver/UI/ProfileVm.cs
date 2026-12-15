using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>A badge chip on a profile.</summary>
public class BadgeVm
{
    public Badge Badge { get; init; } = null!;
    public string Label => Badge.Label;
    public string Icon => Badge.Icon;
    /// <summary>Given by me (so I can take it off).</summary>
    public bool Mine { get; init; }
    /// <summary>One of MCserver's own badges, like LogsPC's Co-creator: drawn with a strong glow in its color (0.9.25; blue since 0.9.27).</summary>
    public bool Official { get; init; }
    /// <summary>The text on the badge: dark on a light badge, white on a dark one, so it always reads.</summary>
    public Brush Fore { get; init; } = Brushes.White;
    /// <summary>0.9.24: the badge is filled with its own color (a little lighter at the top), not a faint tint.</summary>
    public Brush Back { get; init; } = Brushes.Gray;
    /// <summary>A thin lighter edge round the badge.</summary>
    public Brush Edge { get; init; } = Brushes.Transparent;
    /// <summary>The badge's color, for the soft glow under it.</summary>
    public Color Glow { get; init; } = Colors.Black;
    public double GlowOpacity => Official ? 0.95 : 0.35;
    public double GlowSize => Official ? 16 : 5;
    public string Tip => Mine ? $"You gave them {Label}. Press × to take it off." : Badge.From is { } f ? $"{Label}, from {f}" : Label;

    public static BadgeVm From(Badge b, bool mine)
    {
        var official = Profiles.IsOfficial(b);
        var c = ProfileColors.Parse(b.Color);
        return new BadgeVm
        {
            Badge = b, Mine = mine, Official = official,
            Fore = ProfileColors.TextOn(c),
            Back = ProfileColors.Fill(c, official),
            Edge = ProfileColors.Solid(ProfileColors.Mix(c, Colors.White, official ? 0.55 : 0.35), 0xFF),
            Glow = c,
        };
    }
}

/// <summary>A preset in the Give a badge picker.</summary>
public class BadgePresetVm
{
    public BadgePreset Preset { get; init; } = null!;
    public string Label => Preset.Label;
    public string Icon => Preset.Icon;
    public Brush Fore => ProfileColors.TextOn(ProfileColors.Parse(Preset.Color));
    public Brush Back => ProfileColors.Fill(ProfileColors.Parse(Preset.Color), false);
}

static class ProfileColors
{
    public static Color Parse(string? hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex ?? Profiles.DefaultColor); }
        catch { return (Color)ColorConverter.ConvertFromString(Profiles.DefaultColor); }
    }

    public static Brush Solid(Color c, byte alpha)
    {
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    /// <summary>a toward b by t (0 is a, 1 is b).</summary>
    public static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>How light a color looks, 0 to 1.</summary>
    public static double Lightness(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;

    /// <summary>Text that reads on a badge of this color.</summary>
    public static Brush TextOn(Color c) => Solid(Lightness(c) > 0.6 ? Color.FromRgb(0x1C, 0x16, 0x08) : Colors.White, 0xFF);

    /// <summary>A badge's fill: its color, lighter at the top. MCserver's own badges get a brighter sheen.</summary>
    public static Brush Fill(Color c, bool official)
    {
        var g = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(0, 1) };
        g.GradientStops.Add(new GradientStop(Mix(c, Colors.White, official ? 0.35 : 0.18), 0));
        g.GradientStops.Add(new GradientStop(c, 0.55));
        g.GradientStops.Add(new GradientStop(Mix(c, Colors.Black, official ? 0.18 : 0.12), 1));
        g.Freeze();
        return g;
    }
}

/// <summary>A mod on a profile (favorite, curated, or in one of their packs).</summary>
public class ProfileModVm
{
    public ProfileMod Mod { get; init; } = null!;
    public string Title => Mod.Title;
    public string? Icon => Mod.Icon;
    public string Sub { get; init; } = "";
    public bool HasSub => Sub.Length > 0;
    public bool HasPage => Mod.Url is not null;
    /// <summary>On my own profile: the list it's on, so × takes it off that one.</summary>
    public string List { get; init; } = "";
}

/// <summary>A pack on a friend's profile.</summary>
public class ProfilePackVm
{
    public ProfilePack Pack { get; init; } = null!;
    public string Title => Pack.Title;
    public string Line { get; init; } = "";
}

/// <summary>A mod in my packs, in the picker on my own profile.</summary>
public partial class MyModVm : ObservableObject
{
    public ProfileMod Mod { get; init; } = null!;
    public string Title => Mod.Title;
    public string? Icon => Mod.Icon;
    public string Sub { get; init; } = "";
    [ObservableProperty] bool _isFavorite;
    [ObservableProperty] bool _isCurated;
}

public partial class MainViewModel
{
    // ------------------------------------------------------------------ a friend's profile (0.9.21)

    public event Action? ShowProfileDialog;
    public event Action? ShowMyProfileDialog;
    bool _profilesHooked;
    FriendInfo? _profileOf;
    int _profileSeq;

    [ObservableProperty] string _profileName = "";
    [ObservableProperty] string _profileSub = "";
    [ObservableProperty] string _friendHead = "";
    [ObservableProperty] string _profileStatus = "";
    [ObservableProperty] bool _profileLoading;
    [ObservableProperty] bool _givingBadge;
    [ObservableProperty] string _badgeDraft = "";
    [ObservableProperty] string _profileModsFilter = "";
    [ObservableProperty] string _profileModsHeader = "";
    public ObservableCollection<BadgeVm> ProfileBadges { get; } = new();
    public ObservableCollection<ProfilePackVm> ProfileMadePacks { get; } = new();
    public ObservableCollection<ProfilePackVm> ProfileOtherPacks { get; } = new();
    public ObservableCollection<ProfileModVm> ProfileFavorites { get; } = new();
    public ObservableCollection<ProfileModVm> ProfileCurated { get; } = new();
    public ObservableCollection<ProfileModVm> ProfileMods { get; } = new();
    List<ProfileModVm> _profileAllMods = new();
    [ObservableProperty] bool _hasProfileBadges;
    [ObservableProperty] bool _hasMadePacks;
    [ObservableProperty] bool _hasOtherPacks;
    [ObservableProperty] bool _hasProfileFavorites;
    [ObservableProperty] bool _hasProfileCurated;
    [ObservableProperty] bool _hasProfileMods;
    public List<BadgePresetVm> BadgePresets { get; } = Profiles.Presets.Select(p => new BadgePresetVm { Preset = p }).ToList();

    partial void OnProfileModsFilterChanged(string value) => ApplyProfileModsFilter();

    void HookProfiles()
    {
        if (_profilesHooked) return;
        _profilesHooked = true;
        Core.ProfileFetched += pc => _ = _ui(() =>
        {
            _nameProfiles.Remove(Profiles.Key(pc));
            if (_profileOf is { } f && Profiles.Key(f.Name) == Profiles.Key(pc) && !ProfileLoading)
                ShowProfile(f, Profiles.LoadFriend(f.Name), live: true);
            if (_myProfileOpen) LoadMyBadges();
            RefreshNameBadges();
        });
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    async Task OpenFriendProfile(FriendVm? friend)
    {
        if (friend?.Info is not { } f) return;
        HookProfiles();
        _profileOf = f;
        GivingBadge = false;
        BadgeDraft = "";
        ProfileModsFilter = "";
        ProfileName = f.McName ?? f.Name;
        ProfileSub = f.McName is not null ? $"{f.Name} · {f.Activity}" : f.Activity;
        FriendHead = MinecraftClient.HeadUrl(f.McName);
        // Show what we kept first, then ask them for a fresh one.
        ProfileLoading = f.Online && f.Ip is not null;
        ShowProfile(f, Profiles.LoadFriend(f.Name), live: false);
        ShowProfileDialog?.Invoke();
        await LoadFriendProfileAsync(f);
    }

    [RelayCommand]
    Task RefreshProfile() => _profileOf is { } f ? LoadFriendProfileAsync(f) : Task.CompletedTask;

    async Task LoadFriendProfileAsync(FriendInfo f)
    {
        if (!f.Online || f.Ip is null) { ProfileLoading = false; return; }
        var seq = ++_profileSeq;
        ProfileLoading = true;
        try
        {
            var (profile, live) = await Task.Run(() => Core.FetchProfileAsync(f));
            if (seq != _profileSeq || _profileOf?.Name != f.Name) return;
            ProfileLoading = false;
            ShowProfile(f, profile, live);
        }
        catch { }
        finally { if (seq == _profileSeq) ProfileLoading = false; }
    }

    void ShowProfile(FriendInfo f, FriendProfile? p, bool live)
    {
        if (p?.McName is { } mc) { ProfileName = mc; FriendHead = MinecraftClient.HeadUrl(mc); }
        ShowBadges(f, p);

        ProfileMadePacks.Clear(); ProfileOtherPacks.Clear(); ProfileFavorites.Clear(); ProfileCurated.Clear();
        var packs = p?.Packs ?? PacksFromPresence(f);
        foreach (var pack in packs)
        {
            var bits = new List<string>();
            if (pack.Loader is { } l) bits.Add(Launchers.LoaderName(l));
            if (pack.McVersion is { } mcv) bits.Add($"Minecraft {mcv}");
            if (pack.ModCount > 0) bits.Add($"{pack.ModCount} {(pack.ModCount == 1 ? "mod" : "mods")}");
            var vm = new ProfilePackVm { Pack = pack, Line = string.Join(" · ", bits) };
            (pack.Made ? ProfileMadePacks : ProfileOtherPacks).Add(vm);
        }
        foreach (var m in p?.Favorites ?? new()) ProfileFavorites.Add(new ProfileModVm { Mod = m });
        foreach (var m in p?.Curated ?? new()) ProfileCurated.Add(new ProfileModVm { Mod = m });
        HasMadePacks = ProfileMadePacks.Count > 0;
        HasOtherPacks = ProfileOtherPacks.Count > 0;
        HasProfileFavorites = ProfileFavorites.Count > 0;
        HasProfileCurated = ProfileCurated.Count > 0;

        var inPacks = new Dictionary<string, List<string>>();
        if (p is not null)
            foreach (var pack in p.Packs)
                foreach (var m in pack.Mods)
                {
                    var k = m.ProjectId ?? m.Title.ToLowerInvariant();
                    if (!inPacks.TryGetValue(k, out var l)) inPacks[k] = l = new();
                    if (!l.Contains(pack.Title)) l.Add(pack.Title);
                }
        _profileAllMods = p is null ? new() : Profiles.AllMods(p).Select(m => new ProfileModVm
        {
            Mod = m, Sub = inPacks.TryGetValue(m.ProjectId ?? m.Title.ToLowerInvariant(), out var where) ? "In " + string.Join(", ", where) : "",
        }).ToList();
        ApplyProfileModsFilter();

        ProfileStatus = ProfileStatusText(f, p, live);
    }

    /// <summary>Before a friend's MCserver answers PROFILE (or when it's older), their shared packs from what they told us they have.</summary>
    List<ProfilePack> PacksFromPresence(FriendInfo f)
    {
        var list = new List<ProfilePack>();
        if (f.Ip is null || Core.PresenceOf(f.Ip)?["packs"] is not JsonArray arr) return list;
        foreach (var n in arr)
            if (n is JsonObject o && (string?)o["slug"] is { } slug && SafePath.IsSafeSlug(slug))
                list.Add(new ProfilePack { Slug = slug, Title = (string?)o["title"] ?? slug, McVersion = (string?)o["mcVersion"], Loader = (string?)o["loader"] });
        return list;
    }

    string ProfileStatusText(FriendInfo f, FriendProfile? p, bool live)
    {
        var when = p?.FetchedAt is { } at && DateTimeOffset.TryParse(at, out var d) ? d.LocalDateTime.ToString("MMM d, h:mm tt") : null;
        if (live) return "Up to date. Only packs they share with you show here.";
        if (!f.Online) return when is not null ? $"They're offline, so this is from {when}, the last time their MCserver was on." : "They're offline. Their packs and mods show here once they're online with MCserver open. Badges you give show now.";
        if (!f.HasApp) return when is not null ? $"MCserver isn't open on their PC, so this is from {when}." : "MCserver isn't open on their PC. Their packs and mods show once it is.";
        var ver = f.Ip is null ? null : (string?)Core.PresenceOf(f.Ip)?["version"];
        if (ProfileLoading) return when is not null ? $"Asking them for the newest... (showing {when})" : "Asking their MCserver...";
        return ver is not null && System.Version.TryParse(ver, out var v) && v < new System.Version(0, 9, 21)
            ? $"Their MCserver is {ver}. Profiles need 0.9.21, which they get from you by themselves the next time it checks."
            : when is not null ? $"Their MCserver didn't answer just now, so this is from {when}." : "Their MCserver didn't answer just now. Press refresh to try again.";
    }

    void ShowBadges(FriendInfo f, FriendProfile? p)
    {
        ProfileBadges.Clear();
        // MCserver's own (like LogsPC's Co-creator), mine, then the ones others gave them.
        foreach (var (b, mine) in Profiles.ShownFor(Core.Settings, f.Name, p, Core.Tailscale.Hostname))
            ProfileBadges.Add(BadgeVm.From(b, mine));
        HasProfileBadges = ProfileBadges.Count > 0;
        RefreshNameBadges();
    }

    void ApplyProfileModsFilter()
    {
        ProfileMods.Clear();
        var f = ProfileModsFilter.Trim();
        foreach (var m in _profileAllMods.Where(m => f.Length == 0 || m.Title.Contains(f, StringComparison.OrdinalIgnoreCase)))
            ProfileMods.Add(m);
        HasProfileMods = _profileAllMods.Count > 0;
        var n = _profileAllMods.Count;
        ProfileModsHeader = n == 0 ? "" : f.Length > 0 && ProfileMods.Count != n ? $"All their mods · {ProfileMods.Count} of {n}" : $"All their mods · {n}";
    }

    // ------------------------------------------------------------------ badges next to names (0.9.23)

    /// <summary>Badges next to my name on my card: MCserver's own and the ones friends gave me.</summary>
    public ObservableCollection<BadgeVm> MyNameBadges { get; } = new();
    [ObservableProperty] bool _hasMyNameBadges;
    string _myNameSig = "";
    /// <summary>Friends' saved profiles, read once and dropped when a new one comes in.</summary>
    readonly Dictionary<string, FriendProfile?> _nameProfiles = new();

    /// <summary>Puts the right badges next to every name in the friends list and on my card. Cheap: changes only what moved.</summary>
    void RefreshNameBadges()
    {
        HookProfiles();
        var myPc = Core.Tailscale.Hostname;
        foreach (var vm in Friends)
        {
            if (vm.Info is not { } f) continue;
            var key = Profiles.Key(f.Name);
            if (!_nameProfiles.TryGetValue(key, out var p)) _nameProfiles[key] = p = Profiles.LoadFriend(f.Name);
            var shown = Profiles.ShownFor(Core.Settings, f.Name, p, myPc);
            var sig = string.Join("|", shown.Select(x => $"{x.badge.Label}/{x.badge.Icon}/{x.badge.Color}"));
            if (sig == vm.BadgeSig) continue;
            vm.BadgeSig = sig;
            vm.Badges = shown.Select(x => BadgeVm.From(x.badge, x.mine)).ToList();
            vm.HasBadges = vm.Badges.Count > 0;
        }
        var mineShown = Profiles.MineShown(Core.Settings, myPc);
        var mySig = string.Join("|", mineShown.Select(b => $"{b.Label}/{b.Icon}/{b.Color}/{b.From}"));
        if (mySig == _myNameSig) return;
        _myNameSig = mySig;
        MyNameBadges.Clear();
        foreach (var b in mineShown) MyNameBadges.Add(BadgeVm.From(b, mine: false));
        HasMyNameBadges = MyNameBadges.Count > 0;
    }

    [RelayCommand]
    void ToggleGiveBadge() => GivingBadge = !GivingBadge;

    [RelayCommand]
    void GivePresetBadge(BadgePresetVm? preset)
    {
        if (preset is null) return;
        GiveBadgeCore(preset.Label, preset.Preset.Icon, preset.Preset.Color);
    }

    [RelayCommand]
    void GiveCustomBadge()
    {
        if (GiveBadgeCore(BadgeDraft, null, null)) BadgeDraft = "";
    }

    bool GiveBadgeCore(string label, string? icon, string? color)
    {
        if (_profileOf is not { } f) return false;
        if (Core.GiveBadge(f.Name, label, icon, color) is { } why) { Toast?.Invoke("No badge given", why, "bad"); return false; }
        ShowBadges(f, Profiles.LoadFriend(f.Name));
        Toast?.Invoke("Badge given", $"{ProfileName} has {Profiles.CleanLabel(label)} now. They see it on their profile the next time their MCserver checks in with yours.", "good");
        return true;
    }

    [RelayCommand]
    void TakeBadge(BadgeVm? badge)
    {
        if (badge is null || !badge.Mine || _profileOf is not { } f) return;
        Core.TakeBadge(f.Name, badge.Label);
        ShowBadges(f, Profiles.LoadFriend(f.Name));
    }

    [RelayCommand]
    void OpenProfileMod(ProfileModVm? mod)
    {
        if (Profiles.SafePage(mod?.Mod.Url) is not { } url) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ my own profile

    bool _myProfileOpen;
    [ObservableProperty] string _myModsFilter = "";
    [ObservableProperty] string _curatedLink = "";
    [ObservableProperty] bool _myModsLoading;
    [ObservableProperty] bool _hasMyBadges;
    [ObservableProperty] bool _hasMyFavorites;
    [ObservableProperty] bool _hasMyCurated;
    [ObservableProperty] string _myModsHeader = "";
    public ObservableCollection<BadgeVm> MyBadges { get; } = new();
    public ObservableCollection<ProfileModVm> MyFavorites { get; } = new();
    public ObservableCollection<ProfileModVm> MyCurated { get; } = new();
    public ObservableCollection<MyModVm> MyMods { get; } = new();
    List<MyModVm> _myAllMods = new();

    partial void OnMyModsFilterChanged(string value) => ApplyMyModsFilter();

    [RelayCommand(AllowConcurrentExecutions = true)]
    async Task OpenMyProfile()
    {
        HookProfiles();
        _myProfileOpen = true;
        MyModsFilter = "";
        CuratedLink = "";
        LoadMyBadges();
        LoadMyPicks();
        ShowMyProfileDialog?.Invoke();
        MyModsLoading = true;
        try
        {
            var packs = MCserver.Core.Packs.ListInstalled().Where(p => p.Ready).ToList();
            var found = new Dictionary<string, (ProfileMod mod, List<string> packs)>();
            foreach (var p in packs)
            {
                var mods = await Core.ModNames.ModsOfAsync(p);
                foreach (var m in mods)
                {
                    var k = m.ProjectId ?? m.Title.ToLowerInvariant();
                    if (!found.TryGetValue(k, out var e)) found[k] = e = (m, new List<string>());
                    if (!e.packs.Contains(p.Title)) e.packs.Add(p.Title);
                }
            }
            _myAllMods = found.Values.OrderBy(v => v.mod.Title, StringComparer.OrdinalIgnoreCase).Select(v => new MyModVm
            {
                Mod = v.mod, Sub = "In " + string.Join(", ", v.packs),
                IsFavorite = Profiles.HasPick(Core.Settings.FavoriteMods, v.mod), IsCurated = Profiles.HasPick(Core.Settings.CuratedMods, v.mod),
            }).ToList();
            ApplyMyModsFilter();
        }
        catch { }
        finally { MyModsLoading = false; }
    }

    public void CloseMyProfile() => _myProfileOpen = false;

    void LoadMyBadges()
    {
        MyBadges.Clear();
        foreach (var b in Profiles.MineShown(Core.Settings, Core.Tailscale.Hostname)) MyBadges.Add(BadgeVm.From(b, mine: false));
        HasMyBadges = MyBadges.Count > 0;
    }

    void LoadMyPicks()
    {
        MyFavorites.Clear(); MyCurated.Clear();
        foreach (var m in Core.Settings.FavoriteMods) MyFavorites.Add(new ProfileModVm { Mod = m, List = "favorites" });
        foreach (var m in Core.Settings.CuratedMods) MyCurated.Add(new ProfileModVm { Mod = m, List = "curated" });
        HasMyFavorites = MyFavorites.Count > 0;
        HasMyCurated = MyCurated.Count > 0;
        foreach (var vm in _myAllMods)
        {
            vm.IsFavorite = Profiles.HasPick(Core.Settings.FavoriteMods, vm.Mod);
            vm.IsCurated = Profiles.HasPick(Core.Settings.CuratedMods, vm.Mod);
        }
    }

    void ApplyMyModsFilter()
    {
        MyMods.Clear();
        var f = MyModsFilter.Trim();
        foreach (var m in _myAllMods.Where(m => f.Length == 0 || m.Title.Contains(f, StringComparison.OrdinalIgnoreCase)))
            MyMods.Add(m);
        var n = _myAllMods.Count;
        MyModsHeader = n == 0 ? "" : f.Length > 0 && MyMods.Count != n ? $"Mods in your packs · {MyMods.Count} of {n}" : $"Mods in your packs · {n}";
    }

    [RelayCommand]
    void ToggleFavorite(MyModVm? mod) => TogglePick(mod?.Mod, Core.Settings.FavoriteMods, "favorites");

    [RelayCommand]
    void ToggleCurated(MyModVm? mod) => TogglePick(mod?.Mod, Core.Settings.CuratedMods, "curated mods");

    void TogglePick(ProfileMod? mod, List<ProfileMod> list, string what)
    {
        if (mod is null) return;
        if (Profiles.HasPick(list, mod)) Profiles.RemovePick(list, mod);
        else if (Profiles.AddPick(list, mod) is { } why) { Toast?.Invoke($"Not added to your {what}", why, "bad"); LoadMyPicks(); return; }
        Core.Settings.Save();
        LoadMyPicks();
    }

    [RelayCommand]
    void RemovePick(ProfileModVm? mod)
    {
        if (mod is null) return;
        var list = mod.List == "curated" ? Core.Settings.CuratedMods : Core.Settings.FavoriteMods;
        if (Profiles.RemovePick(list, mod.Mod)) { Core.Settings.Save(); LoadMyPicks(); }
    }

    [RelayCommand]
    Task AddCuratedLink() => AddLinkCore(Core.Settings.CuratedMods, "curated mods");

    [RelayCommand]
    Task AddFavoriteLink() => AddLinkCore(Core.Settings.FavoriteMods, "favorites");

    async Task AddLinkCore(List<ProfileMod> list, string what)
    {
        var text = CuratedLink.Trim();
        if (text.Length == 0) return;
        var mod = await Profiles.LookUpModrinthAsync(text);
        if (mod is null)
        {
            Toast?.Invoke("Mod not found", "Paste the mod's Modrinth page (like modrinth.com/mod/sodium) or its short name from that page.", "bad");
            return;
        }
        if (Profiles.AddPick(list, mod) is { } why) { Toast?.Invoke($"Not added to your {what}", why, "bad"); return; }
        Core.Settings.Save();
        CuratedLink = "";
        LoadMyPicks();
        Toast?.Invoke($"Added to your {what}", $"{mod.Title} shows on your profile for friends.", "good");
    }
}
