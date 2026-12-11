using Koma.Core.Imaging;

namespace Koma.Cbz.Optimize;

/// <summary>
/// Ajustes de la tubería única de optimización (D-06). Hay una calidad y un umbral.
/// </summary>
/// <param name="Quality">Calidad WebP (1–100); null = no pasar a WebP (solo la optimización sin pérdida de PNG).</param>
/// <param name="MinSavingPercent">
/// Ahorro mínimo del conjunto (el capítulo o el CBZ) para darlo por bueno: con menos, se deja como estaba. Cada página
/// suelta se cambia solo si queda más chica (como en los dos orígenes). El 0,3 % + 1 KB del Compresor era otra cosa —la
/// compresión Deflate de cada entrada del ZIP— y sigue en <see cref="EntryPacker"/>.
/// </param>
/// <param name="OptimizePng">PNG que siguen en PNG: los mismos píxeles en menos bytes (<see cref="PngOptimizer"/>).</param>
/// <param name="SplitStrips">
/// Tiras más altas que lo que admite WebP: en partes («005_01», «005_02»…). Nunca en un capítulo con chapter.json (el
/// número de cada página tiene que seguir siendo el mismo).
/// </param>
/// <param name="MaxParallelism">Núcleos para recomprimir (0: todos).</param>
public sealed record OptimizeSettings(int? Quality = 80, double MinSavingPercent = OptimizeSettings.DefaultMinSavingPercent, bool OptimizePng = true,
    bool SplitStrips = true, int MaxParallelism = 0)
{
    /// <summary>Recomprimir una biblioteca entera por menos no compensa la pérdida.</summary>
    public const double DefaultMinSavingPercent = 15;

    public static readonly OptimizeSettings Default = new();

    /// <summary>¿Compensa? (<paramref name="before"/> → <paramref name="after"/> bytes, contra <see cref="MinSavingPercent"/>).</summary>
    public bool Worthwhile(long before, long after) => after < before && Saving(before, after) >= MinSavingPercent;

    /// <summary>Porcentaje ahorrado (0–100).</summary>
    public static double Saving(long before, long after) => before <= 0 ? 0 : (before - after) * 100.0 / before;

    internal int Parallelism => MaxParallelism > 0 ? MaxParallelism : Environment.ProcessorCount;
}

/// <summary>Qué se le hizo a una página.</summary>
public enum PageChange
{
    /// <summary>Quedó como venía.</summary>
    None,
    /// <summary>Pasó a WebP.</summary>
    Webp,
    /// <summary>PNG más chico sin cambiar ningún píxel.</summary>
    Png,
    /// <summary>Tira larga cortada en partes, cada una en WebP.</summary>
    Strip,
}

/// <summary>Una página después de la tubería.</summary>
/// <param name="Parts">Los bytes (una parte, o varias si era una tira cortada).</param>
/// <param name="Format">Formato real del resultado («webp», «png», «jpg»…; null si no se reconoce).</param>
/// <param name="Width">Medidas de la original (0 si no se leyeron): una WebP tiene que dar las mismas.</param>
public sealed record OptimizedPage(IReadOnlyList<byte[]> Parts, string? Format, PageChange Change, long Before, int Width = 0, int Height = 0)
{
    public byte[] Bytes => Parts[0];
    public long After => Parts.Sum(p => (long)p.Length);

    /// <summary>La extensión que le toca («.webp»), o la que tenía si no cambió de formato.</summary>
    public string Extension(string originalName) =>
        Change is PageChange.Webp or PageChange.Strip ? ".webp" : Path.GetExtension(originalName);
}

/// <summary>
/// La tubería de una página, la misma para el Compresor y para los capítulos (D-06): a WebP con la calidad elegida si
/// queda más chica; si es una tira demasiado alta para WebP, en partes (si se permite); si sigue en PNG, sin pérdida.
/// </summary>
public static class PageOptimizer
{
    public static OptimizedPage Process(byte[] bytes, OptimizeSettings settings) =>
        Process(bytes, settings.Quality, settings.OptimizePng, settings.SplitStrips);

    public static OptimizedPage Process(byte[] bytes, int? webpQuality, bool optimizePng, bool splitStrips)
    {
        var format = ImageFormat.Detect(bytes);
        int width = 0, height = 0;
        if (webpQuality is { } quality)
        {
            if (WebpEncoder.Encode(bytes, quality, out width, out height) is { } webp)
            {
                return new OptimizedPage([webp], "webp", PageChange.Webp, bytes.Length, width, height);
            }
            if (splitStrips && StripSplitter.IsLongStrip(width, height) && StripSplitter.Split(bytes, quality) is { } pieces)
            {
                return new OptimizedPage(pieces, "webp", PageChange.Strip, bytes.Length, width, height);
            }
        }
        if (format == "png" && optimizePng)
        {
            var smaller = PngOptimizer.Optimize(bytes);
            if (!ReferenceEquals(smaller, bytes)) return new OptimizedPage([smaller], "png", PageChange.Png, bytes.Length, width, height);
        }
        return new OptimizedPage([bytes], format, PageChange.None, bytes.Length, width, height);
    }

    /// <summary>
    /// Nombres de las partes de una tira: «005_01.webp», «005_02.webp»… (en orden natural, detrás de la 004). Una sola
    /// parte conserva el nombre.
    /// </summary>
    public static IReadOnlyList<string> PartNames(string name, int parts, string extension)
    {
        if (parts <= 1) return [Path.ChangeExtension(name, extension)];
        var stem = Path.ChangeExtension(name, null);
        var width = Math.Max(2, parts.ToString().Length);
        return Enumerable.Range(1, parts).Select(k => stem + "_" + k.ToString().PadLeft(width, '0') + extension).ToList();
    }
}
