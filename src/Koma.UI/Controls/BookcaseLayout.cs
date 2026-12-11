using System.Windows.Media;

namespace Koma.UI.Controls;

/// <summary>Una serie que hay que colocar en el estante: cuántos tomos (lomos) tiene y el ancho de cada lomo.</summary>
public readonly record struct ShelfSeries(int Key, int Volumes, double SpineWidth);

/// <summary>Un tramo de una serie en una balda: tomos <see cref="FirstVolume"/> (desde 0) a <see cref="FirstVolume"/> + <see cref="Count"/> − 1.</summary>
public readonly record struct ShelfSegment(int Key, int FirstVolume, int Count);

/// <summary>Ventana (en coordenadas relativas 0–1) del trozo de portada que muestra un lomo.</summary>
public readonly record struct ArtWindow(double X, double Y, double Width, double Height);

/// <summary>
/// Cálculos del estante de lomos (Mis series y Listas › Estante), sin ventanas: cómo se reparten los tomos en las baldas,
/// medidas de cada lomo, qué trozo de la portada enseña cada tomo y los colores del lomo a partir de la portada.
/// </summary>
public static class BookcaseLayout
{
    /// <summary>Separación entre dos tomos de la misma serie.</summary>
    public const double SpineGap = 1;
    /// <summary>Hueco entre una serie y la siguiente.</summary>
    public const double SeriesGap = 12;
    /// <summary>Medidas de referencia de un lomo (proporción 1:6) con portadas de 160 px; se escalan con el tamaño de portada.</summary>
    public const double BaseSpineWidth = 28;
    public const double BaseSpineHeight = 168;
    /// <summary>Grosor de los laterales del mueble y aire entre el lateral y el primer lomo.</summary>
    public const double SideWidth = 22;
    public const double InnerPadding = 12;
    /// <summary>Una serie que no cabe entera al final de una balda pasa a la siguiente si ocupa como mucho esta parte de una balda.</summary>
    public const double SmallSeriesFraction = 0.34;

    /// <summary>Lomos de ancho <paramref name="spineWidth"/> que caben en <paramref name="width"/> (al menos uno, para no atascarse).</summary>
    public static int Fit(double width, double spineWidth) =>
        width < spineWidth ? 0 : (int)Math.Floor((width + SpineGap) / (spineWidth + SpineGap) + 1e-9);

    /// <summary>
    /// Reparte las series en baldas de ancho <paramref name="width"/>, de forma continua y en orden: los tomos de una serie
    /// van juntos y una serie larga sigue en la balda siguiente. Una serie pequeña que no cabe entera al final de una balda
    /// pasa entera a la siguiente (si cabe en una balda vacía), y nunca se deja un tomo suelto al final de una balda.
    /// </summary>
    public static List<List<ShelfSegment>> Pack(IReadOnlyList<ShelfSeries> series, double width, double seriesGap = SeriesGap)
    {
        var rows = new List<List<ShelfSegment>>();
        var row = new List<ShelfSegment>();
        var used = 0d;

        void NewRow()
        {
            rows.Add(row);
            row = [];
            used = 0;
        }

        foreach (var s in series)
        {
            var w = Math.Max(1, s.SpineWidth);
            var left = Math.Max(1, s.Volumes);
            var first = 0;
            var capacity = Math.Max(1, Fit(width, w));
            while (left > 0)
            {
                var gap = row.Count > 0 ? seriesGap : 0;
                var fit = Fit(width - used - gap, w);
                if (row.Count == 0) fit = Math.Max(1, fit);
                if (fit <= 0)
                {
                    NewRow();
                    continue;
                }
                if (row.Count > 0 && fit < left)
                {
                    // No cabe entera: la pequeña pasa a la siguiente balda; de la grande no se deja un tomo suelto.
                    var small = first == 0 && left <= capacity && left <= Math.Max(2, capacity * SmallSeriesFraction);
                    if (small || fit < 2)
                    {
                        NewRow();
                        continue;
                    }
                }
                var n = Math.Min(fit, left);
                row.Add(new ShelfSegment(s.Key, first, n));
                used += gap + n * w + (n - 1) * SpineGap;
                first += n;
                left -= n;
                if (left > 0) NewRow();
            }
        }
        if (row.Count > 0) rows.Add(row);
        return rows;
    }

    /// <summary>Escala del estante según el tamaño de portada elegido (160 px = 1).</summary>
    public static double ScaleFor(double coverWidth) => Math.Clamp(coverWidth / 160, 0.8, 1.35);

    /// <summary>Cada serie tiene su formato (un poco más ancha o más alta), siempre el mismo.</summary>
    public static double SpineWidthFor(int seriesId, double scale) => Math.Round(BaseSpineWidth * scale * (0.93 + Mix(seriesId, 7) % 4 * 0.045));

    public static double SpineHeightFor(int seriesId, double scale) => Math.Round(BaseSpineHeight * scale * (0.93 + Mix(seriesId, 13) % 5 * 0.0175));

    /// <summary>Alto libre de una balda: el lomo más alto posible y aire para que se vea la luz.</summary>
    public static double InteriorHeightFor(double scale) => Math.Round(BaseSpineHeight * scale + 30 * scale);

    /// <summary>Alto de la ilustración al pie del lomo.</summary>
    public static double ArtHeightFor(double spineHeight) => Math.Round(spineHeight * 0.3);

    /// <summary>
    /// Trozo de la portada para el tomo <paramref name="volume"/> (desde 1): una franja con la proporción del hueco
    /// (<paramref name="slotAspect"/> = ancho / alto) que se desplaza por la ilustración de un tomo a otro.
    /// </summary>
    public static ArtWindow ArtWindowFor(int volume, double slotAspect, double imageAspect)
    {
        if (slotAspect <= 0 || imageAspect <= 0) return new ArtWindow(0, 0, 1, 1);
        var h = 0.42;
        var w = slotAspect * h / imageAspect;
        if (w > 1)
        {
            w = 1;
            h = Math.Min(1, imageAspect / slotAspect);
        }
        var v = Math.Max(1, volume) - 1;
        var x = Frac(v * 0.618034 + 0.41) * (1 - w);
        var y = 0.08 + Frac(v * 0.381966 + 0.23) * Math.Max(0, 0.9 - h - 0.08);
        return new ArtWindow(x, Math.Min(y, 1 - h), w, h);
    }

    // ===== Color del lomo

    /// <summary>Color neutro (gris cálido, distinto en cada serie) mientras no hay portada.</summary>
    public static Color NeutralFor(int seriesId)
    {
        var v = (byte)(52 + Mix(seriesId, 3) % 5 * 7);
        return Color.FromRgb(v, (byte)(v - 2), (byte)(v - 5));
    }

    /// <summary>Colores de un lomo: fondo, título y número.</summary>
    public readonly record struct SpineColors(Color Background, Color Title, Color Number);

    /// <summary>
    /// Colores del lomo a partir de los píxeles (BGRA) de una portada reducida: el fondo es el color que más abunda; el
    /// título, el color más vivo de la portada si se lee bien sobre el fondo (como las letras rojas sobre negro) y, si no,
    /// blanco hueso o casi negro.
    /// </summary>
    public static SpineColors ColorsFrom(ReadOnlySpan<byte> bgra)
    {
        const int bits = 3, levels = 1 << bits, shift = 8 - bits;
        var count = new int[levels * levels * levels];
        var sumR = new long[count.Length];
        var sumG = new long[count.Length];
        var sumB = new long[count.Length];
        var total = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            if (bgra[i + 3] < 128) continue;
            int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            var k = (r >> shift) << (2 * bits) | (g >> shift) << bits | b >> shift;
            count[k]++;
            sumR[k] += r;
            sumG[k] += g;
            sumB[k] += b;
            total++;
        }
        if (total == 0) return Readable(Color.FromRgb(58, 56, 53));

        int best = 0, vivid = -1;
        double vividScore = 0;
        for (var k = 0; k < count.Length; k++)
        {
            if (count[k] == 0) continue;
            if (count[k] > count[best]) best = k;
            var c = Average(k);
            var sat = Saturation(c);
            // Un color vivo con algo de presencia (al menos un 2 % de la portada).
            if (sat > 0.45 && count[k] >= total * 0.02 && Luminance(c) > 0.04)
            {
                var score = count[k] * sat * sat;
                if (score > vividScore)
                {
                    vividScore = score;
                    vivid = k;
                }
            }
        }

        var background = Tame(Average(best));
        var colors = Readable(background);
        if (vivid >= 0)
        {
            var accent = Average(vivid);
            if (Contrast(accent, background) >= 3.2 && Distance(accent, background) > 90) colors = colors with { Title = accent };
        }
        return colors;

        Color Average(int k) => Color.FromRgb((byte)(sumR[k] / count[k]), (byte)(sumG[k] / count[k]), (byte)(sumB[k] / count[k]));
    }

    /// <summary>Texto que se lee sobre el fondo: blanco hueso o casi negro.</summary>
    public static SpineColors Readable(Color background)
    {
        var light = Color.FromRgb(0xF4, 0xEF, 0xE4);
        var dark = Color.FromRgb(0x17, 0x13, 0x10);
        var text = Contrast(light, background) >= Contrast(dark, background) ? light : dark;
        return new SpineColors(background, text, text);
    }

    /// <summary>Evita fondos extremos (blanco o negro puros se ven planos): los acerca un poco al centro.</summary>
    public static Color Tame(Color c)
    {
        var l = Luminance(c);
        if (l > 0.86) return Mix(c, Color.FromRgb(0xEE, 0xE8, 0xDC), 0.35);
        if (l < 0.012) return Mix(c, Color.FromRgb(0x1C, 0x19, 0x17), 0.6);
        return c;
    }

    /// <summary>Luminancia relativa (WCAG).</summary>
    public static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255d;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>Contraste entre dos colores (WCAG, de 1 a 21).</summary>
    public static double Contrast(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Saturation(Color c)
    {
        var max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255d;
        var min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255d;
        return max <= 0 ? 0 : (max - min) / max;
    }

    private static double Distance(Color a, Color b) =>
        Math.Sqrt((a.R - b.R) * (a.R - b.R) + (a.G - b.G) * (a.G - b.G) + (a.B - b.B) * (a.B - b.B));

    public static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static double Frac(double v) => v - Math.Floor(v);

    /// <summary>Número estable a partir del id de la serie (el formato y el gris neutro no cambian entre sesiones).</summary>
    private static int Mix(int id, int salt)
    {
        unchecked
        {
            var h = (uint)id * 2654435761u ^ (uint)salt * 40503u;
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            return (int)(h & 0x7FFFFFFF);
        }
    }
}
