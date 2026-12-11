using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Koma.UI.Controls;

/// <summary>Anillo de progreso con el porcentaje en el centro. Colores del tema (pista, acento y texto).</summary>
public class ProgressRing : FrameworkElement
{
    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(nameof(Percent), typeof(double), typeof(ProgressRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double), typeof(ProgressRing),
        new FrameworkPropertyMetadata(8d, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Muestra la cifra en el centro (en anillos pequeños se puede quitar).</summary>
    public static readonly DependencyProperty ShowTextProperty = DependencyProperty.Register(nameof(ShowText), typeof(bool), typeof(ProgressRing),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public bool ShowText { get => (bool)GetValue(ShowTextProperty); set => SetValue(ShowTextProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = (size - Thickness) / 2;

        var track = new Pen(TryFindResource("Surface3Brush") as Brush ?? Brushes.DimGray, Thickness);
        dc.DrawEllipse(null, track, center, radius, radius);

        var pct = Math.Clamp(Percent, 0, 100);
        if (pct > 0)
        {
            var from = TryFindResource("AccentColor") is Color a ? a : Colors.LimeGreen;
            var to = TryFindResource("Accent2Color") is Color b ? b : from;
            var pen = new Pen(new LinearGradientBrush(from, to, 0), Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (pct >= 100)
            {
                dc.DrawEllipse(null, pen, center, radius, radius);
            }
            else
            {
                var angle = pct / 100 * 360;
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(PointOn(center, radius, 0), false, false);
                    ctx.ArcTo(PointOn(center, radius, angle), new Size(radius, radius), 0, angle > 180, SweepDirection.Clockwise, true, false);
                }
                geometry.Freeze();
                dc.DrawGeometry(null, pen, geometry);
            }
        }

        if (!ShowText) return;
        var family = TryFindResource("DisplayFont") as FontFamily ?? new FontFamily("Segoe UI");
        var text = new FormattedText($"{Math.Floor(pct)} %", CultureInfo.GetCultureInfo("es-ES"), FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal),
            Math.Max(1, size * 0.21), TryFindResource("FgBrush") as Brush ?? Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    private static Point PointOn(Point c, double r, double degrees)
    {
        var rad = (degrees - 90) * Math.PI / 180;
        return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
    }
}
