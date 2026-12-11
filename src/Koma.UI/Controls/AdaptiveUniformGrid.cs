using System.Windows;
using System.Windows.Controls.Primitives;

namespace Koma.UI.Controls;

/// <summary>
/// Rejilla de celdas iguales que calcula el número de columnas según el ancho disponible,
/// sin dejar un único elemento solo en la última fila cuando puede evitarse.
/// </summary>
public class AdaptiveUniformGrid : UniformGrid
{
    public static readonly DependencyProperty MinItemWidthProperty =
        DependencyProperty.Register(nameof(MinItemWidth), typeof(double), typeof(AdaptiveUniformGrid),
            new FrameworkPropertyMetadata(160d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// true: con pocos elementos, se reparten todo el ancho (tarjetas de cifras).
    /// false: cada columna conserva su ancho y sobra espacio a la derecha (carátulas).
    /// </summary>
    public static readonly DependencyProperty StretchFewItemsProperty =
        DependencyProperty.Register(nameof(StretchFewItems), typeof(bool), typeof(AdaptiveUniformGrid),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth
    {
        get => (double)GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public bool StretchFewItems
    {
        get => (bool)GetValue(StretchFewItemsProperty);
        set => SetValue(StretchFewItemsProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var count = InternalChildren.Count;
        if (count > 0 && !double.IsInfinity(constraint.Width))
        {
            var maxColumns = Math.Max(1, (int)(constraint.Width / Math.Max(1, MinItemWidth)));
            if (count <= maxColumns)
            {
                Columns = StretchFewItems ? count : maxColumns;
            }
            else
            {
                // Filas equilibradas solo si caben en una fila menos llena: 7 elementos y sitio para 6 → 4 + 3.
                var rows = (int)Math.Ceiling(count / (double)maxColumns);
                Columns = StretchFewItems ? (int)Math.Ceiling(count / (double)rows) : maxColumns;
            }
        }
        return base.MeasureOverride(constraint);
    }
}
