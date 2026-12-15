using System.Windows;
using System.Windows.Media;

namespace MCserver.UI;

/// <summary>0.9.16: a tiny line graph (RAM, CPU, TPS in the console). Values oldest first, from 0 to Maximum.</summary>
public class Spark : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(double[]), typeof(Spark),
        new FrameworkPropertyMetadata(Array.Empty<double>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(Spark),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Spark),
        new FrameworkPropertyMetadata(Brushes.LimeGreen, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PointsShownProperty = DependencyProperty.Register(nameof(PointsShown), typeof(int), typeof(Spark),
        new FrameworkPropertyMetadata(60, FrameworkPropertyMetadataOptions.AffectsRender));

    public double[] Values { get => (double[])GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    /// <summary>How many points fill the width, so a fresh graph grows from the right like Task Manager's.</summary>
    public int PointsShown { get => (int)GetValue(PointsShownProperty); set => SetValue(PointsShownProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var v = Values;
        if (v is null || v.Length == 0 || w <= 0 || h <= 0) return;
        var max = Maximum > 0 ? Maximum : Math.Max(1, v.Max());
        var slots = Math.Max(PointsShown, v.Length);
        var step = w / Math.Max(1, slots - 1);
        var x0 = w - step * (v.Length - 1);
        Point P(int i) => new(x0 + i * step, h - 1 - Math.Clamp(v[i] / max, 0, 1) * (h - 2));

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(P(0), false, false);
            for (int i = 1; i < v.Length; i++) g.LineTo(P(i), true, true);
        }
        line.Freeze();
        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(x0, h), true, true);
            for (int i = 0; i < v.Length; i++) g.LineTo(P(i), true, true);
            g.LineTo(new Point(x0 + (v.Length - 1) * step, h), true, true);
        }
        area.Freeze();
        var fill = Stroke.CloneCurrentValue();
        fill.Opacity = 0.18;
        fill.Freeze();
        dc.DrawGeometry(fill, null, area);
        var pen = new Pen(Stroke, 1.6) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);
    }
}
