using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace MCserver.UI;

/// <summary>
/// 0.9.13: shows its Child turned in 3D, like a card angled towards you. The outer edge
/// (Hinge side) stays full height; the inner edge leans back, so the top and the bottom
/// both slope. Everything in it still works (clicks, typing, scrolling, the skin's spin):
/// the child is hosted on a Viewport2DVisual3D.
/// </summary>
[System.Windows.Markup.ContentProperty(nameof(Child))]
public class TiltPanel : FrameworkElement
{
    readonly Viewport3D _view = new() { ClipToBounds = false };
    readonly PerspectiveCamera _camera = new() { FieldOfView = FieldOfView, LookDirection = new Vector3D(0, 0, -1), UpDirection = new Vector3D(0, 1, 0) };
    readonly Viewport2DVisual3D _card = new();
    readonly MeshGeometry3D _mesh = new() { TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 } };
    readonly AxisAngleRotation3D _turn = new(new Vector3D(0, 1, 0), 0);
    readonly RotateTransform3D _rotate;
    FrameworkElement? _child;
    // 0.9.14: a clear rim around the child, so the card's edges are drawn smooth (inside the texture)
    // instead of on the jagged edge of the 3D shape.
    readonly Border _host = new() { Background = Brushes.Transparent, Padding = new Thickness(Rim) };
    const double Rim = 3;

    const double FieldOfView = 30;

    public TiltPanel()
    {
        _rotate = new RotateTransform3D(_turn);
        _view.Camera = _camera;
        _mesh.TextureCoordinates = new PointCollection { new(0, 0), new(0, 1), new(1, 1), new(1, 0) };
        var material = new DiffuseMaterial(Brushes.White);
        Viewport2DVisual3D.SetIsVisualHostMaterial(material, true);
        _card.Material = material;
        _card.Geometry = _mesh;
        _card.Transform = _rotate;
        _view.Children.Add(_card);
        _view.Children.Add(new ModelVisual3D { Content = new AmbientLight(Colors.White) });
        AddVisualChild(_view);
        AddLogicalChild(_host);
        // Bindings and styles reach the child through the logical tree; DataContext doesn't cross into 3D by itself.
        _host.SetBinding(DataContextProperty, new System.Windows.Data.Binding(nameof(DataContext)) { Source = this });
        _card.Visual = _host;
    }

    /// <summary>The content to show tilted.</summary>
    public FrameworkElement? Child
    {
        get => _child;
        set
        {
            _child = value;
            _host.Child = value;
            InvalidateMeasure();
        }
    }

    protected override System.Collections.IEnumerator LogicalChildren =>
        new object[] { _host }.GetEnumerator();

    public static readonly DependencyProperty AngleProperty = DependencyProperty.Register(nameof(Angle), typeof(double), typeof(TiltPanel),
        new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>How far the card is turned, in degrees (0 is flat, 90 is edge-on).</summary>
    public double Angle { get => (double)GetValue(AngleProperty); set => SetValue(AngleProperty, value); }

    public static readonly DependencyProperty HingeProperty = DependencyProperty.Register(nameof(Hinge), typeof(HorizontalAlignment), typeof(TiltPanel),
        new FrameworkPropertyMetadata(HorizontalAlignment.Right, FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>The edge that stays put (the window's edge); the other one leans back.</summary>
    public HorizontalAlignment Hinge { get => (HorizontalAlignment)GetValue(HingeProperty); set => SetValue(HingeProperty, value); }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _view;

    protected override Size MeasureOverride(Size available)
    {
        _view.Measure(available);
        return new Size(0, 0);   // takes whatever room its column gives it
    }

    protected override Size ArrangeOverride(Size size)
    {
        _view.Arrange(new Rect(size));
        var (w, h) = (Math.Max(1, size.Width), Math.Max(1, size.Height));
        // The child is laid out flat at the panel's size (inside the clear rim), then shown on the card.
        _host.Width = w; _host.Height = h;
        _host.Measure(new Size(w, h));
        _host.Arrange(new Rect(0, 0, w, h));
        // A w×h card at z=0 exactly fills the view from this distance (FieldOfView is horizontal).
        _camera.Position = new Point3D(0, 0, w / 2 / Math.Tan(FieldOfView / 2 * Math.PI / 180));
        _mesh.Positions = new Point3DCollection
        {
            new(-w / 2, h / 2, 0), new(-w / 2, -h / 2, 0), new(w / 2, -h / 2, 0), new(w / 2, h / 2, 0),
        };
        // Turn about the hinge edge so the far edge goes back (away from the camera).
        var right = Hinge != HorizontalAlignment.Left;
        _rotate.CenterX = right ? w / 2 : -w / 2;
        _turn.Angle = right ? -Angle : Angle;
        return size;
    }
}
