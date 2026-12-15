using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCserver.UI;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace MCserver;

public partial class MainWindow : FluentWindow
{
    readonly MainViewModel _vm;
    readonly SnackbarService _snacks = new();
    readonly string? _snapshotPath;
    bool _quitting;
    /// <summary>FM mode: load, then hide in the tray.</summary>
    public bool StartHidden { get; set; }

    public MainWindow(string[] args)
    {
        InitializeComponent();
        // --snapshot <file.png>: render the window to an image and quit (used to check the look).
        var i = Array.IndexOf(args, "--snapshot");
        if (i >= 0 && i + 1 < args.Length) _snapshotPath = args[i + 1];

        _vm = new MainViewModel(a => Dispatcher.InvokeAsync(a).Task);
        DataContext = _vm;
        _snacks.SetSnackbarPresenter(Snackbars);
        _snacks.DefaultTimeOut = TimeSpan.FromSeconds(5);

        _vm.Toast += ShowToast;
        // FM (Praeco's app) drives MCserver through LocalLink v2 and lends it its theme.
        FmLook.Apply(_vm.Core.Settings);
        var fm = new FmApi(_vm, ShowFromTray, () => QuitApp(true), () => { FmLook.Apply(_vm.Core.Settings); _vm.NotifyThemeChanged(); });
        MCserver.Core.LocalLink.V2 = fm.HandleAsync;
        _vm.ThemeChanged += () => FmLook.Apply(_vm.Core.Settings);
        // 0.9.13: the side panels fold in and out (double-click the gap) and resize (drag it).
        _left = new Fold(LeftCol, LeftTilt, LeftHandle, 270, () => _vm.Core.Settings.LeftPanelWidth, w => _vm.Core.Settings.LeftPanelWidth = w,
            () => _vm.Core.Settings.LeftFolded, f => _vm.Core.Settings.LeftFolded = f, () => _vm.Core.Settings.Save());
        _right = new Fold(RightCol, RightTilt, RightHandle, 350, () => _vm.Core.Settings.RightPanelWidth, w => _vm.Core.Settings.RightPanelWidth = w,
            () => _vm.Core.Settings.RightFolded, f => _vm.Core.Settings.RightFolded = f, () => _vm.Core.Settings.Save());
        // Follow the clock in Auto (night and day, 0.9.12).
        _lookClock.Tick += (_, _) => { if (FmLook.FollowsClock(_vm.Core.Settings)) FmLook.Apply(_vm.Core.Settings); _vm.RefreshLook(); };
        _lookClock.Start();
        _vm.SettingsSaved += () => SettingsOverlay.Visibility = Visibility.Collapsed;
        _vm.SkinLoaded += (png, slim) => Skin.SetSkin(png, slim);
        _vm.LogAppended += () =>
        {
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        };

        HelpSteps.ItemsSource = new[]
        {
            Tuple.Create("1", "Get Tailscale", "A free app that puts you and your friends on one private network. Everyone joins the same one; the host invites friends from the Tailscale website."),
            Tuple.Create("2", "Install the same pack", "Find a modpack in Find packs, import a modpack file (.mrpack, CurseForge modpack or server pack), or turn a launcher's modpack into one on the Launchers tab. Every friend needs the same one."),
            Tuple.Create("3", "Start hosting", "The server runs on your PC. Friends join in Minecraft with Multiplayer → Direct Connection and the address at the top."),
            Tuple.Create("4", "Hand off any time", "Done for the night? Click Hand off next to a friend. Your world saves and moves to their PC, and they become the host."),
        };

        Loaded += async (_, _) =>
        {
            if (StartHidden)
            {
                // Loaded runs inside Show(), so hide once Show() has finished. Changing ShowInTaskbar
                // re-shows a window, so set everything first and hide last.
                _ = Dispatcher.BeginInvoke(() =>
                {
                    ShowInTaskbar = true;
                    ShowActivated = true;
                    Hide();
                    Left = Math.Max(0, (SystemParameters.WorkArea.Width - Width) / 2);
                    Top = Math.Max(0, (SystemParameters.WorkArea.Height - Height) / 2);
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            if (!StartHidden) MaybeShowWhatsNew();
            if (!_vm.Core.Settings.SeenWelcome && !StartHidden)
            {
                HelpOverlay.Visibility = Visibility.Visible;
                _vm.Core.Settings.SeenWelcome = true;
                _vm.Core.Settings.Save();
            }
            _vm.ShowModsTab += () => Tabs.SelectedIndex = 1;
            SetUpAnimations();
            _vm.ShowVersionDialog += () => VersionOverlay.Visibility = Visibility.Visible;
            _vm.ShowHistoryDialog += () => HistoryOverlay.Visibility = Visibility.Visible;
            _vm.ShowNewPackDialog += () =>
            {
                NewPackOverlay.Visibility = Visibility.Visible;
                Dispatcher.BeginInvoke(() => NewPackNameBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            };
            _vm.CloseNewPackDialog += () => NewPackOverlay.Visibility = Visibility.Collapsed;
            _vm.ShowShareDialog += () => ShareOverlay.Visibility = Visibility.Visible;
            _vm.CloseShareDialog += () => ShareOverlay.Visibility = Visibility.Collapsed;
            // 0.9.21: friend profiles, and my own.
            _vm.ShowProfileDialog += () => ProfileOverlay.Visibility = Visibility.Visible;
            _vm.ShowMyProfileDialog += () => MyProfileOverlay.Visibility = Visibility.Visible;
            MyProfileOverlay.IsVisibleChanged += (_, e) => { if (e.NewValue is false) _vm.CloseMyProfile(); };
            // 0.9.26: a mod's photos and details, from the Mods tab's list.
            _vm.ShowModDetailsDialog += () => ModDetailsOverlay.Visibility = Visibility.Visible;
            PreviewKeyDown += (_, e) =>
            {
                if (ModDetailsOverlay.Visibility != Visibility.Visible) return;
                if (e.Key == Key.Escape) ModDetailsOverlay.Visibility = Visibility.Collapsed;
                else if (e.Key == Key.Left) _vm.PrevModPhotoCommand.Execute(null);
                else if (e.Key == Key.Right) _vm.NextModPhotoCommand.Execute(null);
                else return;
                e.Handled = true;
            };
            // Steam-style friend pop-ups: a snackbar when the window is up, a Windows notification when it isn't.
            _notifier = new Notifier(() => IsVisible && WindowState != WindowState.Minimized, ShowToast,
                slug => { ShowFromTray("packs"); _vm.FocusPack(slug); }, () => QuitApp(false));
            _vm.FriendNotify += e => _notifier.Show(e);
            Closed += (_, _) => _notifier?.Dispose();
            // 0.9.15: really exit for an update (the new copy waits for this process, then opens).
            _vm.QuitForUpdate += () => { QuitApp(true); if (!_vm.Core.Server.Running) Application.Current.Shutdown(); };
            if (Array.IndexOf(args, "--updated") >= 0) ShowToast("Updated", $"You're on the newest MCserver ({_vm.Version}).", "good");
            await _vm.InitAsync();
            if (_snapshotPath is null)
            {
                if (MCserver.Core.TailscaleInvites.ParseJoinCode(string.Join(" ", args)) is { } argCode) await OfferJoinCodeAsync(argCode, fromArgs: true);
                await OfferClipboardJoinAsync();
                Activated += async (_, _) => await OfferClipboardJoinAsync();
            }
            var show = Array.IndexOf(args, "--show");
            if (show >= 0 && show + 1 < args.Length)
            {
                HelpOverlay.Visibility = Visibility.Collapsed;
                if (args[show + 1] == "settings") Settings_Click(this, new RoutedEventArgs());
                if (args[show + 1] == "friend") AddFriend_Click(this, new RoutedEventArgs());
                if (args[show + 1] == "launchers") Tabs.SelectedIndex = 2;
                if (args[show + 1] == "mods") Tabs.SelectedIndex = 1;
                if (args[show + 1].StartsWith("modfix"))
                {
                    Tabs.SelectedIndex = 1;
                    for (int t = 0; t < 60 && (_vm.PackMods.Count == 0 || _vm.ModsLoading); t++) await Task.Delay(250);
                    await _vm.ShowModFixDemoAsync(args[show + 1].Length > 7 ? args[show + 1][7..] : null);
                }
                if (args[show + 1] == "newpack") await _vm.OpenNewPackCommand.ExecuteAsync(null);
                if (args[show + 1] == "history" && _vm.Packs.FirstOrDefault() is { } hp) _vm.OpenHistoryCommand.Execute(hp);
                if (args[show + 1] == "share" && (_vm.Packs.FirstOrDefault(p => !_vm.Core.ShareOf(p.Pack.Slug).Everyone) ?? _vm.Packs.FirstOrDefault()) is { } sp) _vm.OpenShareCommand.Execute(sp);
            }
            // --skin-demo <dir> (with --snapshot): paint a demo skin in the editor and save screenshots there.
            var demo = Array.IndexOf(args, "--skin-demo");
            if (_snapshotPath is not null && demo >= 0 && demo + 1 < args.Length) { await SkinDemo.RunAsync(this, _vm, args[demo + 1]); return; }
            if (_snapshotPath is not null) await SnapshotAndExit(_snapshotPath);
        };
        Closing += async (_, e) =>
        {
            // In FM mode the window is just one view; closing it keeps MCserver running in the tray.
            if (FmApi.FmMode && !_quitting && _snapshotPath is null)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            // Friends still playing? Pass the host to the best PC instead of ending their game.
            if (_vm.Core.Handoff.LocalHost is not null && _vm.PickNextHost() is { } next)
            {
                e.Cancel = true;
                Hide();
                var passed = await _vm.PassHostAsync(next);
                if (!passed) await _vm.Core.Server.StopAsync();
                Application.Current.Shutdown();
                return;
            }
            if (_vm.Core.Server.Running && _vm.Core.Handoff.LocalHost is not null && !_quitConfirmed)
            {
                var r = System.Windows.MessageBox.Show("You're hosting right now. Close MCserver and stop the server?\n\nTip: hand off to a friend first so they can keep playing.",
                    "MCserver", System.Windows.MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != System.Windows.MessageBoxResult.OK) { e.Cancel = true; return; }
            }
            if (_vm.Core.Server.Running)
            {
                e.Cancel = true;
                Hide();
                await _vm.Core.Server.StopAsync();
                Application.Current.Shutdown();
            }
        };
    }

    bool _quitConfirmed;
    Notifier? _notifier;

    /// <summary>Quit for real (tray Quit, FM's /v2/quit, or an update restart).</summary>
    public void QuitApp(bool confirmed)
    {
        _quitting = true;
        _quitConfirmed = confirmed;
        if (!IsVisible && !confirmed && _vm.Core.Server.Running) ShowFromTray(null);
        Close();
        // If the close was cancelled (they kept hosting), stay in the tray as before.
        _quitting = false;
        _quitConfirmed = false;
    }

    /// <summary>0.9.16: after an update, say once what changed (in FM mode, the first time the window comes up).</summary>
    void MaybeShowWhatsNew()
    {
        if (_snapshotPath is not null) return;
        var st = _vm.Core.Settings;
        var current = MCserver.Core.AppInfo.Version;
        if (st.LastSeenVersion == current) return;
        var notes = MCserver.Core.WhatsNew.ToShow(st.LastSeenVersion, current, existingUser: st.SeenWelcome);
        st.LastSeenVersion = current;
        st.Save();
        if (notes.Count == 0) return;
        WhatsNewTitle.Text = $"What's new in MCserver {current}";
        WhatsNewList.ItemsSource = notes;   // newest first
        WhatsNewOverlay.Visibility = Visibility.Visible;
    }

    void WhatsNewClose_Click(object sender, RoutedEventArgs e) => WhatsNewOverlay.Visibility = Visibility.Collapsed;

    /// <summary>Bring the window up (tray "Open MCserver" or FM's /v2/window/show).</summary>
    public void ShowFromTray(string? tab)
    {
        MaybeShowWhatsNew();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true; Topmost = false;
        Tabs.SelectedIndex = tab switch { "packs" => 0, "mods" => 1, "launchers" => 2, "log" => 3, _ => Tabs.SelectedIndex };
    }

    void ShowToast(string title, string body, string kind)
    {
        var (appearance, icon) = kind switch
        {
            "good" => (ControlAppearance.Success, SymbolRegular.CheckmarkCircle24),
            "bad" => (ControlAppearance.Danger, SymbolRegular.ErrorCircle24),
            _ => (ControlAppearance.Secondary, SymbolRegular.Info24),
        };
        _snacks.Show(title, body, appearance, new SymbolIcon(icon), TimeSpan.FromSeconds(kind == "bad" ? 8 : 4));
    }

    async Task SnapshotAndExit(string path)
    {
        await Task.Delay(4000);
        var w = (int)ActualWidth; var h = (int)ActualHeight;
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x11, 0x14)), null, new Rect(0, 0, w, h));
        rtb.Render(bg);
        rtb.Render((Visual)Content);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var f = File.Create(path)) enc.Save(f);
        Application.Current.Shutdown();
    }

    void Help_Click(object sender, RoutedEventArgs e) => HelpOverlay.Visibility = Visibility.Visible;
    void EditSkin_Click(object sender, RoutedEventArgs e) => SkinEditor.Open(_vm, this);
    /// <summary>The Me panel (3D character, name, Edit skin), for the skin demo's screenshot.</summary>
    readonly System.Windows.Threading.DispatcherTimer _lookClock = new() { Interval = TimeSpan.FromMinutes(1) };
    Fold? _left, _right;

    /// <summary>
    /// 0.9.13: one side panel's fold. Double-click its handle: it swings shut (turns edge-on while
    /// its column closes), or back open to the width it had. Dragging the handle resizes it; dragging
    /// it nearly shut folds it. Width and folded state are saved.
    /// </summary>
    sealed class Fold
    {
        const double OpenAngle = 14, ShutAngle = 80, SnapShut = 90;
        static readonly TimeSpan Time = TimeSpan.FromMilliseconds(220);
        readonly ColumnDefinition _col;
        readonly TiltPanel _panel;
        readonly double _default;
        readonly Func<double?> _getWidth; readonly Action<double?> _setWidth;
        readonly Func<bool> _getFolded; readonly Action<bool> _setFolded;
        readonly Action _save;
        double _from, _to, _fromAngle, _toAngle;
        DateTime _start;
        bool _running;

        public Fold(ColumnDefinition col, TiltPanel panel, GridSplitter handle, double defaultWidth,
            Func<double?> getWidth, Action<double?> setWidth, Func<bool> getFolded, Action<bool> setFolded, Action save)
        {
            (_col, _panel, _default, _getWidth, _setWidth, _getFolded, _setFolded, _save) = (col, panel, defaultWidth, getWidth, setWidth, getFolded, setFolded, save);
            if (_getFolded()) { _col.Width = new GridLength(0); _panel.Angle = ShutAngle; _panel.Visibility = Visibility.Hidden; }
            else _col.Width = new GridLength(Clamp(_getWidth() ?? _default));
            handle.MouseDoubleClick += (_, e) => { e.Handled = true; Toggle(); };
            handle.DragStarted += (_, _) => { if (_getFolded()) { _setFolded(false); _panel.Angle = OpenAngle; _panel.Visibility = Visibility.Visible; } };
            handle.DragCompleted += (_, _) =>
            {
                var w = _col.ActualWidth;
                if (w < SnapShut) { _setWidth(_getWidth() ?? _default); Animate(fold: true); return; }
                _setWidth(Math.Round(w)); _save();
            };
        }

        double Clamp(double w) => Math.Clamp(w, SnapShut, _col.MaxWidth);
        double OpenWidth => Clamp(_getWidth() ?? _default);

        public void Toggle() => Animate(fold: !_getFolded());

        void Animate(bool fold)
        {
            _setFolded(fold); _save();
            _from = _col.ActualWidth; _to = fold ? 0 : OpenWidth;
            _fromAngle = _panel.Angle; _toAngle = fold ? ShutAngle : OpenAngle;
            _panel.Visibility = Visibility.Visible;
            _start = DateTime.UtcNow;
            if (!_running) { _running = true; CompositionTarget.Rendering += Step; }
        }

        void Step(object? sender, EventArgs e)
        {
            var t = Math.Min(1, (DateTime.UtcNow - _start).TotalMilliseconds / Time.TotalMilliseconds);
            var k = 1 - Math.Pow(1 - t, 3);   // ease out
            _col.Width = new GridLength(Math.Max(0, _from + (_to - _from) * k));
            _panel.Angle = _fromAngle + (_toAngle - _fromAngle) * k;
            if (t < 1) return;
            CompositionTarget.Rendering -= Step;
            _running = false;
            if (_getFolded()) _panel.Visibility = Visibility.Hidden;
        }
    }

    internal FrameworkElement MePanel => (FrameworkElement)Skin.Parent;
    internal SkinViewer MeSkin => Skin;

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        _vm.LoadSettingsForm();
        SettingsOverlay.Visibility = Visibility.Visible;
    }
    void SettingsClose_Click(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;
    void AddFriend_Click(object sender, RoutedEventArgs e) => FriendOverlay.Visibility = Visibility.Visible;
    void FriendClose_Click(object sender, RoutedEventArgs e) => FriendOverlay.Visibility = Visibility.Collapsed;

    bool _askingJoin;

    /// <summary>
    /// A friend's invite message on the clipboard? Ask once whether to join their network.
    /// Never joins without the Yes click.
    /// </summary>
    async Task OfferClipboardJoinAsync()
    {
        if (_askingJoin) return;
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
        if (MCserver.Core.TailscaleInvites.ParseJoinCode(text) is { } code) await OfferJoinCodeAsync(code);
    }

    /// <summary>Ask once whether to join with this code; join only on Yes.</summary>
    public async Task OfferJoinCodeAsync(string code, bool fromArgs = false)
    {
        if (_askingJoin || _vm.JoinCodeSeen(code)) return;
        _askingJoin = true;
        try
        {
            _vm.RememberJoinCode(code);
            var answer = System.Windows.MessageBox.Show(this,
                (fromArgs ? "You opened a friend's MCserver invite." : "You copied a friend's MCserver invite.") + "\n\nJoin your friend's Minecraft network? MCserver gets Tailscale for you if you don't have it.",
                "Join your friend's Minecraft network?", System.Windows.MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == System.Windows.MessageBoxResult.Yes) await _vm.JoinWithCodeAsync(code);
        }
        finally { _askingJoin = false; }
    }

    void SaveInviteKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SaveInviteKey(InviteKeyBox.Password)) InviteKeyBox.Clear();
    }
    void Overlay_MouseDown(object sender, MouseButtonEventArgs e) => ((UIElement)sender).Visibility = Visibility.Collapsed;
    void HelpClose_Click(object sender, RoutedEventArgs e) => HelpOverlay.Visibility = Visibility.Collapsed;
    void HelpOverlay_MouseDown(object sender, MouseButtonEventArgs e) => HelpOverlay.Visibility = Visibility.Collapsed;
    void HelpCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    void ModSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.SearchModsCommand.Execute(null);
    }

    // ------------------------------------------------------------------ motion

    static readonly Duration Quick = new(TimeSpan.FromMilliseconds(180));
    static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>Tabs slide in gently and dialogs fade in, so nothing just pops.</summary>
    void SetUpAnimations()
    {
        Tabs.SelectionChanged += (s, e) =>
        {
            if (e.OriginalSource != Tabs || Tabs.SelectedItem is not TabItem { Content: FrameworkElement content }) return;
            Enter(content, 10);
        };
        foreach (var overlay in new FrameworkElement[] { HelpOverlay, SettingsOverlay, FriendOverlay, VersionOverlay, HistoryOverlay, NewPackOverlay, ShareOverlay, ProfileOverlay, MyProfileOverlay, ModDetailsOverlay })
            overlay.IsVisibleChanged += (s, e) =>
            {
                if (e.NewValue is not true) return;
                overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Quick) { EasingFunction = Ease });
                if (overlay is Panel { Children.Count: > 0 } p && p.Children[0] is FrameworkElement card) Enter(card, 14);
            };
    }

    static void Enter(FrameworkElement el, double fromY)
    {
        if (el.RenderTransform is not TranslateTransform tt) el.RenderTransform = tt = new TranslateTransform();
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Quick) { EasingFunction = Ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, Quick) { EasingFunction = Ease });
    }

    void VersionClose_Click(object sender, RoutedEventArgs e) => VersionOverlay.Visibility = Visibility.Collapsed;
    void HistoryClose_Click(object sender, RoutedEventArgs e) => HistoryOverlay.Visibility = Visibility.Collapsed;
    void NewPackClose_Click(object sender, RoutedEventArgs e) => NewPackOverlay.Visibility = Visibility.Collapsed;
    void ShareClose_Click(object sender, RoutedEventArgs e) => ShareOverlay.Visibility = Visibility.Collapsed;
    void ProfileClose_Click(object sender, RoutedEventArgs e) => ProfileOverlay.Visibility = Visibility.Collapsed;
    void MyProfileClose_Click(object sender, RoutedEventArgs e) => MyProfileOverlay.Visibility = Visibility.Collapsed;
    void ModDetailsClose_Click(object sender, RoutedEventArgs e) => ModDetailsOverlay.Visibility = Visibility.Collapsed;

    void BadgeDraft_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        // The binding updates on each key, so the draft is current.
        _vm.GiveCustomBadgeCommand.Execute(null);
        e.Handled = true;
    }

    void NewPackName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.CreateNewPackCommand.Execute(null);
    }

    void FindPack_Click(object sender, RoutedEventArgs e)
    {
        Tabs.SelectedIndex = 0;
        SearchBox.Focus();
    }

    void AddFromFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement b && b.ContextMenu is { } m)
        {
            m.PlacementTarget = b;
            m.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            m.DataContext = DataContext;
            m.IsOpen = true;
        }
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.SearchCommand.Execute(null);
    }

    void Command_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.SendCommandCommand.Execute(null);
    }

    void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.SaveNameCommand.Execute(null);
        else if (e.Key == Key.Escape) _vm.CancelNameCommand.Execute(null);
    }
}

