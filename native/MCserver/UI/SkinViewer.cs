using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace MCserver.UI;

/// <summary>
/// A 3D Minecraft player built from a raw skin texture. Turns slowly on its
/// own; drag to spin it. Supports classic and slim arms and both skin layers.
/// </summary>
public class SkinViewer : ContentControl
{
    readonly Viewport3D _viewport = new() { ClipToBounds = false, IsHitTestVisible = false };
    readonly AxisAngleRotation3D _spin = new(new Vector3D(0, 1, 0), -25);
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
        _viewport.Camera = new PerspectiveCamera(new Point3D(0, 15.5, 74), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 40);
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

    void OnRender(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _lastRender) return;
        _lastRender = t;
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
        _dragging = true; _last = e.GetPosition(this); CaptureMouse(); e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(this);
        var dx = p.X - _last.X;
        _spin.Angle += dx * 0.8;
        _velocity = dx * 0.8;
        _last = p;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragging = false; ReleaseMouseCapture();
        _velocity = Math.Clamp(_velocity, -12, 12);
    }

    // ------------------------------------------------------------------ texture

    const int Scale = 8; // upscale so the GPU's smoothing can't blur the pixels

    static ImageBrush LoadTexture(byte[] png, out int height)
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

    Model3DGroup BuildModel(ImageBrush tex, bool legacy, bool slim)
    {
        double texH = legacy ? 32 : 64;
        var mat = new DiffuseMaterial(tex);
        mat.Freeze();
        var g = new Model3DGroup();
        g.Transform = new RotateTransform3D(_spin);
        int aw = slim ? 3 : 4;

        // Base layer
        g.Children.Add(Box(mat, texH, -4, 24, -4, 8, 8, 8, 0, 0, 0));                    // head
        g.Children.Add(Box(mat, texH, -4, 12, -2, 8, 12, 4, 16, 16, 0));                 // body
        g.Children.Add(Limb(mat, texH, -4 - aw, 12, -2, aw, 12, 4, 40, 16, 0, _rightArmSwing, 22));   // right arm
        g.Children.Add(Limb(mat, texH, 4, 12, -2, aw, 12, 4, legacy ? 40 : 32, legacy ? 16 : 48, 0, _leftArmSwing, 22)); // left arm
        g.Children.Add(Box(mat, texH, -4, 0, -2, 4, 12, 4, 0, 16, 0));                   // right leg
        g.Children.Add(Box(mat, texH, 0, 0, -2, 4, 12, 4, legacy ? 0 : 16, legacy ? 16 : 48, 0)); // left leg

        // Outer layer (hat, jacket, sleeves, pants)
        g.Children.Add(Box(mat, texH, -4, 24, -4, 8, 8, 8, 32, 0, 0.5));
        if (!legacy)
        {
            g.Children.Add(Box(mat, texH, -4, 12, -2, 8, 12, 4, 16, 32, 0.25));
            g.Children.Add(Limb(mat, texH, -4 - aw, 12, -2, aw, 12, 4, 40, 32, 0.25, _rightArmSwing, 22));
            g.Children.Add(Limb(mat, texH, 4, 12, -2, aw, 12, 4, 48, 48, 0.25, _leftArmSwing, 22));
            g.Children.Add(Box(mat, texH, -4, 0, -2, 4, 12, 4, 0, 32, 0.25));
            g.Children.Add(Box(mat, texH, 0, 0, -2, 4, 12, 4, 0, 48, 0.25));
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
