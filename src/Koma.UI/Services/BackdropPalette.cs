using System.Windows.Media;

namespace Koma.UI.Services;

/// <summary>
/// Los fondos del tema oscuro (<see cref="KomaBackdrop"/>): los colores de superficie, línea y ejes que sustituye
/// <see cref="ThemeService"/> encima de Tokens.xaml. El texto y los semánticos no cambian: están pensados para fondos
/// oscuros y se leen igual en todos.
/// </summary>
public static class BackdropPalette
{
    /// <summary>Las claves que cambia un fondo, de la más oscura a la más clara salvo las de línea y ejes.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "ChromeColor", "BgColor", "SurfaceColor", "Surface2Color", "Surface3Color", "HoverColor", "LineColor", "LineSoftColor",
        "AxisColor", "TooltipColor", "GridLineColor", "Heat0Color",
    ];

    /// <summary>Los fondos con su nombre, en el orden de Ajustes › Apariencia.</summary>
    public static IReadOnlyList<(KomaBackdrop Backdrop, string Name)> All { get; } =
    [
        (KomaBackdrop.Midnight, "Medianoche"), (KomaBackdrop.Black, "Negro"), (KomaBackdrop.Charcoal, "Carbón"), (KomaBackdrop.Tinted, "Del acento"),
    ];

    public static string NameOf(KomaBackdrop backdrop) => All.FirstOrDefault(b => b.Backdrop == backdrop).Name ?? All[0].Name;

    /// <summary>Los colores de un fondo; el teñido toma el tono de <paramref name="accent"/>.</summary>
    public static IReadOnlyDictionary<string, Color> Colors(KomaBackdrop backdrop, Color accent) => backdrop switch
    {
        KomaBackdrop.Black => Table("#000000", "#050506", "#0C0C0E", "#131316", "#1B1B20", "#25252C", "#2A2A31", "#17171B", "#34343C", "#000000", "#18181D", "#17171C"),
        KomaBackdrop.Charcoal => Table("#0E0E0E", "#141414", "#1B1B1B", "#222222", "#2A2A2A", "#343434", "#383838", "#242424", "#424242", "#0A0A0A", "#262626", "#242424"),
        KomaBackdrop.Tinted => Tinted(accent),
        // Medianoche: los de Tokens.xaml (una prueba vigila que sigan siendo iguales).
        _ => Table("#070B17", "#0B1020", "#11182B", "#161F36", "#1D2844", "#22304F", "#26324F", "#19223A", "#2D3A5A", "#020611", "#1B2541", "#17233C"),
    };

    /// <summary>Del tono del acento, con la saturación contenida (un rojo puro de fondo cansaría) y muy oscuro.</summary>
    private static Dictionary<string, Color> Tinted(Color accent)
    {
        var (h, _, _) = ColorMath.ToHsv(accent);
        var s = Math.Clamp(ColorMath.HslSaturation(accent), 0, 1) * 0.55;
        Color L(double lightness) => ColorMath.FromHsl(h, s, lightness);
        return Keys.Zip(new[] { L(0.03), L(0.045), L(0.07), L(0.09), L(0.115), L(0.15), L(0.165), L(0.1), L(0.2), L(0.02), L(0.1), L(0.1) })
            .ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);
    }

    private static Dictionary<string, Color> Table(params string[] hex) =>
        Keys.Zip(hex).ToDictionary(x => x.First, x => (Color)ColorConverter.ConvertFromString(x.Second), StringComparer.Ordinal);
}
