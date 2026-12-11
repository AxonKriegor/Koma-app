namespace Koma.UI.Controls;

/// <summary>Colocación de una portada del carrusel según su distancia a la central (en portadas; negativa a la izquierda).</summary>
/// <param name="X">Desplazamiento horizontal del centro, en anchos de portada.</param>
/// <param name="Scale">Escala vertical (las laterales, más pequeñas).</param>
/// <param name="ScaleX">Escala horizontal: la vertical más el escorzo del giro.</param>
/// <param name="SkewY">Inclinación en grados que simula la perspectiva del giro.</param>
/// <param name="Opacity">Las de los extremos se desvanecen.</param>
/// <param name="Shade">Oscurecido del lado lejano (0 en la central).</param>
/// <param name="ZIndex">Las más cercanas al centro, encima.</param>
public readonly record struct CoverFlowSlot(double X, double Scale, double ScaleX, double SkewY, double Opacity, double Shade, int ZIndex);

/// <summary>
/// Cálculos del carrusel de portadas (sin WPF, para poder probarlos): dónde va cada portada y qué portadas
/// hay que materializar. La posición es fraccionaria durante la animación.
/// </summary>
public static class CoverFlowLayout
{
    /// <summary>Centro de la primera lateral, en anchos de portada desde el centro de la central.</summary>
    public const double FirstGap = 0.82;
    /// <summary>Separación entre laterales sucesivas (se solapan como un mazo de cartas).</summary>
    public const double Step = 0.30;
    /// <summary>Inclinación máxima de las laterales, en grados.</summary>
    public const double MaxSkew = 7;

    public static CoverFlowSlot For(double offset, int radius)
    {
        var distance = Math.Abs(offset);
        var a = Math.Min(distance, 1);               // 0 en el centro → 1 en la primera lateral
        var far = Math.Max(0, distance - 1);         // laterales más allá de la primera
        var sign = Math.Sign(offset);
        var scale = Math.Max(0.55, 1 - 0.18 * a - 0.05 * far);
        var scaleX = scale * (1 - 0.40 * a);
        var x = sign * (a * FirstGap + far * Step);
        var opacity = Math.Clamp(radius - distance, 0, 1);
        var shade = Math.Min(0.8, 0.5 * a + 0.07 * far);
        return new CoverFlowSlot(x, scale, scaleX, sign * MaxSkew * a, opacity, shade, 1000 - (int)Math.Round(distance * 10));
    }

    /// <summary>Primera y última portada que se materializan alrededor de la posición (como mucho 2·radio + 2).</summary>
    public static (int First, int Last) Window(double position, int count, int radius)
    {
        if (count <= 0) return (0, -1);
        var first = Math.Max(0, (int)Math.Floor(position) - radius);
        var last = Math.Min(count - 1, (int)Math.Ceiling(position) + radius);
        return (first, last);
    }

    /// <summary>Avance suave hacia el destino (amortiguado, independiente de los fotogramas por segundo).</summary>
    public static double Approach(double position, double target, double seconds, double speed = 12)
    {
        var next = position + (target - position) * (1 - Math.Exp(-Math.Max(0, seconds) * speed));
        return Math.Abs(target - next) < 0.002 ? target : next;
    }

    /// <summary>
    /// Ancho de la portada central según el sitio disponible: cabe en alto (con su reflejo) y deja sitio a unas
    /// cuatro laterales por lado. Portadas de proporción 2:3.
    /// </summary>
    public static double CoverWidth(double width, double height, double reflection)
    {
        var byHeight = Math.Max(40, (height - 8) / (1 + reflection + 0.03)) / 1.5;
        var byWidth = width / (2 * (FirstGap + 3 * Step) + 1.1);
        return Math.Max(40, Math.Min(byHeight, byWidth));
    }
}
