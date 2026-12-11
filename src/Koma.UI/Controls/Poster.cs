using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Koma.UI.Imaging;

namespace Koma.UI.Controls;

/// <summary>
/// Carátula de una serie en proporción 2:3. Muestra la imagen guardada si existe (decodificada en segundo plano por
/// <see cref="ImageCache.Loader"/>); mientras tanto, o si no hay, genera una carátula con los colores derivados del
/// título (siempre los mismos para la misma serie).
/// </summary>
public class Poster : Border
{
    /// <summary>Ancho al que se decodifica la imagen.</summary>
    public const int DecodeWidth = 400;

    // Pares de colores del prototipo: fondo oscuro y acento claro.
    private static readonly (string Bg, string Fg)[] Palette =
    [
        ("#123657", "#8FDCF2"), ("#1D1840", "#FFB26B"), ("#3A2414", "#E2B46A"), ("#2A0F3D", "#FF5FA2"),
        ("#3B0D14", "#FF6B5E"), ("#1F3A2A", "#F4E7C5"), ("#0D2526", "#5EF0D0"), ("#0E1B33", "#9FB7FF"),
        ("#3A2A1A", "#F2C27B"), ("#0F2E2A", "#FFD36B"), ("#2C1F33", "#C9A7FF"), ("#3A1D06", "#FFAB3D"),
    ];

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(Poster),
        new PropertyMetadata(null, (d, _) => ((Poster)d).Rebuild()));
    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(Poster),
        new PropertyMetadata(null, (d, _) => ((Poster)d).Rebuild()));
    public static readonly DependencyProperty ImagePathProperty = DependencyProperty.Register(nameof(ImagePath), typeof(string), typeof(Poster),
        new PropertyMetadata(null, (d, _) => ((Poster)d).Rebuild()));
    public static readonly DependencyProperty ShowTitleProperty = DependencyProperty.Register(nameof(ShowTitle), typeof(bool), typeof(Poster),
        new PropertyMetadata(true, (d, _) => ((Poster)d).Rebuild()));

    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Subtitle { get => (string?)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
    public string? ImagePath { get => (string?)GetValue(ImagePathProperty); set => SetValue(ImagePathProperty, value); }
    public bool ShowTitle { get => (bool)GetValue(ShowTitleProperty); set => SetValue(ShowTitleProperty, value); }

    public Poster()
    {
        CornerRadius = new CornerRadius(10);
        ClipToBounds = true;
        BorderThickness = new Thickness(1);
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        SizeChanged += (_, _) => UpdateClip();
        Rebuild();
    }

    /// <summary>Mantiene la proporción 2:3 a partir del ancho disponible o fijado.</summary>
    protected override Size MeasureOverride(Size constraint)
    {
        var width = !double.IsNaN(Width) ? Width : double.IsInfinity(constraint.Width) ? 160 : constraint.Width;
        var size = new Size(width, width * 1.5);
        base.MeasureOverride(size);
        return size;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var size = new Size(arrangeSize.Width, arrangeSize.Width * 1.5);
        base.ArrangeOverride(size);
        return size;
    }

    private void UpdateClip() =>
        Clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), CornerRadius.TopLeft, CornerRadius.TopLeft);

    private void Rebuild()
    {
        var path = ImagePath;
        if (!string.IsNullOrEmpty(path))
        {
            if (ImageCache.TryGet(path, DecodeWidth) is { } cached)
            {
                ShowImage(cached);
                return;
            }
            _ = LoadAsync(path);
        }
        ShowGenerated();
    }

    private async Task LoadAsync(string path)
    {
        var image = await ImageCache.LoadAsync(path, DecodeWidth);
        // Si mientras tanto la carátula pasó a otra serie, no se pisa.
        if (image is not null && ImagePath == path) ShowImage(image);
    }

    private void ShowImage(BitmapSource image)
    {
        Background = Brushes.Transparent;
        Child = new Image { Source = image, Stretch = Stretch.UniformToFill };
    }

    private void ShowGenerated()
    {
        var (bgHex, fgHex) = Palette[StableHash(Title ?? "") % Palette.Length];
        var bg = (Color)ColorConverter.ConvertFromString(bgHex);
        var fg = (Color)ColorConverter.ConvertFromString(fgHex);
        Background = new LinearGradientBrush(bg, Color.Multiply(bg, 0.55f) with { A = 255 }, 70);

        var root = new Grid();
        // Motivo geométrico: anillos concéntricos en el color de acento.
        var motif = new Viewbox { Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top };
        var canvas = new Canvas { Width = 200, Height = 300 };
        var variant = StableHash((Title ?? "") + "#") % 3;
        for (var i = 0; i < 4; i++)
        {
            var r = 22 + i * 22;
            var ring = new Ellipse
            {
                Width = r * 2, Height = r * 2,
                Stroke = new SolidColorBrush(fg) { Opacity = 0.85 - i * 0.18 },
                StrokeThickness = variant == 1 ? 9 - i * 2 : 3,
                StrokeDashArray = variant == 2 ? new DoubleCollection([4, 3]) : null,
            };
            Canvas.SetLeft(ring, 100 - r);
            Canvas.SetTop(ring, 120 - r);
            canvas.Children.Add(ring);
        }
        var initial = new TextBlock
        {
            Text = Initial(Title),
            FontSize = 46,
            FontWeight = FontWeights.ExtraBold,
            Foreground = new SolidColorBrush(fg),
            Width = 200,
            TextAlignment = TextAlignment.Center,
        };
        initial.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        Canvas.SetTop(initial, 90);
        canvas.Children.Add(initial);
        motif.Child = canvas;
        root.Children.Add(motif);

        if (ShowTitle && !string.IsNullOrWhiteSpace(Title))
        {
            var caption = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(10, 28, 10, 10),
                Background = new LinearGradientBrush(Colors.Transparent, Color.FromArgb(0xC0, 0, 0, 0), 90),
            };
            var stack = new StackPanel();
            var title = new TextBlock { Text = Title, Foreground = Brushes.White, FontWeight = FontWeights.ExtraBold, FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxHeight = 56, TextTrimming = TextTrimming.CharacterEllipsis };
            title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
            stack.Children.Add(title);
            if (!string.IsNullOrWhiteSpace(Subtitle))
                stack.Children.Add(new TextBlock { Text = Subtitle, Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 0) });
            caption.Child = stack;
            root.Children.Add(caption);
        }
        Child = root;
    }

    /// <summary>Color de acento de una serie (el mismo que su carátula generada), para el calendario.</summary>
    public static Color AccentFor(string? title) =>
        (Color)ColorConverter.ConvertFromString(Palette[StableHash(title ?? "") % Palette.Length].Fg);

    private static string Initial(string? title)
    {
        var t = (title ?? "").Trim();
        foreach (var article in new[] { "El ", "La ", "Los ", "Las ", "The ", "A " })
            if (t.StartsWith(article, StringComparison.OrdinalIgnoreCase) && t.Length > article.Length) { t = t[article.Length..]; break; }
        return t.Length > 0 ? char.ToUpperInvariant(t[0]).ToString() : "?";
    }

    private static int StableHash(string s)
    {
        unchecked
        {
            var h = 23;
            foreach (var c in s) h = h * 31 + c;
            return Math.Abs(h % 100_000);
        }
    }
}
