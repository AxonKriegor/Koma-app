using Koma.Core.Imaging;
using SkiaSharp;

namespace Koma.Cbz.Optimize;

/// <summary>
/// Páginas a WebP con pérdida (la calidad la elige el usuario). Solo JPG, PNG, BMP y TIFF: un WebP no se vuelve a
/// comprimir (perdería calidad otra vez sin ganar casi nada) y GIF y AVIF no se tocan (un GIF puede ser animado). Se deja
/// la original si no se puede convertir sin riesgo: lado mayor a 16383 px (tiras largas de webtoon: WebP no admite más),
/// rotación por EXIF o varias imágenes (APNG) —se perdería— o si no sale más liviana.
/// </summary>
/// <remarks>
/// Las imágenes animadas no se tocan.
/// </remarks>
public static class WebpEncoder
{
    /// <summary>Lado máximo de una imagen WebP.</summary>
    public const int MaxSide = 16383;

    private static readonly HashSet<string> Convertible = ["jpg", "png", "bmp", "tif"];

    /// <summary>¿Este formato (de <see cref="ImageFormat.Detect"/>) se puede pasar a WebP?</summary>
    public static bool CanConvert(string? format) => format is not null && Convertible.Contains(format);

    /// <summary>La página en WebP, o null para dejar la original.</summary>
    public static byte[]? Encode(byte[] data, int quality) => Encode(data, quality, out _, out _);

    /// <param name="width">Ancho de la imagen (0 si no se pudo leer).</param>
    public static byte[]? Encode(byte[] data, int quality, out int width, out int height)
    {
        width = height = 0;
        if (!CanConvert(ImageFormat.Detect(data))) return null;
        try
        {
            using var codec = SKCodec.Create(SKData.CreateCopy(data));
            if (codec is null) return null;
            var info = codec.Info;
            (width, height) = (info.Width, info.Height);
            if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft || codec.FrameCount > 1) return null;
            if (info.Width <= 0 || info.Height <= 0 || info.Width > MaxSide || info.Height > MaxSide) return null;
            using var bmp = SKBitmap.Decode(codec);
            if (bmp is null) return null;
            var bytes = Encode(bmp, quality);
            return bytes is not null && bytes.Length < data.Length ? bytes : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NullReferenceException)
        {
            return null; // datos dañados: se deja como venía
        }
    }

    /// <summary>Una imagen ya dibujada (p. ej. una página de PDF) en WebP, o null si no se pudo.</summary>
    public static byte[]? Encode(SKBitmap bmp, int quality)
    {
        if (bmp.Width <= 0 || bmp.Height <= 0 || bmp.Width > MaxSide || bmp.Height > MaxSide) return null;
        using var pixmap = bmp.PeekPixels();
        using var webp = pixmap?.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, Math.Clamp(quality, 1, 100)));
        if (webp is null) return null;
        var bytes = webp.ToArray();
        // Se puede volver a abrir y tiene el mismo tamaño.
        using var check = SKCodec.Create(SKData.CreateCopy(bytes));
        return check is not null && check.Info.Width == bmp.Width && check.Info.Height == bmp.Height ? bytes : null;
    }

    /// <summary>
    /// Píxeles BGRA ya dibujados (una página de PDF de Koma.Formats) en WebP o, sin calidad o si WebP no se pudo, en JPEG
    /// de calidad alta (92): lo que hacía <c>PdfPages.Encode</c> del Compresor. Sirve de codificador para el ayudante
    /// <c>--pdf-render</c>.
    /// </summary>
    public static byte[] EncodeBgra(int width, int height, int stride, byte[] bgra, int? quality)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap();
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(bgra, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            bmp.InstallPixels(info, pin.AddrOfPinnedObject(), stride);
            if (quality is { } q && Encode(bmp, q) is { } webp) return webp;
            using var jpeg = bmp.Encode(SKEncodedImageFormat.Jpeg, 92);
            return jpeg.ToArray();
        }
        finally
        {
            pin.Free();
        }
    }
}
