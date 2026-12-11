using System.Windows;
using System.Windows.Controls;

namespace Koma.Manga.Views.Controls;

/// <summary>
/// Coloca cada hijo en horizontal por proporciones del ancho disponible (<c>Start</c> y <c>Length</c>, de 0 a 1): los
/// tramos del anime sobre la línea de la historia, como el <c>left/width</c> en % de koma-demo.html.
/// </summary>
public sealed class FractionPanel : Panel
{
    public static readonly DependencyProperty StartProperty = DependencyProperty.RegisterAttached("Start", typeof(double), typeof(FractionPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static readonly DependencyProperty LengthProperty = DependencyProperty.RegisterAttached("Length", typeof(double), typeof(FractionPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static double GetStart(DependencyObject d) => (double)d.GetValue(StartProperty);
    public static void SetStart(DependencyObject d, double value) => d.SetValue(StartProperty, value);
    public static double GetLength(DependencyObject d) => (double)d.GetValue(LengthProperty);
    public static void SetLength(DependencyObject d, double value) => d.SetValue(LengthProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double height = 0;
        foreach (UIElement child in InternalChildren)
        {
            var (_, length) = Read(child);
            child.Measure(new Size(Math.Max(0, width * length), availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            var (start, length) = Read(child);
            child.Arrange(new Rect(finalSize.Width * start, 0, Math.Max(0, finalSize.Width * length), finalSize.Height));
        }
        return finalSize;
    }

    /// <summary>Las proporciones del hijo (en un ItemsControl, las del contenedor que lo envuelve).</summary>
    private static (double Start, double Length) Read(UIElement child)
    {
        var start = Math.Clamp(GetStart(child), 0, 1);
        var length = Math.Clamp(GetLength(child), 0, 1 - start);
        return (start, length);
    }
}
