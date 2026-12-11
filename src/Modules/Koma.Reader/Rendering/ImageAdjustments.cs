using System.Text.Json.Serialization;

namespace Koma.Reader.Rendering;

/// <summary>
/// Ajustes de imagen (C), como los de la demo: brillo, contraste y gamma, más la nitidez y el modo nocturno.
/// Los aplica la tarjeta gráfica al pintar (<see cref="PageFilterEffect"/>), así
/// que moverlos no vuelve a decodificar nada y la vista previa es en vivo.
/// </summary>
public sealed record ImageAdjustments
{
    /// <summary>Brillo en %, de 40 a 160 (100 = sin cambio; multiplica, como brightness() de CSS).</summary>
    public double Brightness { get; init; } = 100;
    /// <summary>Contraste en %, de 40 a 160 (100 = sin cambio).</summary>
    public double Contrast { get; init; } = 100;
    /// <summary>Gamma de 0,4 a 2,2 (1 = sin cambio; más de 1 aclara los medios tonos).</summary>
    public double Gamma { get; init; } = 1;
    /// <summary>Nitidez de 0 a 1 (para escaneos viejos o borrosos).</summary>
    public double Sharpness { get; init; }
    /// <summary>Modo nocturno: off, invert (papel oscuro y tinta clara, con tono cálido) o dim (atenuar y templar).</summary>
    public string Night { get; init; } = "off";

    public static ImageAdjustments None { get; } = new();

    public static readonly string[] NightModes = ["off", "invert", "dim"];

    /// <summary>Sin ningún ajuste: no hace falta el sombreador.</summary>
    [JsonIgnore]
    public bool IsNeutral => Normalize() == None;

    /// <summary>Valores dentro de su rango y redondeados (los deslizadores dan decimales sueltos).</summary>
    public ImageAdjustments Normalize() => new()
    {
        Brightness = Clean(Brightness, 40, 160, 100, 0),
        Contrast = Clean(Contrast, 40, 160, 100, 0),
        Gamma = Clean(Gamma, 0.4, 2.2, 1, 2),
        Sharpness = Clean(Sharpness, 0, 1, 0, 2),
        Night = Night is "invert" or "dim" ? Night : "off",
    };

    private static double Clean(double v, double min, double max, double neutral, int digits)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return neutral;
        var r = Math.Round(Math.Clamp(v, min, max), digits);
        return r == 0 ? 0 : r; // sin «−0»
    }
}

/// <summary>Constantes que recibe el sombreador (registros c0 y c1).</summary>
public readonly record struct FilterConstants(double Brightness, double Contrast, double InverseGamma, double Sharpen, double Invert, double Dim);

/// <summary>
/// Lo que hace el sombreador (Rendering/PageFilter.hlsl) píxel a píxel, aquí en la CPU para poder probarlo y para que
/// las dos versiones digan lo mismo. Orden: nitidez, brillo, contraste, gamma y modo nocturno. Los canales van de 0 a 1.
/// </summary>
public static class ImageAdjustmentMath
{
    /// <summary>Cantidad de la máscara de enfoque con la nitidez al máximo.</summary>
    public const double MaxSharpen = 1.0;

    /// <summary>Tinte del modo «invertir»: el blanco del papel pasa a un negro cálido y la tinta a un crema suave.</summary>
    public static readonly (double R, double G, double B) InvertTint = (1.0, 0.9, 0.72);
    /// <summary>Tinte del modo «atenuar»: menos luz y menos azul.</summary>
    public static readonly (double R, double G, double B) DimTint = (0.62, 0.56, 0.45);

    public static FilterConstants Constants(ImageAdjustments a)
    {
        a = a.Normalize();
        return new FilterConstants(a.Brightness / 100, a.Contrast / 100, 1 / a.Gamma, a.Sharpness * MaxSharpen,
            a.Night == "invert" ? 1 : 0, a.Night == "dim" ? 1 : 0);
    }

    /// <summary>Máscara de enfoque de un canal: el centro menos la media de sus cuatro vecinos, amplificado.</summary>
    public static double Sharpen(double center, double neighbourSum, double amount) =>
        Math.Clamp(center + amount * (4 * center - neighbourSum), 0, 1);

    /// <summary>Un píxel (sin la nitidez, que necesita a los vecinos: <see cref="Sharpen"/>).</summary>
    public static (double R, double G, double B) Apply(FilterConstants k, double r, double g, double b)
    {
        // brillo
        r = Sat(r * k.Brightness);
        g = Sat(g * k.Brightness);
        b = Sat(b * k.Brightness);
        // contraste
        r = Sat((r - 0.5) * k.Contrast + 0.5);
        g = Sat((g - 0.5) * k.Contrast + 0.5);
        b = Sat((b - 0.5) * k.Contrast + 0.5);
        // gamma (como feFuncX type="gamma" con exponente 1/gamma)
        r = Math.Pow(Math.Max(r, 0.00001), k.InverseGamma);
        g = Math.Pow(Math.Max(g, 0.00001), k.InverseGamma);
        b = Math.Pow(Math.Max(b, 0.00001), k.InverseGamma);
        // modo nocturno
        r = Lerp(r, (1 - r) * InvertTint.R, k.Invert);
        g = Lerp(g, (1 - g) * InvertTint.G, k.Invert);
        b = Lerp(b, (1 - b) * InvertTint.B, k.Invert);
        r *= Lerp(1, DimTint.R, k.Dim);
        g *= Lerp(1, DimTint.G, k.Dim);
        b *= Lerp(1, DimTint.B, k.Dim);
        return (r, g, b);
    }

    private static double Sat(double v) => Math.Clamp(v, 0, 1);
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
