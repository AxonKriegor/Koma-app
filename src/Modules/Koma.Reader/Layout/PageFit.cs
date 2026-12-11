namespace Koma.Reader.Layout;

/// <summary>Ajuste de tamaño de la vista (W / H / P / O).</summary>
public enum FitMode
{
    /// <summary>Al ancho de la ventana (W).</summary>
    Width,
    /// <summary>Al alto de la ventana (H).</summary>
    Height,
    /// <summary>La vista entera a la vista: el menor de los dos (P).</summary>
    Page,
    /// <summary>Tamaño original, 1:1 (O).</summary>
    Original,
}

/// <summary>Una página de la vista para el ajuste: proporción ancho/alto y alto original en píxeles.</summary>
public readonly record struct FitPage(double Aspect, int NaturalHeight);

/// <summary>Resultado del ajuste.</summary>
/// <param name="BoxWidth">Ancho de la vista en pantalla, ya girada y con el zoom (lo que ocupa en el área de lectura).</param>
/// <param name="BoxHeight">Alto de la vista en pantalla, ya girada y con el zoom.</param>
/// <param name="PageHeight">Alto de cada página sin girar (todas iguales: van una junto a la otra).</param>
/// <param name="PageWidths">Ancho de cada página sin girar.</param>
public sealed record FitResult(double BoxWidth, double BoxHeight, double PageHeight, IReadOnlyList<double> PageWidths);

/// <summary>
/// Cálculo de tamaños (el mismo que layoutR de koma-demo.html). Sea A la
/// proporción del par, la suma de las proporciones ancho/alto de sus páginas; girada 90° o 270°, 1/A. Ancho: ancho =
/// ancho del área; Alto: alto = alto del área; Página: el menor de los dos; 1:1: el tamaño natural (el alto de la página
/// más alta). El zoom multiplica el resultado. Sin «agrandar», los
/// ajustes al ancho y al alto dejan en su tamaño natural la página que ya cabe; «página» siempre la ajusta.
/// </summary>
public static class PageFit
{
    /// <summary>Margen alrededor de la vista (8 px por lado, como la demo).</summary>
    public const double Margin = 16;

    /// <summary>Zoom mínimo y máximo: del 30 % al 500 %.</summary>
    public const double MinZoom = 0.3;
    public const double MaxZoom = 5;
    /// <summary>Cada paso de zoom (+ / −) suma o resta 10 puntos (100 % → 110 % → 120 %…).</summary>
    public const double ZoomStep = 0.1;
    /// <summary>Cada muesca de Ctrl + rueda: también 10 puntos.</summary>
    public const double WheelStep = 0.1;
    /// <summary>Proporción supuesta de una página aún sin leer (la de un tomo de manga).</summary>
    public const double DefaultAspect = 0.7;

    public static FitResult Compute(FitMode fit, double viewportWidth, double viewportHeight, IReadOnlyList<FitPage> pages, int rotation, double zoom,
                                    bool enlarge = true)
    {
        if (pages.Count == 0) return new FitResult(0, 0, 0, []);
        var aspects = pages.Select(p => p.Aspect > 0 ? p.Aspect : DefaultAspect).ToArray();
        var sum = aspects.Sum();
        var turned = IsTurned(rotation);
        var a = turned ? 1 / sum : sum;
        var cw = Math.Max(50, viewportWidth - Margin);
        var ch = Math.Max(50, viewportHeight - Margin);
        // Tamaño natural en pantalla (girado): para no agrandar.
        var natural = pages.Max(p => p.NaturalHeight > 0 ? p.NaturalHeight : 0);
        var naturalW = turned ? natural : natural * sum;
        var naturalH = turned ? natural * sum : natural;
        double bw, bh;
        switch (fit)
        {
            case FitMode.Width when !enlarge && natural > 0 && naturalW <= cw:
            case FitMode.Height when !enlarge && natural > 0 && naturalH <= ch:
                bw = naturalW;
                bh = naturalH;
                break;
            case FitMode.Width:
                bw = cw;
                bh = bw / a;
                break;
            case FitMode.Height:
                bh = ch;
                bw = bh * a;
                break;
            case FitMode.Page:
                if (cw / ch > a)
                {
                    bh = ch;
                    bw = bh * a;
                }
                else
                {
                    bw = cw;
                    bh = bw / a;
                }
                break;
            default:
                var h = pages.Max(p => p.NaturalHeight > 0 ? p.NaturalHeight : 0);
                if (h <= 0) h = (int)ch; // sin tamaño conocido: como «alto»
                var w = h * sum;
                bw = turned ? h : w;
                bh = turned ? w : h;
                break;
        }
        zoom = ClampZoom(zoom);
        bw *= zoom;
        bh *= zoom;
        var pageHeight = turned ? bw : bh;
        return new FitResult(bw, bh, pageHeight, aspects.Select(x => pageHeight * x).ToList());
    }

    /// <summary>Girada de lado (90° o 270°).</summary>
    public static bool IsTurned(int rotation) => Normalize(rotation) % 180 != 0;

    /// <summary>0, 90, 180 o 270.</summary>
    public static int Normalize(int rotation) => ((rotation % 360) + 360) % 360 / 90 * 90;

    /// <summary>El giro siguiente (R): 90° más.</summary>
    public static int Rotate(int rotation) => Normalize(rotation + 90);

    /// <summary>El giro a la izquierda (L): 90° menos.</summary>
    public static int RotateLeft(int rotation) => Normalize(rotation - 90);

    public static double ClampZoom(double zoom) =>
        double.IsNaN(zoom) || zoom <= 0 ? 1 : Math.Round(Math.Clamp(zoom, MinZoom, MaxZoom), 3);

    /// <summary>Zoom tras un paso (+ o −, o la rueda): suma o resta, en puntos enteros de porcentaje.</summary>
    public static double StepZoom(double zoom, bool zoomIn, double step = ZoomStep) =>
        ClampZoom(Math.Round((zoomIn ? zoom + step : zoom - step) * 100) / 100);
}
