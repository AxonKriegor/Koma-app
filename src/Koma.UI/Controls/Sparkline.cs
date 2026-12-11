using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;

namespace Koma.UI.Controls;

/// <summary>
/// Minigráfico de área (velocidad de los últimos segundos) con el último punto destacado. Sigue los cambios de
/// una colección observable, dibuja la línea base de la rejilla y tiene relleno propio y
/// <see cref="Capacity"/>: con menos valores que huecos, el gráfico se llena desde la derecha.
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(IEnumerable<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnValuesChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.DeepPink, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Relleno del área; null = el trazo con opacidad 0,16.</summary>
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Huecos del eje horizontal; 0 = tantos como valores (el gráfico ocupa todo el ancho).</summary>
    public static readonly DependencyProperty CapacityProperty = DependencyProperty.Register(nameof(Capacity), typeof(int), typeof(Sparkline),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? Values
    {
        get => (IEnumerable<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public int Capacity
    {
        get => (int)GetValue(CapacityProperty);
        set => SetValue(CapacityProperty, value);
    }

    private static void OnValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var s = (Sparkline)d;
        if (e.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= s.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged now) now.CollectionChanged += s.OnCollectionChanged;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        var values = Values?.ToList() ?? [];
        var w = ActualWidth;
        var h = ActualHeight;
        // Fondo transparente: la información emergente responde en toda la franja.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Math.Max(0, w), Math.Max(0, h)));
        var grid = TryFindResource("GridLineBrush") as Brush ?? Brushes.Gray;
        dc.DrawLine(new Pen(grid, 1), new Point(0, h - 0.5), new Point(w, h - 0.5));
        if (values.Count < 2 || w <= 0 || h <= 4) return;

        var max = Math.Max(values.Max() * 1.15, 1);
        var slots = Math.Max(values.Count, Capacity);
        var step = w / (slots - 1);
        var first = (slots - values.Count) * step; // con huecos libres, se empieza más a la derecha
        Point P(int i) => new(first + i * step, h - 2 - (h - 4) * Math.Max(0, values[i]) / max);

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(P(0), false, false);
            for (var i = 1; i < values.Count; i++) c.LineTo(P(i), true, true);
        }
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(first, h), true, true);
            for (var i = 0; i < values.Count; i++) c.LineTo(P(i), false, true);
            c.LineTo(new Point(w, h), false, true);
        }
        line.Freeze();
        area.Freeze();

        var fill = Fill;
        if (fill is null)
        {
            fill = Stroke.Clone();
            fill.Opacity = 0.16;
        }
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, new Pen(Stroke, 1.8) { LineJoin = PenLineJoin.Round }, line);
        dc.DrawEllipse(Stroke, null, P(values.Count - 1), 2.8, 2.8);
    }
}
