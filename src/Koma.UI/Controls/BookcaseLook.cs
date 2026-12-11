using System.Windows;
using System.Windows.Media;

namespace Koma.UI.Controls;

/// <summary>
/// Materiales del mueble del estante (ébano, nogal, roble, blanco) y color de la tira LED. Son colores propios del mueble,
/// los mismos en el tema oscuro y en el claro. Los pinceles se crean una vez y se congelan.
/// </summary>
public sealed class BookcaseLook
{
    /// <summary>Lateral izquierdo y derecho: veta vertical, con la arista exterior iluminada.</summary>
    public required Brush SideLeft { get; init; }
    public required Brush SideRight { get; init; }
    /// <summary>Copete (arriba) y zócalo (abajo): veta horizontal.</summary>
    public required Brush Crown { get; init; }
    public required Brush Plinth { get; init; }
    /// <summary>Fondo del hueco de cada balda (la trasera del mueble).</summary>
    public required Brush Back { get; init; }
    /// <summary>Canto frontal de la balda y su cara de arriba.</summary>
    public required Brush BoardFront { get; init; }
    public required Brush BoardTop { get; init; }
    /// <summary>Arista iluminada (bisel) y línea de sombra.</summary>
    public required Brush Highlight { get; init; }
    public required Brush Seam { get; init; }
    /// <summary>Muestra para el editor (un trozo de madera).</summary>
    public required Brush Swatch { get; init; }
    /// <summary>Fuerza de las sombras de los rincones (en una madera clara se notan menos).</summary>
    public double ShadowStrength { get; init; } = 1;
    /// <summary>Fuerza del resplandor LED (sobre una trasera clara se nota mucho más).</summary>
    public double GlowStrength { get; init; } = 1;
    public required string Label { get; init; }

    private static readonly Dictionary<string, BookcaseLook> Cache = [];

    public static string LabelOf(string material) => material switch
    {
        "nogal" => "Nogal", "roble" => "Roble", "blanco" => "Blanco hueso", _ => "Ébano",
    };

    public static BookcaseLook For(string? material)
    {
        var key = material is "nogal" or "roble" or "blanco" ? material : "ebano";
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var look)) return look;
            look = key switch
            {
                "nogal" => Create(key, Hex("#2A1A11"), Hex("#4A2F1F"), Hex("#6E4930"), Hex("#1A100A"), 0.9, 0.9),
                "roble" => Create(key, Hex("#6B4B2C"), Hex("#9C7348"), Hex("#C9A06C"), Hex("#4A331F"), 0.75, 0.75),
                "blanco" => Create(key, Hex("#C9C2B5"), Hex("#E4DED3"), Hex("#F8F5EF"), Hex("#CFC8BB"), 0.45, 0.4),
                _ => Create(key, Hex("#0E0A08"), Hex("#1D1511"), Hex("#2E231C"), Hex("#090706"), 1, 1),
            };
            Cache[key] = look;
            return look;
        }
    }

    /// <summary>Color de la tira LED; null para «acento» (la vista usa el color de acento del tema, que puede cambiar).</summary>
    public static Brush? LedBrush(string? ledColor) => ledColor switch
    {
        "fria" => ColdLed,
        "acento" => null,
        _ => WarmLed,
    };

    private static readonly Brush WarmLed = Frozen(new SolidColorBrush(Hex("#FFB24E")));
    private static readonly Brush ColdLed = Frozen(new SolidColorBrush(Hex("#CFE5FF")));

    public static string LedLabelOf(string ledColor) => ledColor switch { "fria" => "Fría", "acento" => "Color de acento", _ => "Cálida" };

    private static BookcaseLook Create(string key, Color dark, Color mid, Color light, Color back, double shadow, double glow) => new()
    {
        Label = LabelOf(key),
        SideLeft = Frozen(Grain(dark, mid, light, new Point(0, 0), new Point(1, 0), 11, rimAtStart: true)),
        SideRight = Frozen(Grain(dark, mid, light, new Point(0, 0), new Point(1, 0), 17, rimAtStart: false)),
        Crown = Frozen(Grain(dark, mid, light, new Point(0, 0), new Point(0, 1), 5, rimAtStart: true)),
        Plinth = Frozen(Grain(dark, mid, BookcaseLayout.Mix(mid, dark, 0.3), new Point(0, 0), new Point(0, 1), 23, rimAtStart: true)),
        Back = Frozen(new LinearGradientBrush(
            [
                new GradientStop(BookcaseLayout.Mix(back, Colors.Black, 0.25), 0),
                new GradientStop(back, 0.35),
                new GradientStop(BookcaseLayout.Mix(back, mid, 0.18), 0.7),
                new GradientStop(back, 1),
            ], new Point(0, 0), new Point(0, 1))),
        BoardFront = Frozen(Grain(BookcaseLayout.Mix(dark, mid, 0.4), mid, light, new Point(0, 0), new Point(0, 1), 31, rimAtStart: true)),
        BoardTop = Frozen(new LinearGradientBrush(BookcaseLayout.Mix(mid, Colors.Black, 0.35), BookcaseLayout.Mix(light, mid, 0.4), 90)),
        Highlight = Frozen(new SolidColorBrush(Color.FromArgb(key == "blanco" ? (byte)0xCC : (byte)0x4D, 0xFF, 0xF4, 0xE2))),
        Seam = Frozen(new SolidColorBrush(Color.FromArgb(key == "blanco" ? (byte)0x40 : (byte)0x99, 0, 0, 0))),
        Swatch = Frozen(Grain(dark, mid, light, new Point(0, 0), new Point(1, 1), 3, rimAtStart: true)),
        ShadowStrength = shadow,
        GlowStrength = glow,
    };

    /// <summary>Veta de madera: franjas de tonos cercanos con separaciones irregulares (siempre las mismas por semilla).</summary>
    private static LinearGradientBrush Grain(Color dark, Color mid, Color light, Point start, Point end, int seed, bool rimAtStart)
    {
        var stops = new GradientStopCollection();
        var random = new Random(seed);
        var tones = new[] { mid, BookcaseLayout.Mix(mid, dark, 0.45), BookcaseLayout.Mix(mid, light, 0.35), BookcaseLayout.Mix(mid, dark, 0.2), BookcaseLayout.Mix(mid, light, 0.15) };
        // Arista exterior iluminada (bisel) y sombra en la interior.
        stops.Add(new GradientStop(rimAtStart ? light : dark, 0));
        var offset = 0.06;
        while (offset < 0.94)
        {
            stops.Add(new GradientStop(tones[random.Next(tones.Length)], offset));
            offset += 0.05 + random.NextDouble() * 0.11;
        }
        stops.Add(new GradientStop(BookcaseLayout.Mix(mid, dark, 0.5), 0.95));
        stops.Add(new GradientStop(rimAtStart ? dark : light, 1));
        return new LinearGradientBrush(stops, start, end);
    }

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
