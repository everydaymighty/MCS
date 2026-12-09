using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCserver.Core;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace MCserver.UI;

/// <summary>A tile in the saved skins strip.</summary>
public class SavedSkinItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public BitmapSource? Thumb { get; init; }
    public bool InUse { get; init; }
}

/// <summary>
/// The skin editor: paint the 64x64 texture flat or right on the 3D character, save skins,
/// and wear one (the Me panel, FM's /v2/skin and friends' MCserver then show it).
/// </summary>
public partial class SkinEditor : FluentWindow
{
    static SkinEditor? _open;

    /// <summary>Open the editor (or bring the open one to the front).</summary>
    public static SkinEditor Open(MainViewModel vm, Window? owner)
    {
        if (_open is { } w)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            return w;
        }
        _open = new SkinEditor(vm);
        if (owner is { IsVisible: true }) _open.Owner = owner;
        else _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
        return _open;
    }

    const double ShadeStep = 0.12;
    static readonly string[] Groups = { "Head", "Body", "Right arm", "Left arm", "Right leg", "Left leg" };
    static readonly string[] PaletteHex =
    {
        "#FFFFFF", "#C8C8C8", "#8A8A8A", "#4A4A4A", "#1E1E1E", "#000000", "#F2C9A1", "#D9A066", "#B5764A",
        "#7A4A2A", "#4A2C1A", "#E53935", "#B71C1C", "#FB8C00", "#FDD835", "#7CB342", "#2E7D32", "#26A69A",
        "#29B6F6", "#1E88E5", "#283593", "#8E24AA", "#EC407A", "#6D4C41", "#90A4AE", "#37474F",
    };

    readonly MainViewModel _vm;
    readonly SkinDoc _doc = new();
    readonly List<Color> _recent = new();
    SkinTool _tool = SkinTool.Pencil;
    bool _mirror;
    bool _paintOuter;
    Color _color = Color.FromRgb(0xE5, 0x39, 0x35);
    double _h, _s, _v;
    string? _currentId;
    bool _suppressSelect;
    (int x, int y)? _last;
    Point? _last3d;
    bool _stroking;
    bool _strokeLayerHint;

    public SkinDoc Doc => _doc;

    public SkinEditor(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Canvas.Doc = _doc;
        Canvas.Paint += OnCanvasPaint;
        Preview.EditorMode = true;
        Preview.SetTexture(_doc.BigBrush, _doc.Slim);
        Preview.Paint += OnPreviewPaint;

        foreach (var g in Groups)
        {
            var t = new ToggleButton { Content = g, IsChecked = true, Style = (Style)Resources["Chip"], Margin = new Thickness(0, 0, 6, 6), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), ToolTip = $"Show the {g.ToLowerInvariant()} in 3D" };
            t.Click += (_, _) =>
            {
                if (t.IsChecked == true) Preview.HiddenGroups.Remove(g); else Preview.HiddenGroups.Add(g);
                Preview.Rebuild();
            };
            PartToggles.Children.Add(t);
        }
        foreach (var hex in PaletteHex) PalettePanel.Children.Add(MakeSwatch((Color)ColorConverter.ConvertFromString(hex)));

        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += (_, e) => { if (e.Key == Key.Space) Preview.SpinWithLeft = false; };
        Deactivated += (_, _) => Preview.SpinWithLeft = false;
        Closing += (_, e) =>
        {
            if (_doc.Dirty && !Confirm("Close the skin editor? Your changes since the last save will be lost.")) e.Cancel = true;
        };
        // Throttle: the bitmaps (flat and 3D) are refreshed at most once per frame however fast you paint.
        EventHandler frame = (_, _) => { if (_doc.NeedsFlush) _doc.Flush(); };
        Loaded += (_, _) => CompositionTarget.Rendering += frame;
        Closed += (_, _) => CompositionTarget.Rendering -= frame;

        SetTool(SkinTool.Pencil);
        SetPaintLayer(false);
        SetSlimButtons();
        SetColor(_color, remember: false);
        UpdateUndo();
        RefreshSaved();

        // Start from the skin being worn: a saved one opens as itself, else the current (Mojang) skin.
        if (Skins.UsingId is { } wornId && Skins.ReadPng(wornId) is { } upng && SkinImage.Decode(upng) is { } upx)
        {
            var s = Skins.List().First(x => x.Id == wornId);
            LoadSkin(upx, s.Slim, s.Name, s.Id, undoable: false);
        }
        else if (_vm.SkinPng is { } png && SkinImage.Decode(png) is { } px) LoadSkin(px, _vm.SkinSlim, "My skin", null, undoable: false);
        else LoadSkin(Template(false), false, "My skin", null, undoable: false);
    }

    // ------------------------------------------------------------------ loading

    internal void LoadSkin(byte[] px, bool slim, string name, string? id, bool undoable = true)
    {
        _doc.Load(px, slim, undoable);
        _doc.Dirty = false;
        _currentId = id;
        NameBox.Text = name;
        Preview.SetTexture(_doc.BigBrush, slim);
        Canvas.LayoutChanged();
        SetSlimButtons();
        UpdateUndo();
        SelectSaved(id);
    }

    bool Confirm(string text) =>
        System.Windows.MessageBox.Show(this, text, "Skin editor", System.Windows.MessageBoxButton.OKCancel, MessageBoxImage.Question) == System.Windows.MessageBoxResult.OK;

    void Hint(string text) => SavedHint.Text = text;

    async Task StartFromAsync(string mojangName, bool slim, string name)
    {
        if (_doc.Dirty && !Confirm("Start over? Your changes since the last save will be lost.")) return;
        byte[]? px = null;
        try { if (await MinecraftClient.FetchSkinAsync(mojangName) is { } sk) px = SkinImage.Decode(sk.Png); } catch { }
        LoadSkin(px ?? Template(slim), slim, name, null);
        _doc.Dirty = true;
    }

    void StartCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_doc.Dirty && !Confirm("Start over? Your changes since the last save will be lost.")) return;
        if (_vm.SkinPng is { } png && SkinImage.Decode(png) is { } px) { LoadSkin(px, _vm.SkinSlim, "My skin", null); _doc.Dirty = true; }
        else Hint("Your skin hasn't loaded. Set your Minecraft name, or start from Steve.");
    }

    async void StartSteve_Click(object sender, RoutedEventArgs e) => await StartFromAsync("MHF_Steve", false, "Steve");
    async void StartAlex_Click(object sender, RoutedEventArgs e) => await StartFromAsync("MHF_Alex", true, "Alex");

    void StartBlank_Click(object sender, RoutedEventArgs e)
    {
        if (_doc.Dirty && !Confirm("Start over? Your changes since the last save will be lost.")) return;
        var px = new byte[64 * 64 * 4];
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                if (SkinLayout.PartAt(x, y, _doc.Slim) is { Outer: false }) Set(px, x, y, 0xFFC8C8C8);
        LoadSkin(px, _doc.Slim, "New skin", null);
        _doc.Dirty = true;
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Skin PNG (*.png)|*.png", Title = "Open a Minecraft skin" };
        if (dlg.ShowDialog(this) != true) return;
        if (_doc.Dirty && !Confirm("Open this skin? Your changes since the last save will be lost.")) return;
        byte[] png;
        try { png = File.ReadAllBytes(dlg.FileName); } catch (Exception ex) { Hint("Couldn't read that file: " + ex.Message); return; }
        if (png.Length > SkinImage.MaxPngBytes) { Hint("That file is too big for a skin (64 KB at most)."); return; }
        if (SkinImage.Decode(png, out var legacy) is not { } px) { Hint("That isn't a skin: skins are 64x64 (or old 64x32) PNG files."); return; }
        LoadSkin(px, _doc.Slim, Path.GetFileNameWithoutExtension(dlg.FileName), null);
        _doc.Dirty = true;
        Hint(legacy ? "Old 64x32 skin: converted to 64x64 like Minecraft does." : "Imported.");
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Skin PNG (*.png)|*.png", FileName = SafeFileName(NameBox.Text) + ".png", Title = "Export skin" };
        if (dlg.ShowDialog(this) != true) return;
        try { File.WriteAllBytes(dlg.FileName, _doc.ToPng()); Hint("Exported " + Path.GetFileName(dlg.FileName) + "."); }
        catch (Exception ex) { Hint("Couldn't save: " + ex.Message); }
    }

    static string SafeFileName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Trim().Length > 0 ? s.Trim() : "skin";
    }

    // ------------------------------------------------------------------ saved skins

    public string Save()
    {
        _currentId = Skins.Save(_currentId, NameBox.Text, _doc.ToPng(), _doc.Slim);
        _doc.Dirty = false;
        RefreshSaved();
        return _currentId;
    }

    void Save_Click(object sender, RoutedEventArgs e) { Save(); Hint("Saved."); }

    void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SavedList.SelectedItem is not SavedSkinItem it) { Hint("Pick a saved skin to rename."); return; }
        Skins.Rename(it.Id, NameBox.Text);
        RefreshSaved();
        Hint("Renamed.");
    }

    void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (SavedList.SelectedItem is not SavedSkinItem it) { Hint("Pick a saved skin to duplicate."); return; }
        if (Skins.Duplicate(it.Id) is { } id)
        {
            RefreshSaved();
            OpenSaved(id);
            Hint("Copied. You're editing the copy.");
        }
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SavedList.SelectedItem is not SavedSkinItem it) { Hint("Pick a saved skin to delete."); return; }
        if (!Confirm($"Delete \"{it.Name}\"? This can't be undone.")) return;
        var wasUsing = it.InUse;
        Skins.Delete(it.Id);
        if (_currentId == it.Id) { _currentId = null; _doc.Dirty = true; }
        RefreshSaved();
        if (wasUsing) _vm.RefreshSkin();
        Hint(wasUsing ? "Deleted. You're wearing your Minecraft account skin again." : "Deleted.");
    }

    public void Use()
    {
        var id = Save();
        Skins.Use(id);
        RefreshSaved();
        _vm.RefreshSkin();
    }

    void Use_Click(object sender, RoutedEventArgs e) { Use(); Hint("You're wearing this skin. Friends with MCserver see it in game."); }

    void UseAccount_Click(object sender, RoutedEventArgs e)
    {
        Skins.Use(null);
        RefreshSaved();
        _vm.RefreshSkin();
        Hint("Back to your Minecraft account skin.");
    }

    void RefreshSaved()
    {
        var usingId = Skins.UsingId;
        var items = Skins.List().Select(s => new SavedSkinItem
        {
            Id = s.Id, Name = s.Name, InUse = s.Id == usingId,
            Thumb = Skins.ReadPng(s.Id) is { } png && SkinImage.Decode(png) is { } px ? Thumb(px, s.Slim) : null,
        }).ToList();
        _suppressSelect = true;
        SavedList.ItemsSource = items;
        SavedList.SelectedItem = items.FirstOrDefault(i => i.Id == _currentId);
        _suppressSelect = false;
        AccountSkinButton.IsEnabled = usingId is not null;
        if (items.Count == 0) Hint("Nothing saved yet. Save keeps this skin here; Use this skin wears it.");
        else if (SavedHint.Text.StartsWith("Nothing saved")) Hint("");
    }

    void SelectSaved(string? id)
    {
        _suppressSelect = true;
        SavedList.SelectedItem = (SavedList.ItemsSource as IEnumerable<SavedSkinItem>)?.FirstOrDefault(i => i.Id == id);
        _suppressSelect = false;
    }

    void OpenSaved(string id)
    {
        var s = Skins.List().FirstOrDefault(x => x.Id == id);
        if (s is null || Skins.ReadPng(id) is not { } png || SkinImage.Decode(png) is not { } px) return;
        LoadSkin(px, s.Slim, s.Name, id);
    }

    void SavedList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelect || SavedList.SelectedItem is not SavedSkinItem it || it.Id == _currentId) return;
        if (_doc.Dirty && !Confirm($"Open \"{it.Name}\"? Your changes since the last save will be lost."))
        {
            SelectSaved(_currentId);
            return;
        }
        OpenSaved(it.Id);
    }

    /// <summary>A 16x32 front view of the character, scaled up 2x so it stays crisp.</summary>
    public static BitmapSource Thumb(byte[] px, bool slim)
    {
        var bmp = BitmapSource.Create(16, 32, 96, 96, PixelFormats.Bgra32, null, SkinImage.FrontView(px, slim), 16 * 4);
        bmp.Freeze();
        return bmp;
    }

    // ------------------------------------------------------------------ tools

    void Tool_Click(object sender, RoutedEventArgs e) => SetTool(Enum.Parse<SkinTool>((string)((FrameworkElement)sender).Tag));

    public void SetTool(SkinTool t)
    {
        _tool = t;
        PencilTool.IsChecked = t == SkinTool.Pencil;
        EraserTool.IsChecked = t == SkinTool.Eraser;
        FillTool.IsChecked = t == SkinTool.Fill;
        PickerTool.IsChecked = t == SkinTool.Picker;
    }

    void Mirror_Click(object sender, RoutedEventArgs e) => SetMirror(MirrorToggle.IsChecked == true);

    public void SetMirror(bool on) { _mirror = on; MirrorToggle.IsChecked = on; }

    void OuterShow_Click(object sender, RoutedEventArgs e)
    {
        Preview.ShowOuter = OuterShow.IsChecked == true;
        if (!Preview.ShowOuter && _paintOuter) SetPaintLayer(false);
        Preview.Rebuild();
    }

    void PaintLayer_Click(object sender, RoutedEventArgs e) => SetPaintLayer((string)((FrameworkElement)sender).Tag == "outer");

    public void SetPaintLayer(bool outer)
    {
        _paintOuter = outer;
        PaintBase.IsChecked = !outer;
        PaintOuter.IsChecked = outer;
        if (outer && !Preview.ShowOuter) { Preview.ShowOuter = true; OuterShow.IsChecked = true; Preview.Rebuild(); }
    }

    void Arms_Click(object sender, RoutedEventArgs e) => SetSlim((string)((FrameworkElement)sender).Tag == "slim");

    public void SetSlim(bool slim)
    {
        if (_doc.Slim != slim) { _doc.Slim = slim; _doc.Dirty = true; Preview.SetTexture(_doc.BigBrush, slim); Canvas.LayoutChanged(); }
        SetSlimButtons();
    }

    void SetSlimButtons() { ClassicArms.IsChecked = !_doc.Slim; SlimArms.IsChecked = _doc.Slim; }

    void Undo_Click(object sender, RoutedEventArgs e) { _doc.Undo(); UpdateUndo(); }
    void Redo_Click(object sender, RoutedEventArgs e) { _doc.Redo(); UpdateUndo(); }
    void UpdateUndo() { UndoButton.IsEnabled = _doc.CanUndo; RedoButton.IsEnabled = _doc.CanRedo; }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.S) { Save(); Hint("Saved."); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBoxBase) return;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Z when ctrl && shift: case Key.Y when ctrl: _doc.Redo(); UpdateUndo(); break;
            case Key.Z when ctrl: _doc.Undo(); UpdateUndo(); break;
            case Key.B when !ctrl: SetTool(SkinTool.Pencil); break;
            case Key.E when !ctrl: SetTool(SkinTool.Eraser); break;
            case Key.G when !ctrl: SetTool(SkinTool.Fill); break;
            case Key.I when !ctrl: SetTool(SkinTool.Picker); break;
            case Key.M when !ctrl: SetMirror(!_mirror); break;
            case Key.Space: Preview.SpinWithLeft = true; break;
            default: return;
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------ painting

    void OnCanvasPaint(int x, int y, int phase, MouseEventArgs e)
    {
        if (phase == 3) { ShowHover(x, y); return; }
        if (phase == 2) { EndStroke(); return; }
        if (phase == 0) { BeginStroke(); _last = null; }
        if (!_stroking) return;
        // Fast drags skip pixels between mouse events: paint the line between them.
        if (_last is { } l && phase == 1 && Continuous())
        {
            int dx = Math.Abs(x - l.x), dy = -Math.Abs(y - l.y), sx = l.x < x ? 1 : -1, sy = l.y < y ? 1 : -1, err = dx + dy;
            int cx = l.x, cy = l.y;
            while (true)
            {
                if (cx != l.x || cy != l.y) ApplyAt(cx, cy, false);
                if (cx == x && cy == y) break;
                var e2 = 2 * err;
                if (e2 >= dy) { err += dy; cx += sx; }
                if (e2 <= dx) { err += dx; cy += sy; }
            }
        }
        else if (_last != (x, y)) ApplyAt(x, y, phase == 0);
        _last = (x, y);
        ShowHover(x, y);
    }

    bool Continuous() => !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && _tool is SkinTool.Pencil or SkinTool.Eraser;

    void OnPreviewPaint(Point p, int phase)
    {
        if (phase == 3)
        {
            var hv = Preview.HitPixel(p, _paintOuter);
            Canvas.Hover = hv is { } h ? (h.x, h.y) : null;
            if (hv is { } h2) ShowHover(h2.x, h2.y); else HoverLabel.Text = "";
            return;
        }
        if (phase == 2) { EndStroke(); _last3d = null; return; }
        if (phase == 0) { BeginStroke(); _last = null; _last3d = null; }
        if (!_stroking) return;
        // Sample the screen path every couple of pixels so quick strokes on the model stay solid.
        var from = _last3d ?? p;
        var steps = Math.Max(1, (int)((p - from).Length / 2));
        for (int i = 1; i <= steps; i++)
        {
            var q = from + (p - from) * (i / (double)steps);
            var hit = PickMode() ? Preview.HitPixel(q, null, _doc.IsOpaque) : Preview.HitPixel(q, _paintOuter);
            if (hit is { } h && _last != (h.x, h.y)) { ApplyAt(h.x, h.y, phase == 0 && i == 1); _last = (h.x, h.y); Canvas.Hover = (h.x, h.y); }
            if (phase == 0) break;
        }
        _last3d = p;
    }

    bool PickMode() => _tool == SkinTool.Picker || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

    /// <summary>One click of the current tool on a pixel, as its own undo step (also used by the demo).</summary>
    public void Click(int x, int y) { BeginStroke(); ApplyAt(x, y, true); EndStroke(); }

    /// <summary>One drag of the current tool over these pixels, one undo step.</summary>
    public void Drag(IEnumerable<(int x, int y)> pixels)
    {
        BeginStroke();
        var first = true;
        foreach (var (x, y) in pixels) { ApplyAt(x, y, first); first = false; }
        EndStroke();
    }

    /// <summary>Shift/Ctrl+click without the keyboard: darken (amount &lt; 0) or lighten pixels, one undo step.</summary>
    public void ShadeClick(IEnumerable<(int x, int y)> pixels, double amount)
    {
        BeginStroke();
        foreach (var (x, y) in pixels) _doc.Shade(x, y, amount, _mirror);
        EndStroke();
    }

    void BeginStroke() { _doc.BeginStroke(); _stroking = true; _strokeLayerHint = false; }

    void EndStroke()
    {
        if (!_stroking) return;
        _stroking = false;
        _doc.EndStroke();
        _doc.Flush();
        UpdateUndo();
    }

    /// <summary>Use the current tool on one pixel (modifier keys: Alt picks, Shift darkens, Ctrl lightens).</summary>
    public void ApplyAt(int x, int y, bool first)
    {
        var mods = Keyboard.Modifiers;
        if (PickMode())
        {
            if (_doc.IsPaintable(x, y) && _doc.IsOpaque(x, y)) SetColor(SkinDoc.ColorOf(_doc.Get(x, y) | 0xFF000000), remember: false);
            return;
        }
        if (mods.HasFlag(ModifierKeys.Shift)) { _doc.Shade(x, y, -ShadeStep, _mirror); return; }
        if (mods.HasFlag(ModifierKeys.Control)) { _doc.Shade(x, y, ShadeStep, _mirror); return; }
        switch (_tool)
        {
            case SkinTool.Fill:
                if (first) { _doc.Fill(x, y, SkinDoc.Argb(_color), false, _mirror); Remember(_color); }
                break;
            case SkinTool.Eraser:
                if (!_doc.Paint(x, y, 0, true, _mirror) && _doc.IsPaintable(x, y) && !_strokeLayerHint)
                {
                    _strokeLayerHint = true;
                    Hint("The eraser clears the outer layer only. The base layer can't have holes: paint over it instead.");
                }
                break;
            default:
                _doc.Paint(x, y, SkinDoc.Argb(_color), false, _mirror);
                if (first) Remember(_color);
                break;
        }
    }

    void ShowHover(int x, int y)
    {
        if (SkinLayout.FaceAt(x, y, _doc.Slim) is { } f)
            HoverLabel.Text = $"{f.part.Name} · {f.face} · {x}, {y}" + (_mirror && SkinLayout.Mirror(x, y, _doc.Slim) is { } m ? $"  ↔ {m.x}, {m.y}" : "");
        else HoverLabel.Text = $"Not used by the game · {x}, {y}";
    }

    // ------------------------------------------------------------------ colour

    public Color CurrentColor => _color;

    public void SetColor(Color c, bool remember = true)
    {
        c.A = 255;
        _color = c;
        RgbToHsv(c, out var h, out _s, out _v);
        if (_s > 0.001 && _v > 0.001) _h = h;   // greys keep the hue you were on
        CurrentSwatch.Background = new SolidColorBrush(c);
        HexBox.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        UpdatePicker();
        if (remember) Remember(c);
    }

    void UpdatePicker()
    {
        SvHue.Fill = new SolidColorBrush(HsvToRgb(_h, 1, 1));
        double w = Math.Max(1, SvBox.ActualWidth), hgt = Math.Max(1, SvBox.ActualHeight);
        System.Windows.Controls.Canvas.SetLeft(SvDot, _s * w - 6);
        System.Windows.Controls.Canvas.SetTop(SvDot, (1 - _v) * hgt - 6);
        System.Windows.Controls.Canvas.SetTop(HueMark, _h / 360 * Math.Max(1, HueBar.ActualHeight) - 3);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Dispatcher.BeginInvoke(UpdatePicker, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    bool _svDrag, _hueDrag;

    void Sv_Down(object sender, MouseButtonEventArgs e) { _svDrag = true; SvBox.CaptureMouse(); SvPick(e.GetPosition(SvBox)); }
    void Sv_Move(object sender, MouseEventArgs e) { if (_svDrag) SvPick(e.GetPosition(SvBox)); }
    void Sv_Up(object sender, MouseButtonEventArgs e) { _svDrag = false; SvBox.ReleaseMouseCapture(); Remember(_color); }

    void SvPick(Point p)
    {
        _s = Math.Clamp(p.X / SvBox.ActualWidth, 0, 1);
        _v = Math.Clamp(1 - p.Y / SvBox.ActualHeight, 0, 1);
        ApplyHsv();
    }

    void Hue_Down(object sender, MouseButtonEventArgs e) { _hueDrag = true; HueBar.CaptureMouse(); HuePick(e.GetPosition(HueBar)); }
    void Hue_Move(object sender, MouseEventArgs e) { if (_hueDrag) HuePick(e.GetPosition(HueBar)); }
    void Hue_Up(object sender, MouseButtonEventArgs e) { _hueDrag = false; HueBar.ReleaseMouseCapture(); Remember(_color); }

    void HuePick(Point p)
    {
        _h = Math.Clamp(p.Y / HueBar.ActualHeight, 0, 0.9999) * 360;
        ApplyHsv();
    }

    void ApplyHsv()
    {
        _color = HsvToRgb(_h, _s, _v);
        CurrentSwatch.Background = new SolidColorBrush(_color);
        HexBox.Text = $"#{_color.R:X2}{_color.G:X2}{_color.B:X2}";
        UpdatePicker();
    }

    void HexBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { ApplyHex(); Keyboard.ClearFocus(); } }
    void HexBox_LostFocus(object sender, RoutedEventArgs e) => ApplyHex();

    void ApplyHex()
    {
        var t = HexBox.Text.Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        if (t.Length == 7 && uint.TryParse(t[1..], System.Globalization.NumberStyles.HexNumber, null, out var v))
            SetColor(SkinDoc.ColorOf(0xFF000000 | v));
        else HexBox.Text = $"#{_color.R:X2}{_color.G:X2}{_color.B:X2}";
    }

    void Remember(Color c)
    {
        _recent.Remove(c);
        _recent.Insert(0, c);
        if (_recent.Count > 10) _recent.RemoveAt(_recent.Count - 1);
        RecentPanel.Children.Clear();
        foreach (var r in _recent) RecentPanel.Children.Add(MakeSwatch(r));
    }

    Border MakeSwatch(Color c)
    {
        var b = new Border { Style = (Style)Resources["Swatch"], Background = new SolidColorBrush(c), ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}" };
        b.MouseLeftButtonUp += (_, _) => SetColor(c, remember: false);
        return b;
    }

    static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        v = max; s = max == 0 ? 0 : d / max;
        if (d == 0) h = 0;
        else if (max == r) h = 60 * (((g - b) / d + 6) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
    }

    static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        var (r, g, b) = (h % 360) switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    // ------------------------------------------------------------------ built-in starting skins

    static void Set(byte[] px, int x, int y, uint argb)
    {
        int i = (y * 64 + x) * 4;
        px[i] = (byte)argb; px[i + 1] = (byte)(argb >> 8); px[i + 2] = (byte)(argb >> 16); px[i + 3] = (byte)(argb >> 24);
    }

    /// <summary>
    /// A plain starter character (used when Mojang's Steve/Alex can't be fetched): skin-tone head and hands,
    /// dark hair, a teal shirt, blue trousers and grey shoes. Our own simple design, not Mojang's art.
    /// </summary>
    public static byte[] Template(bool slim)
    {
        var px = new byte[64 * 64 * 4];
        const uint Skin = 0xFFD9A07A, Hair = 0xFF3B2A1E, Shirt = 0xFF2A9D8F, Pants = 0xFF34508C, Shoe = 0xFF5A5A5A, Eye = 0xFF2B4B8C, White = 0xFFF2F2F2, Mouth = 0xFF9A5A44;
        foreach (var part in SkinLayout.Parts(slim).Where(p => !p.Outer))
            foreach (var (face, fx, fy, fw, fh) in part.Faces())
                for (int j = 0; j < fh; j++)
                    for (int i = 0; i < fw; i++)
                    {
                        uint c = part.Name switch
                        {
                            "Head" => face is "top" || (face is "back") || (j < 2 && face != "bottom") || (face.EndsWith("side") && i < 4 && j < 5) ? Hair : Skin,
                            "Body" => Shirt,
                            "Right arm" or "Left arm" => face is "bottom" ? Skin : j < 4 || face is "top" ? Shirt : Skin,
                            _ => face is "bottom" || j >= 10 ? Shoe : Pants,
                        };
                        Set(px, fx + i, fy + j, c);
                    }
        // Face: eyes and mouth on the head front (8..15, 8..15).
        Set(px, 9, 12, White); Set(px, 10, 12, Eye); Set(px, 13, 12, Eye); Set(px, 14, 12, White);
        Set(px, 11, 14, Mouth); Set(px, 12, 14, Mouth);
        return px;
    }
}
