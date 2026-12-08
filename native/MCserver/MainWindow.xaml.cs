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
        _vm.SettingsSaved += () => SettingsOverlay.Visibility = Visibility.Collapsed;
        _vm.SkinLoaded += (png, slim) => Skin.SetSkin(png, slim);
        _vm.LogAppended += () =>
        {
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        };

        HelpSteps.ItemsSource = new[]
        {
            Tuple.Create("1", "Get Tailscale", "A free app that puts you and your friends on one private network. Everyone joins the same one; the host invites friends from the Tailscale website."),
            Tuple.Create("2", "Install the same pack", "Find a modpack in Find packs, or import a .mrpack or a CurseForge server pack. Every friend needs the same one."),
            Tuple.Create("3", "Start hosting", "The server runs on your PC. Friends join in Minecraft with Multiplayer → Direct Connection and the address at the top."),
            Tuple.Create("4", "Hand off any time", "Done for the night? Click Hand off next to a friend. Your world saves and moves to their PC, and they become the host."),
        };

        Loaded += async (_, _) =>
        {
            if (!_vm.Core.Settings.SeenWelcome)
            {
                HelpOverlay.Visibility = Visibility.Visible;
                _vm.Core.Settings.SeenWelcome = true;
                _vm.Core.Settings.Save();
            }
            _vm.ShowModsTab += () => Tabs.SelectedIndex = 1;
            SetUpAnimations();
            _vm.ShowVersionDialog += () => VersionOverlay.Visibility = Visibility.Visible;
            _vm.QuitForUpdate += Close;
            if (Array.IndexOf(args, "--updated") >= 0) ShowToast("Updated", $"You're on the newest MCserver ({_vm.Version}).", "good");
            await _vm.InitAsync();
            var show = Array.IndexOf(args, "--show");
            if (show >= 0 && show + 1 < args.Length)
            {
                HelpOverlay.Visibility = Visibility.Collapsed;
                if (args[show + 1] == "settings") Settings_Click(this, new RoutedEventArgs());
                if (args[show + 1] == "friend") AddFriend_Click(this, new RoutedEventArgs());
                if (args[show + 1] == "launchers") Tabs.SelectedIndex = 2;
                if (args[show + 1] == "mods") Tabs.SelectedIndex = 1;
            }
            if (_snapshotPath is not null) await SnapshotAndExit(_snapshotPath);
        };
        Closing += async (_, e) =>
        {
            if (_vm.Core.Server.Running && _vm.Core.Handoff.LocalHost is not null)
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

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        _vm.LoadSettingsForm();
        SettingsOverlay.Visibility = Visibility.Visible;
    }
    void SettingsClose_Click(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;
    void AddFriend_Click(object sender, RoutedEventArgs e) => FriendOverlay.Visibility = Visibility.Visible;
    void FriendClose_Click(object sender, RoutedEventArgs e) => FriendOverlay.Visibility = Visibility.Collapsed;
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
        foreach (var overlay in new FrameworkElement[] { HelpOverlay, SettingsOverlay, FriendOverlay, VersionOverlay })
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

