using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>
/// A 3D Minecraft player built from a raw skin texture. Turns slowly on its
/// own; drag to spin it. Supports classic and slim arms and both skin layers.
///
/// EditorMode (the skin editor): stands still, no arm swing, can be hit-tested so you can
/// paint on it (Paint events with the point), right drag spins and tilts, the wheel zooms,
/// and the texture is a live brush the editor updates in place (SetTexture).
/// </summary>
public class SkinViewer : ContentControl
{
    readonly Viewport3D _viewport = new() { ClipToBounds = false, IsHitTestVisible = false };
    readonly AxisAngleRotation3D _spin = new(new Vector3D(0, 1, 0), -25);
    readonly AxisAngleRotation3D _tilt = new(new Vector3D(1, 0, 0), 0);
    readonly PerspectiveCamera _camera = new(new Point3D(0, 15.5, 74), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 40);
    readonly Dictionary<GeometryModel3D, bool> _isOuter = new();
    Brush? _liveTex;
    bool _liveSlim;
    bool _editor;
    bool _painting;
    bool _rightSpin;
    readonly AxisAngleRotation3D _leftArmSwing = new(new Vector3D(1, 0, 0), 0);
    readonly AxisAngleRotation3D _rightArmSwing = new(new Vector3D(1, 0, 0), 0);
    readonly ModelVisual3D _root = new();
    bool _dragging;
    Point _last;
    double _velocity = 0.35;   // degrees per frame while idle
    TimeSpan _lastRender;

    public SkinViewer()
    {
        Background = Brushes.Transparent;
        Content = _viewport;
        Cursor = Cursors.SizeWE;
        _viewport.Camera = _camera;
        _viewport.Children.Add(_root);
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(0xB8, 0xB8, 0xB8)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(0x58, 0x58, 0x58), new Vector3D(-0.4, -0.6, -1)));
        _viewport.Children.Add(new ModelVisual3D { Content = lights });

        Loaded += (_, _) => CompositionTarget.Rendering += OnRender;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnRender;
    }

    public void SetSkin(byte[]? png, bool slim)
    {
        _root.Content = null;
        if (png is null) return;
        try
        {
            var tex = LoadTexture(png, out var h);
            _root.Content = BuildModel(tex, h == 32, slim);
        }
        catch { _root.Content = null; }
    }

    public bool HasSkin => _root.Content is not null;

    /// <summary>Turn to face mostly forward (the skin demo's screenshot).</summary>
    internal void FaceFront() { _spin.Angle = -25; _velocity = 0; }

    // ------------------------------------------------------------------ editor mode

    /// <summary>The skin editor's preview: no idle turn or arm swing, paintable, right drag spins, wheel zooms.</summary>
    public bool EditorMode
    {
        get => _editor;
        set
        {
            _editor = value;
            _viewport.IsHitTestVisible = value;
            Cursor = value ? Cursors.Cross : Cursors.SizeWE;
            if (value) { _velocity = 0; _leftArmSwing.Angle = 0; _rightArmSwing.Angle = 0; _spin.Angle = -30; _tilt.Angle = 8; }
        }
    }

    /// <summary>Editor: while true (Space held) a left drag spins instead of painting.</summary>
    public bool SpinWithLeft { get; set; }

    /// <summary>Editor: show the outer layer (hat, jacket, sleeves, pants).</summary>
    public bool ShowOuter { get; set; } = true;

    /// <summary>Editor: body parts left out of the 3D view, by group (Head, Body, Right arm, Left arm, Right leg, Left leg).</summary>
    public HashSet<string> HiddenGroups { get; } = new();

    /// <summary>Editor: a left press (0), drag (1), release (2) or hover (3) over the model, at a point in this control.</summary>
    public event Action<Point, int>? Paint;

    /// <summary>Editor: use a live 64x64-layout brush (the editor writes its pixels in place) and build the model once.</summary>
    public void SetTexture(Brush tex, bool slim)
    {
        _liveTex = tex; _liveSlim = slim;
        Rebuild();
    }

    /// <summary>Rebuild after a change to slim, ShowOuter or HiddenGroups (not needed for painting).</summary>
    public void Rebuild()
    {
        if (_liveTex is null) return;
        _root.Content = BuildModel(_liveTex, false, _liveSlim);
    }

    /// <summary>
    /// The skin pixel under a point of this control, nearest first. With <paramref name="outer"/> set, only that layer's
    /// boxes count (paint on the base layer through the jacket, say); <paramref name="opaque"/> skips see-through pixels.
    /// </summary>
    public (int x, int y, bool outer)? HitPixel(Point p, bool? outer, Func<int, int, bool>? opaque = null)
    {
        var hits = new List<(double dist, int x, int y, bool outer)>();
        VisualTreeHelper.HitTest(_viewport, null, r =>
        {
            if (r is RayMeshGeometry3DHitTestResult h && h.ModelHit is GeometryModel3D gm && _isOuter.TryGetValue(gm, out var isOuter))
            {
                var tc = h.MeshHit.TextureCoordinates;
                Point A = tc[h.VertexIndex1], B = tc[h.VertexIndex2], C = tc[h.VertexIndex3];
                var (x, y) = SkinLayout.HitToPixel((A.X, A.Y), (B.X, B.Y), (C.X, C.Y), h.VertexWeight1, h.VertexWeight2, h.VertexWeight3);
                hits.Add((h.DistanceToRayOrigin, x, y, isOuter));
            }
            return HitTestResultBehavior.Continue;
        }, new PointHitTestParameters(TranslatePoint(p, _viewport)));
        foreach (var hit in hits.OrderBy(h => h.dist))
        {
            if (outer is { } o && hit.outer != o) continue;
            if (opaque is not null && !opaque(hit.x, hit.y)) continue;
            return (hit.x, hit.y, hit.outer);
        }
        return null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!_editor) { base.OnMouseWheel(e); return; }
        var z = Math.Clamp(_camera.Position.Z - e.Delta / 120.0 * 6, 26, 110);
        _camera.Position = new Point3D(0, 15.5, z);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (!_editor) { base.OnMouseRightButtonDown(e); return; }
        _rightSpin = true; _dragging = true; _last = e.GetPosition(this); CaptureMouse(); e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (!_rightSpin) { base.OnMouseRightButtonUp(e); return; }
        _rightSpin = false; _dragging = false; ReleaseMouseCapture(); e.Handled = true;
    }

    void OnRender(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _lastRender) return;
        _lastRender = t;
        if (_editor) return;   // the editor's model stands still
        if (!_dragging)
        {
            _velocity += (0.35 - _velocity) * 0.03;  // ease back to a slow idle turn
            _spin.Angle += _velocity;
        }
        var swing = Math.Sin(t.TotalSeconds * 1.6) * 6;
        _leftArmSwing.Angle = swing;
        _rightArmSwing.Angle = -swing;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_editor && !SpinWithLeft)
        {
            _painting = true; CaptureMouse(); e.Handled = true;
            Paint?.Invoke(e.GetPosition(this), 0);
            return;
        }
        _dragging = true; _last = e.GetPosition(this); CaptureMouse(); e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_painting) { Paint?.Invoke(p, 1); return; }
        if (!_dragging) { if (_editor) Paint?.Invoke(p, 3); return; }
        var dx = p.X - _last.X;
        _spin.Angle += dx * 0.8;
        _velocity = dx * 0.8;
        if (_editor) _tilt.Angle = Math.Clamp(_tilt.Angle + (p.Y - _last.Y) * 0.5, -60, 60);
        _last = p;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_painting) { _painting = false; ReleaseMouseCapture(); Paint?.Invoke(e.GetPosition(this), 2); return; }
        if (_rightSpin) return;
        _dragging = false; ReleaseMouseCapture();
        _velocity = _editor ? 0 : Math.Clamp(_velocity, -12, 12);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_painting) { _painting = false; Paint?.Invoke(e.GetPosition(this), 2); }
        _dragging = false; _rightSpin = false;
    }

    // ------------------------------------------------------------------ texture

    const int Scale = 8; // upscale so the GPU's smoothing can't blur the pixels

    internal static ImageBrush LoadTexture(byte[] png, out int height)
    {
        var dec = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var src = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        height = h * 64 / Math.Max(1, w);
        var pixels = new byte[w * h * 4];
        src.CopyPixels(pixels, w * 4, 0);
        int W = w * Scale, H = h * Scale;
        var big = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                Buffer.BlockCopy(pixels, ((y / Scale) * w + x / Scale) * 4, big, (y * W + x) * 4, 4);
        var bmp = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgra32, null, big, W * 4);
        bmp.Freeze();
        var brush = new ImageBrush(bmp) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        brush.Freeze();
        return brush;
    }

    // ------------------------------------------------------------------ model

    Model3DGroup BuildModel(Brush tex, bool legacy, bool slim)
    {
        double texH = legacy ? 32 : 64;
        var mat = new DiffuseMaterial(tex);
        if (!_editor) mat.Freeze();   // the editor's brush changes as you paint
        var g = new Model3DGroup();
        var turn = new Transform3DGroup();
        turn.Children.Add(new RotateTransform3D(_spin));
        turn.Children.Add(new RotateTransform3D(_tilt, new Point3D(0, 16, 0)));
        g.Transform = turn;
        int aw = slim ? 3 : 4;
        _isOuter.Clear();
        void Add(GeometryModel3D m, string group, bool outer)
        {
            if (_editor && (HiddenGroups.Contains(group) || (outer && !ShowOuter))) return;
            _isOuter[m] = outer;
            g.Children.Add(m);
        }

        // Base layer
        Add(Box(mat, texH, -4, 24, -4, 8, 8, 8, 0, 0, 0), "Head", false);
        Add(Box(mat, texH, -4, 12, -2, 8, 12, 4, 16, 16, 0), "Body", false);
        Add(Limb(mat, texH, -4 - aw, 12, -2, aw, 12, 4, 40, 16, 0, _rightArmSwing, 22), "Right arm", false);
        Add(Limb(mat, texH, 4, 12, -2, aw, 12, 4, legacy ? 40 : 32, legacy ? 16 : 48, 0, _leftArmSwing, 22), "Left arm", false);
        Add(Box(mat, texH, -4, 0, -2, 4, 12, 4, 0, 16, 0), "Right leg", false);
        Add(Box(mat, texH, 0, 0, -2, 4, 12, 4, legacy ? 0 : 16, legacy ? 16 : 48, 0), "Left leg", false);

        // Outer layer (hat, jacket, sleeves, pants)
        Add(Box(mat, texH, -4, 24, -4, 8, 8, 8, 32, 0, 0.5), "Head", true);
        if (!legacy)
        {
            Add(Box(mat, texH, -4, 12, -2, 8, 12, 4, 16, 32, 0.25), "Body", true);
            Add(Limb(mat, texH, -4 - aw, 12, -2, aw, 12, 4, 40, 32, 0.25, _rightArmSwing, 22), "Right arm", true);
            Add(Limb(mat, texH, 4, 12, -2, aw, 12, 4, 48, 48, 0.25, _leftArmSwing, 22), "Left arm", true);
            Add(Box(mat, texH, -4, 0, -2, 4, 12, 4, 0, 32, 0.25), "Right leg", true);
            Add(Box(mat, texH, 0, 0, -2, 4, 12, 4, 0, 48, 0.25), "Left leg", true);
        }
        return g;
    }

    static GeometryModel3D Limb(Material mat, double texH, double x, double y, double z, double w, double h, double d,
        double u, double v, double inflate, AxisAngleRotation3D swing, double pivotY)
    {
        var m = Box(mat, texH, x, y, z, w, h, d, u, v, inflate);
        m.Transform = new RotateTransform3D(swing, new Point3D(x + w / 2, pivotY, 0));
        return m;
    }

    /// <summary>
    /// A textured box with its corner at (x,y,z), size w×h×d, facing +Z, using the
    /// standard Minecraft skin layout starting at texture pixel (u,v).
    /// </summary>
    static GeometryModel3D Box(Material mat, double texH, double x, double y, double z, double w, double h, double d,
        double u, double v, double inflate)
    {
        double x0 = x - inflate, y0 = y - inflate, z0 = z - inflate;
        double x1 = x + w + inflate, y1 = y + h + inflate, z1 = z + d + inflate;
        var mesh = new MeshGeometry3D();

        void Face(Point3D tl, Point3D tr, Point3D br, Point3D bl, double tu, double tv, double tw, double th, bool flipX = false)
        {
            const double e = 0.02; // stay inside the pixel to avoid neighbours bleeding in
            double l = (tu + e) / 64, r = (tu + tw - e) / 64, t = (tv + e) / texH, b = (tv + th - e) / texH;
            if (flipX) (l, r) = (r, l);
            int i = mesh.Positions.Count;
            mesh.Positions.Add(tl); mesh.Positions.Add(tr); mesh.Positions.Add(br); mesh.Positions.Add(bl);
            mesh.TextureCoordinates.Add(new Point(l, t)); mesh.TextureCoordinates.Add(new Point(r, t));
            mesh.TextureCoordinates.Add(new Point(r, b)); mesh.TextureCoordinates.Add(new Point(l, b));
            mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 3); mesh.TriangleIndices.Add(i + 2);
            mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 2); mesh.TriangleIndices.Add(i + 1);
        }

        // front (+Z)
        Face(new(x0, y1, z1), new(x1, y1, z1), new(x1, y0, z1), new(x0, y0, z1), u + d, v + d, w, h);
        // back (-Z)
        Face(new(x1, y1, z0), new(x0, y1, z0), new(x0, y0, z0), new(x1, y0, z0), u + 2 * d + w, v + d, w, h);
        // character's right side (-X)
        Face(new(x0, y1, z0), new(x0, y1, z1), new(x0, y0, z1), new(x0, y0, z0), u, v + d, d, h);
        // character's left side (+X)
        Face(new(x1, y1, z1), new(x1, y1, z0), new(x1, y0, z0), new(x1, y0, z1), u + d + w, v + d, d, h);
        // top (+Y)
        Face(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1), u + d, v, w, d);
        // bottom (-Y)
        Face(new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0), u + d + w, v, w, d);

        mesh.Freeze();
        return new GeometryModel3D(mesh, mat) { BackMaterial = inflate > 0 ? mat : null };
    }
}
