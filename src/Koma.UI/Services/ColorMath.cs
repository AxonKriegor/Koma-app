using System.Globalization;
using System.Windows.Media;

namespace Koma.UI.Services;

/// <summary>Cuentas de color para los acentos generados, los fondos y el selector de color: contraste WCAG, mezclas, HSV y HSL.</summary>
public static class ColorMath
{
    /// <summary>Luminancia relativa (WCAG 2.x).</summary>
    public static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255d;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>Contraste entre dos colores opacos (WCAG, de 1 a 21).</summary>
    public static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>De <paramref name="a"/> a <paramref name="b"/> (0 = a, 1 = b), opaco.</summary>
    public static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>Un color translúcido pintado sobre un fondo opaco: el color que se ve.</summary>
    public static Color Over(Color top, Color background) => Mix(background, Color.FromRgb(top.R, top.G, top.B), top.A / 255d);

    /// <summary>
    /// Acerca <paramref name="color"/> a <paramref name="towards"/> poco a poco hasta que tenga al menos
    /// <paramref name="ratio"/> de contraste con <paramref name="against"/> (o llegue a él).
    /// </summary>
    public static Color WithContrast(Color color, Color against, double ratio, Color towards)
    {
        for (var i = 0; i < 40 && Contrast(color, against) < ratio; i++) color = Mix(color, towards, 0.06);
        return color;
    }

    /// <summary>Tono (0–360), saturación y valor (0–1).</summary>
    public static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255d, g = c.G / 255d, b = c.B / 255d;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        var h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
        return (h, max == 0 ? 0 : d / max, max);
    }

    public static Color FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromRgb(Byte(r + m), Byte(g + m), Byte(b + m));
    }

    /// <summary>Saturación HSL (0–1) de un color.</summary>
    public static double HslSaturation(Color c)
    {
        double r = c.R / 255d, g = c.G / 255d, b = c.B / 255d;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        return max == min ? 0 : (max - min) / (1 - Math.Abs(2 * l - 1));
    }

    public static Color FromHsl(double h, double s, double l)
    {
        h = (h % 360 + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var v = l + c / 2;
        return FromHsv(h, v == 0 ? 0 : c / v, v);
    }

    /// <summary>«#RRGGBB» (sin transparencia).</summary>
    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>Lee «#RRGGBB» o «RRGGBB» (mayúsculas o minúsculas, con espacios alrededor).</summary>
    public static bool TryParseHex(string? text, out Color color)
    {
        color = default;
        var s = text?.Trim();
        if (string.IsNullOrEmpty(s)) return false;
        if (s[0] == '#') s = s[1..];
        if (s.Length != 6 || !int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    private static byte Byte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
}
