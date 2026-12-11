using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Koma.UI.Controls;

/// <summary>Punto de un gráfico. <see cref="Value2"/> solo se usa en las barras agrupadas.</summary>
public sealed record ChartPoint(string Label, double Value, string Tooltip, double Value2 = 0);

/// <summary>Base de los gráficos: lienzo que se redibuja al cambiar los datos o el tamaño.</summary>
public abstract class ChartBase : Canvas
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IEnumerable), typeof(ChartBase),
        new PropertyMetadata(null, (d, _) => ((ChartBase)d).Rebuild()));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(nameof(Unit), typeof(string), typeof(ChartBase),
        new PropertyMetadata("", (d, _) => ((ChartBase)d).Rebuild()));

    public IEnumerable? Points { get => (IEnumerable?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }

    /// <summary>Sufijo de las etiquetas del eje («h», «ep.»…).</summary>
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    protected const double Left = 40, Bottom = 22, Top = 10, Right = 8;

    protected ChartBase()
    {
        ClipToBounds = false;
        SizeChanged += (_, _) => Rebuild();
    }

    protected IReadOnlyList<ChartPoint> Data => Points?.OfType<ChartPoint>().ToList() ?? [];

    protected Brush Res(string key) => (Brush)(TryFindResource(key) ?? Brushes.Gray);
    protected Color ResColor(string key) => TryFindResource(key) is Color c ? c : Colors.Gray;

    protected abstract void Draw(IReadOnlyList<ChartPoint> data, double width, double height);

    protected void Rebuild()
    {
        Children.Clear();
        if (ActualWidth < 40 || ActualHeight < 40) return;
        Draw(Data, ActualWidth, ActualHeight);
    }

    /// <summary>Máximo «redondo» del eje (1, 2, 2,5, 5 × 10ⁿ).</summary>
    protected static double NiceMax(double value)
    {
        if (value <= 0) return 4;
        var p = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 }) if (m * p >= value) return m * p;
        return 10 * p;
    }

    /// <summary>Con datos enteros (episodios), el máximo es múltiplo de 4 para que las 4 divisiones sean enteras.</summary>
    protected static double AxisMax(IEnumerable<double> values)
    {
        var list = values.ToList();
        var max = NiceMax(list.Count == 0 ? 0 : list.Max());
        if (list.All(v => v % 1 == 0) && max % 4 != 0) max = Math.Ceiling(max / 4) * 4;
        return max;
    }

    protected void Grid(double width, double height, double max)
    {
        var plotH = height - Bottom - Top;
        for (var i = 0; i <= 4; i++)
        {
            var y = Top + plotH - plotH * i / 4;
            Children.Add(new Line { X1 = Left, X2 = width - Right, Y1 = y, Y2 = y, Stroke = new SolidColorBrush(ResColor(i == 0 ? "AxisColor" : "GridLineColor")), StrokeThickness = 1 });
            var v = max * i / 4;
            Label(v % 1 == 0 ? $"{v:0}{Unit}" : $"{v:0.#}{Unit}", 0, y - 8, Left - 8, TextAlignment.Right);
        }
    }

    protected TextBlock Label(string text, double x, double y, double width, TextAlignment align, bool strong = false)
    {
        var t = new TextBlock
        {
            Text = text, Width = width, TextAlignment = align, FontSize = 11,
            Foreground = Res(strong ? "FgBrush" : "MutedBrush"), FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        };
        SetLeft(t, x);
        SetTop(t, y);
        Children.Add(t);
        return t;
    }

    /// <summary>Barra con las esquinas superiores redondeadas, apoyada en la línea base.</summary>
    protected void Bar(double x, double baseline, double w, double h, Brush fill)
    {
        if (h <= 0) return;
        var r = Math.Min(4, Math.Min(h, w / 2));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(x, baseline), true, true);
            c.LineTo(new Point(x, baseline - h + r), false, false);
            c.ArcTo(new Point(x + r, baseline - h), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(x + w - r, baseline - h), false, false);
            c.ArcTo(new Point(x + w, baseline - h + r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(x + w, baseline), false, false);
        }
        g.Freeze();
        Children.Add(new Path { Data = g, Fill = fill, IsHitTestVisible = false });
    }

    /// <summary>Zona invisible más grande que la marca, con la información emergente.</summary>
    protected void HitArea(double x, double y, double w, double h, string tooltip)
    {
        var rect = new Rectangle { Width = Math.Max(1, w), Height = Math.Max(1, h), Fill = Brushes.Transparent, ToolTip = tooltip };
        rect.MouseEnter += (_, _) => rect.Fill = new SolidColorBrush(Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
        rect.MouseLeave += (_, _) => rect.Fill = Brushes.Transparent;
        ToolTipService.SetInitialShowDelay(rect, 100);
        SetLeft(rect, x);
        SetTop(rect, y);
        Children.Add(rect);
    }
}

/// <summary>Barras verticales; con <see cref="Grouped"/>, dos series (Value y Value2) por columna.</summary>
public sealed class BarChart : ChartBase
{
    public static readonly DependencyProperty GroupedProperty = DependencyProperty.Register(nameof(Grouped), typeof(bool), typeof(BarChart),
        new PropertyMetadata(false, (d, _) => ((BarChart)d).Rebuild()));

    public bool Grouped { get => (bool)GetValue(GroupedProperty); set => SetValue(GroupedProperty, value); }

    protected override void Draw(IReadOnlyList<ChartPoint> data, double width, double height)
    {
        if (data.Count == 0) return;
        var max = AxisMax(data.Select(p => p.Value).Concat(Grouped ? data.Select(p => p.Value2) : []));
        Grid(width, height, max);
        var plotW = width - Left - Right;
        var plotH = height - Bottom - Top;
        var baseline = Top + plotH;
        var col = plotW / data.Count;
        var labelEvery = Math.Max(1, (int)Math.Ceiling(data.Count / (plotW / 34)));

        for (var i = 0; i < data.Count; i++)
        {
            var p = data[i];
            var x = Left + i * col;
            if (Grouped)
            {
                var w = Math.Min(14, col * 0.32);
                Bar(x + col / 2 - w - 1, baseline, w, plotH * p.Value / max, Res("Chart1Brush"));
                Bar(x + col / 2 + 1, baseline, w, plotH * p.Value2 / max, Res("Chart2Brush"));
            }
            else
            {
                var w = Math.Min(28, col * 0.58);
                Bar(x + (col - w) / 2, baseline, w, plotH * p.Value / max, Res("Chart1Brush"));
            }
            if (i % labelEvery == 0) Label(p.Label, x - 10, baseline + 4, col + 20, TextAlignment.Center);
            HitArea(x, Top, col, plotH, p.Tooltip);
        }
    }
}

/// <summary>Línea con área, para acumulados. El último valor se destaca con un punto y su cifra.</summary>
public sealed class LineChart : ChartBase
{
    protected override void Draw(IReadOnlyList<ChartPoint> data, double width, double height)
    {
        if (data.Count == 0) return;
        var max = AxisMax(data.Select(p => p.Value));
        Grid(width, height, max);
        var plotW = width - Left - Right;
        var plotH = height - Bottom - Top;
        var baseline = Top + plotH;
        double X(int i) => Left + (data.Count == 1 ? plotW / 2 : plotW * i / (data.Count - 1));
        double Y(double v) => baseline - plotH * v / max;

        var area = new PointCollection { new(X(0), baseline) };
        var line = new PointCollection();
        for (var i = 0; i < data.Count; i++)
        {
            var pt = new Point(X(i), Y(data[i].Value));
            area.Add(pt);
            line.Add(pt);
        }
        area.Add(new Point(X(data.Count - 1), baseline));
        Children.Add(new Polygon { Points = area, Fill = new SolidColorBrush(ResColor("Chart1Color")) { Opacity = 0.14 }, IsHitTestVisible = false });
        Children.Add(new Polyline { Points = line, Stroke = Res("Chart1Brush"), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false });

        var labelEvery = Math.Max(1, (int)Math.Ceiling(data.Count / (plotW / 40)));
        var col = plotW / Math.Max(1, data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            if (i % labelEvery == 0 || i == data.Count - 1) Label(data[i].Label, X(i) - 25, baseline + 4, 50, TextAlignment.Center);
            HitArea(X(i) - col / 2, Top, col, plotH, data[i].Tooltip);
        }

        var last = data[^1];
        var dot = new Ellipse { Width = 9, Height = 9, Fill = Res("Chart1Brush"), Stroke = Res("SurfaceBrush"), StrokeThickness = 2, IsHitTestVisible = false };
        SetLeft(dot, X(data.Count - 1) - 4.5);
        SetTop(dot, Y(last.Value) - 4.5);
        Children.Add(dot);
        Label($"{last.Value:0}", X(data.Count - 1) - 68, Y(last.Value) - 22, 60, TextAlignment.Right, strong: true);
    }
}

public sealed record HeatDay(DateOnly Day, int Count, string Tooltip);

/// <summary>Mapa de actividad diaria por semanas (columnas) y días (filas, lunes arriba).</summary>
public sealed class ActivityHeatmap : ChartBase
{
    protected override void Draw(IReadOnlyList<ChartPoint> data, double width, double height) { }

    public static readonly DependencyProperty DaysProperty = DependencyProperty.Register(nameof(Days), typeof(IEnumerable), typeof(ActivityHeatmap),
        new PropertyMetadata(null, (d, _) => ((ActivityHeatmap)d).Redraw()));

    public IEnumerable? Days { get => (IEnumerable?)GetValue(DaysProperty); set => SetValue(DaysProperty, value); }

    public ActivityHeatmap() => SizeChanged += (_, _) => Redraw();

    private void Redraw()
    {
        Children.Clear();
        var days = Days?.OfType<HeatDay>().ToList() ?? [];
        if (days.Count == 0 || ActualWidth < 60) return;

        const double gap = 3, labelW = 30;
        var first = days[0].Day;
        var offset = ((int)first.DayOfWeek + 6) % 7; // lunes = 0
        var weeks = (int)Math.Ceiling((days.Count + offset) / 7.0);
        // Las celdas crecen para ocupar el ancho disponible, sin superar la altura del control.
        var cell = Math.Clamp((ActualWidth - labelW) / weeks - gap, 9, Math.Min(22, (ActualHeight - 6 * gap) / 7));
        string[] names = ["lun", "", "mié", "", "vie", "", "dom"];
        for (var r = 0; r < 7; r++) if (names[r].Length > 0) Label(names[r], 0, r * (cell + gap) + cell / 2 - 8, labelW - 6, TextAlignment.Left);

        foreach (var d in days)
        {
            var index = d.Day.DayNumber - first.DayNumber + offset;
            var colIndex = index / 7;
            var row = index % 7;
            var x = labelW + colIndex * (cell + gap);
            if (x + cell > ActualWidth) continue;
            var level = d.Count switch { 0 => 0, 1 => 1, 2 => 2, <= 4 => 3, _ => 4 };
            var rect = new Rectangle
            {
                Width = cell, Height = cell, RadiusX = 3, RadiusY = 3,
                Fill = new SolidColorBrush(ResColor($"Heat{level}Color")), ToolTip = d.Tooltip,
            };
            ToolTipService.SetInitialShowDelay(rect, 100);
            SetLeft(rect, x);
            SetTop(rect, row * (cell + gap));
            Children.Add(rect);
        }
    }
}
