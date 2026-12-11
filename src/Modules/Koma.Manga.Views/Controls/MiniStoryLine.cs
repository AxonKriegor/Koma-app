using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Koma.Manga.Views.ViewModels;

namespace Koma.Manga.Views.Controls;

/// <summary>
/// La línea de la historia en pequeño (koma-demo.html › <c>.mini-story</c>): encima, el tramo del anime con su etiqueta;
/// la barra con una celda por capítulo (leído, en disco tenue, falta); el cursor «sigues aquí · N» debajo. Se dibuja
/// entera en <see cref="OnRender"/> (una serie larga tiene más de mil capítulos). Los colores son propiedades para
/// enlazarlos con DynamicResource y que sigan al tema; la leyenda va aparte (plantilla <c>MiniStoryLegend</c>).
/// </summary>
public sealed class MiniStoryLine : FrameworkElement
{
    private const double AnimeLabelTop = 0, AnimeTop = 16, AnimeHeight = 4, BarTop = 23, BarHeight = 10;
    private const double CursorTop = 20, CursorHeight = 16, CursorLabelTop = 38, TotalHeight = 54;

    /// <summary>Opacidad del color Leer para «en disco» (la demo mezcla un 38 % del color con el gris).</summary>
    public const double DiskOpacity = 0.38;

    public static readonly DependencyProperty StoryProperty = DependencyProperty.Register(nameof(Story), typeof(MiniStory), typeof(MiniStoryLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnStoryChanged));

    public static readonly DependencyProperty AnimeBrushProperty = BrushProperty(nameof(AnimeBrush), Brushes.SteelBlue);
    public static readonly DependencyProperty ReadBrushProperty = BrushProperty(nameof(ReadBrush), Brushes.IndianRed);
    public static readonly DependencyProperty MissingBrushProperty = BrushProperty(nameof(MissingBrush), Brushes.Gray);
    public static readonly DependencyProperty TrackBrushProperty = BrushProperty(nameof(TrackBrush), Brushes.Transparent);
    public static readonly DependencyProperty CursorBrushProperty = BrushProperty(nameof(CursorBrush), Brushes.Black);
    public static readonly DependencyProperty LabelBrushProperty = BrushProperty(nameof(LabelBrush), Brushes.DimGray);

    private int _hoverChapter;

    static MiniStoryLine()
    {
        FocusableProperty.OverrideMetadata(typeof(MiniStoryLine), new FrameworkPropertyMetadata(false));
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(MiniStoryLine), new FrameworkPropertyMetadata(true));
    }

    public MiniStory? Story { get => (MiniStory?)GetValue(StoryProperty); set => SetValue(StoryProperty, value); }
    public Brush AnimeBrush { get => (Brush)GetValue(AnimeBrushProperty); set => SetValue(AnimeBrushProperty, value); }
    public Brush ReadBrush { get => (Brush)GetValue(ReadBrushProperty); set => SetValue(ReadBrushProperty, value); }
    public Brush MissingBrush { get => (Brush)GetValue(MissingBrushProperty); set => SetValue(MissingBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush CursorBrush { get => (Brush)GetValue(CursorBrushProperty); set => SetValue(CursorBrushProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }

    private static DependencyProperty BrushProperty(string name, Brush fallback) =>
        DependencyProperty.Register(name, typeof(Brush), typeof(MiniStoryLine), new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    private static void OnStoryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var line = (MiniStoryLine)d;
        AutomationProperties.SetName(line, (e.NewValue as MiniStory)?.Description ?? "");
        line._hoverChapter = 0;
        line.ToolTip = null;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 240 : availableSize.Width, TotalHeight);

    /// <summary>Capítulo bajo el punto <paramref name="x"/> (0 si no hay línea).</summary>
    public int ChapterAt(double x)
    {
        if (Story is not { Max: > 0 } story || ActualWidth <= 0) return 0;
        return Math.Clamp((int)(x / ActualWidth * story.Max) + 1, 1, story.Max);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var n = ChapterAt(e.GetPosition(this).X);
        if (n == _hoverChapter || Story is not { } story) return;
        _hoverChapter = n;
        ToolTip = n > 0 ? $"Cap. {n} · {MiniStory.CellText(story.Cells[n - 1])}" : null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        if (Story is not { Max: > 0 } story || width <= 0) return;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        // Barra: fondo, y las celdas por tramos del mismo estado (con hueco de 1 px si caben).
        var bar = new Rect(0, BarTop, width, BarHeight);
        dc.PushClip(new RectangleGeometry(bar, BarHeight / 2, BarHeight / 2));
        dc.DrawRectangle(TrackBrush, null, bar);
        var cell = width / story.Max;
        var gap = cell >= 3 ? 1 : 0;
        var i = 0;
        while (i < story.Max)
        {
            var state = story.Cells[i];
            var j = i + 1;
            if (gap == 0) while (j < story.Max && story.Cells[j] == state) j++;
            var rect = new Rect(i * cell, BarTop, Math.Max(0.5, (j - i) * cell - gap), BarHeight);
            if (state == MiniStoryCell.Read) dc.DrawRectangle(ReadBrush, null, rect);
            else
            {
                dc.DrawRectangle(MissingBrush, null, rect);
                if (state == MiniStoryCell.OnDisk)
                {
                    dc.PushOpacity(DiskOpacity);
                    dc.DrawRectangle(ReadBrush, null, rect);
                    dc.Pop();
                }
            }
            i = j;
        }
        dc.Pop();

        // Tramo del anime, encima de la barra, con su etiqueta.
        if (story.AnimeFrom is { } from && story.AnimeTo is { } to)
        {
            var x = story.Position(from) * width;
            var w = Math.Max(2, (to - from + 1) / (double)story.Max * width);
            dc.DrawRoundedRectangle(AnimeBrush, null, new Rect(x, AnimeTop, w, AnimeHeight), 2, 2);
            var label = Text(story.AnimeText, AnimeBrush, typeface, pixelsPerDip);
            dc.DrawText(label, new Point(Math.Clamp(x, 0, Math.Max(0, width - label.Width)), AnimeLabelTop));
        }

        // Cursor «sigues aquí · N», centrado bajo su capítulo sin salirse por los lados.
        var cx = Math.Clamp(story.Position(story.Cursor) * width, 0, width - 2);
        dc.DrawRoundedRectangle(CursorBrush, null, new Rect(cx, CursorTop, 2, CursorHeight), 1, 1);
        var cursor = Text(story.CursorLabel, LabelBrush, typeface, pixelsPerDip);
        dc.DrawText(cursor, new Point(Math.Clamp(cx + 1 - cursor.Width / 2, 0, Math.Max(0, width - cursor.Width)), CursorLabelTop));
    }

    private FormattedText Text(string text, Brush brush, Typeface typeface, double pixelsPerDip) =>
        new(text, CultureInfo.GetCultureInfo("es-ES"), FlowDirection.LeftToRight, typeface, 11, brush, pixelsPerDip);
}
