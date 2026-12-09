using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>
/// The flat 64x64 skin texture as a big, crisp pixel grid. Body-part faces are faintly outlined
/// (the hovered part brighter, with its name), texture space the game never shows is dimmed.
/// Raises Paint with the pixel under the mouse: press (0), drag (1), release (2), hover (3).
/// </summary>
public class SkinCanvas : FrameworkElement
{
    SkinDoc? _doc;
    WriteableBitmap? _mask;
    bool _maskSlim;
    (int x, int y)? _hover;
    bool _down;
    static readonly Brush Checker = MakeChecker();
    static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)), 1));
    static readonly Pen FacePen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)), 1));
    static readonly Pen HotPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xE0, 0x6C, 0xCB, 0x5F)), 2));
    static readonly Pen CursorPen = Frozen(new Pen(Brushes.White, 1.5));
    static readonly Brush HotFill = Frozen(new SolidColorBrush(Color.FromArgb(0x16, 0x6C, 0xCB, 0x5F)));

    public event Action<int, int, int, MouseEventArgs>? Paint;

    public SkinCanvas()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        SnapsToDevicePixels = true;
        Cursor = Cursors.Cross;
        Focusable = false;
    }

    public SkinDoc? Doc
    {
        get => _doc;
        set { _doc = value; InvalidateVisual(); }
    }

    /// <summary>The pixel shown as hovered (the editor also sets it when hovering the 3D model).</summary>
    public (int x, int y)? Hover
    {
        get => _hover;
        set { if (_hover != value) { _hover = value; InvalidateVisual(); } }
    }

    /// <summary>Call after the classic/slim switch (the dim mask and outlines change).</summary>
    public void LayoutChanged() => InvalidateVisual();

    double Cell => Math.Max(1, Math.Floor(Math.Min(ActualWidth, ActualHeight) / SkinDoc.N));
    Point Origin => new(Math.Floor((ActualWidth - Cell * SkinDoc.N) / 2), Math.Floor((ActualHeight - Cell * SkinDoc.N) / 2));

    public (int x, int y)? PixelAt(Point p)
    {
        var o = Origin; var c = Cell;
        int x = (int)Math.Floor((p.X - o.X) / c), y = (int)Math.Floor((p.Y - o.Y) / c);
        return x is >= 0 and < SkinDoc.N && y is >= 0 and < SkinDoc.N ? (x, y) : null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_doc is null) return;
        var c = Cell; var o = Origin; var size = c * SkinDoc.N;
        var area = new Rect(o.X, o.Y, size, size);
        dc.DrawRectangle(Checker, null, area);
        dc.DrawImage(_doc.Flat, area);
        dc.DrawImage(Mask(_doc.Slim), area);

        if (c >= 6)
        {
            for (int i = 1; i < SkinDoc.N; i++)
            {
                var d = Math.Round(i * c) + 0.5;
                dc.DrawLine(GridPen, new Point(o.X + d, o.Y), new Point(o.X + d, o.Y + size));
                dc.DrawLine(GridPen, new Point(o.X, o.Y + d), new Point(o.X + size, o.Y + d));
            }
        }

        var hotPart = _hover is { } hv ? SkinLayout.PartAt(hv.x, hv.y, _doc.Slim) : null;
        foreach (var part in SkinLayout.Parts(_doc.Slim))
        {
            var hot = part == hotPart;
            foreach (var (_, fx, fy, fw, fh) in part.Faces())
            {
                var r = new Rect(o.X + fx * c + 0.5, o.Y + fy * c + 0.5, fw * c - 1, fh * c - 1);
                if (hot) dc.DrawRectangle(HotFill, HotPen, r);
                else dc.DrawRectangle(null, FacePen, r);
            }
        }
        if (_hover is { } h && _doc.IsPaintable(h.x, h.y))
            dc.DrawRectangle(null, CursorPen, new Rect(o.X + h.x * c + 0.75, o.Y + h.y * c + 0.75, c - 1.5, c - 1.5));
    }

    /// <summary>Dark over the texture space the game never shows (rebuilt only when classic/slim changes).</summary>
    ImageSource Mask(bool slim)
    {
        if (_mask is not null && _maskSlim == slim) return _mask;
        var px = new byte[SkinDoc.N * SkinDoc.N * 4];
        for (int y = 0; y < SkinDoc.N; y++)
            for (int x = 0; x < SkinDoc.N; x++)
                if (!SkinLayout.IsUsed(x, y, slim)) { int i = (y * SkinDoc.N + x) * 4; px[i] = 0x14; px[i + 1] = 0x15; px[i + 2] = 0x19; px[i + 3] = 0xD8; }
        _mask = new WriteableBitmap(SkinDoc.N, SkinDoc.N, 96, 96, PixelFormats.Bgra32, null);
        _mask.WritePixels(new Int32Rect(0, 0, SkinDoc.N, SkinDoc.N), px, SkinDoc.N * 4, 0);
        _maskSlim = slim;
        return _mask;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (PixelAt(e.GetPosition(this)) is not { } p) return;
        _down = true; CaptureMouse(); e.Handled = true;
        Paint?.Invoke(p.x, p.y, 0, e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = PixelAt(e.GetPosition(this));
        Hover = p;
        if (p is { } q) Paint?.Invoke(q.x, q.y, _down ? 1 : 3, e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_down) return;
        _down = false; ReleaseMouseCapture();
        var p = PixelAt(e.GetPosition(this)) ?? (-1, -1);
        Paint?.Invoke(p.x, p.y, 2, e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_down) { _down = false; Paint?.Invoke(-1, -1, 2, e); }
    }

    protected override void OnMouseLeave(MouseEventArgs e) { if (!_down) Hover = null; base.OnMouseLeave(e); }

    static Brush MakeChecker()
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x35)), null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        var dark = new GeometryGroup();
        dark.Children.Add(new RectangleGeometry(new Rect(0, 0, 4, 4)));
        dark.Children.Add(new RectangleGeometry(new Rect(4, 4, 4, 4)));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x22, 0x24, 0x2B)), null, dark));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
