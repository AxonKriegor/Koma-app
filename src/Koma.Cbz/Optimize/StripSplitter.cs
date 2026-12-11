using Koma.Core.Imaging;
using SkiaSharp;

namespace Koma.Cbz.Optimize;

/// <summary>
/// Tiras largas de webtoon: WebP no admite más de 16383 px de alto, así que una tira más larga se corta en partes
/// parecidas (de hasta unos 12 000 px) y cada parte va en WebP. El corte se busca cerca de cada punto ideal, en la fila
/// más pareja (el blanco o negro entre viñetas), para no partir un dibujo ni un globo de texto. En modo tira (webtoon),
/// los lectores muestran las partes una debajo de otra, sin que se note.
/// </summary>
public static class StripSplitter
{
    /// <summary>Alto buscado de cada parte.</summary>
    public const int PieceHeight = 12000;

    // Una tira de 800 × 60 000 son 190 MB en memoria: de a dos a la vez, aunque haya muchos núcleos.
    private static readonly SemaphoreSlim Gate = new(2);

    private static readonly HashSet<string> Convertible = ["jpg", "png", "bmp", "tif"];

    /// <summary>Es una tira que WebP no admite entera (más alta que su máximo), pero de ancho normal.</summary>
    public static bool IsLongStrip(int width, int height) => height > WebpEncoder.MaxSide && width is > 0 and <= WebpEncoder.MaxSide;

    /// <summary>Las partes en WebP, de arriba abajo; null si no es una tira larga o si no conviene (se deja como venía).</summary>
    public static List<byte[]>? Split(byte[] data, int quality)
    {
        if (ImageFormat.Detect(data) is not { } format || !Convertible.Contains(format)) return null;
        try
        {
            using var codec = SKCodec.Create(SKData.CreateCopy(data));
            if (codec is null || codec.EncodedOrigin != SKEncodedOrigin.TopLeft) return null;
            var (w, h) = (codec.Info.Width, codec.Info.Height);
            if (!IsLongStrip(w, h)) return null;
            Gate.Wait();
            try
            {
                var alpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
                using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, alpha));
                if (codec.GetPixels(bmp.Info, bmp.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
                var cuts = Cuts(bmp);
                var pieces = new List<byte[]>(cuts.Count - 1);
                for (var k = 0; k + 1 < cuts.Count; k++)
                {
                    using var part = new SKBitmap();
                    if (!bmp.ExtractSubset(part, new SKRectI(0, cuts[k], w, cuts[k + 1]))) return null;
                    if (WebpEncoder.Encode(part, quality) is not { } webp) return null;
                    pieces.Add(webp);
                }
                return pieces.Sum(p => (long)p.Length) < data.Length ? pieces : null;
            }
            finally
            {
                Gate.Release();
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NullReferenceException or OutOfMemoryException)
        {
            return null; // dañada o demasiado grande: se deja como venía
        }
    }

    /// <summary>Filas donde se corta, con 0 y el alto incluidos (partes de alto parecido, ninguna mayor al máximo de WebP).</summary>
    internal static List<int> Cuts(SKBitmap bmp)
    {
        var h = bmp.Height;
        var n = (int)Math.Ceiling(h / (double)PieceHeight);
        var window = Math.Min(800, h / n / 10);
        var cuts = new List<int> { 0 };
        for (var k = 1; k < n; k++)
        {
            var target = (int)((long)h * k / n);
            var from = Math.Max(cuts[^1] + 1, target - window);
            var to = Math.Min(h - 1, target + window);
            int best = target, bestScore = int.MaxValue;
            for (var y = from; y <= to; y++)
            {
                var score = Busy(bmp, y);
                if (score < bestScore || (score == bestScore && Math.Abs(y - target) < Math.Abs(best - target)))
                {
                    best = y;
                    bestScore = score;
                }
            }
            cuts.Add(best);
        }
        cuts.Add(h);
        return cuts;
    }

    /// <summary>Qué tan «movida» es una fila: diferencia entre su píxel más claro y el más oscuro (0 = fila pareja).</summary>
    private static int Busy(SKBitmap bmp, int y)
    {
        var row = bmp.GetPixelSpan().Slice(y * bmp.RowBytes, bmp.Width * 4);
        int min = 255, max = 0;
        for (var x = 0; x < row.Length; x += 8) // una de cada dos columnas
        {
            var lum = (row[x] * 2 + row[x + 1] * 5 + row[x + 2]) >> 3;
            if (lum < min) min = lum;
            if (lum > max) max = lum;
        }
        return max - min;
    }
}
