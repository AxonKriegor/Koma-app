namespace Koma.Core.Imaging;

/// <summary>
/// Formato real de una imagen según sus primeros bytes (la extensión puede mentir), si está completa (no truncada) y qué
/// nombres se toman como páginas.
/// </summary>
public static class ImageFormat
{
    /// <summary>
    /// Formatos que llegan de las fuentes web y que el descargador guarda como «001.jpg», «002.webp»… (sin punto). Para
    /// reconocer páginas en carpetas o archivos usa
    /// <see cref="PageExtensions"/>.
    /// </summary>
    public static readonly string[] WebFormats = ["jpg", "png", "webp", "gif", "avif", "bmp"];

    /// <summary>Extensiones (con punto) que se toman como páginas de un CBZ, una carpeta o un archivo comprimido.</summary>
    public static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".webp", ".gif", ".avif", ".bmp", ".jxl", ".heic", ".tif", ".tiff",
    };

    public static bool IsImageName(string name) =>
        PageExtensions.Contains(Path.GetExtension(name)) && !Path.GetFileName(name).StartsWith("._", StringComparison.Ordinal); // basura de macOS

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JxlContainer = [0, 0, 0, 0x0C, 0x4A, 0x58, 0x4C, 0x20];
    private static readonly byte[] JpegEnd = [0xFF, 0xD9];

    /// <summary>
    /// «jpg», «png», «webp», «gif», «avif», «heic», «bmp», «jxl», «tif» o null. Hacen falta al menos 12 bytes.
    /// </summary>
    /// <remarks>
    /// Se usa la comprobación estricta (la firma PNG completa, «GIF87a»/«GIF89a» y BMP con al menos su cabecera de
    /// 26 bytes) y se reconocen también HEIC, JPEG XL y TIFF.
    /// </remarks>
    public static string? Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length < 12) return null;
        if (h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return "jpg";
        if (h.StartsWith(PngSignature)) return "png";
        if (h.StartsWith("RIFF"u8) && h.Slice(8, 4).SequenceEqual("WEBP"u8)) return "webp";
        if (h.StartsWith("GIF87a"u8) || h.StartsWith("GIF89a"u8)) return "gif";
        if (h.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = h.Slice(8, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "avif";
            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8)) return "heic";
        }
        if (h.StartsWith("BM"u8) && h.Length >= 26) return "bmp";
        if ((h[0] == 0xFF && h[1] == 0x0A) || h.StartsWith(JxlContainer)) return "jxl";
        if (h.StartsWith("II*\0"u8) || h.StartsWith("MM\0*"u8)) return "tif";
        return null;
    }

    /// <summary>
    /// La imagen no está cortada: JPEG termina en FFD9, PNG en IEND, GIF en ';', WebP según su cabecera. Los demás
    /// formatos no se comprueban (se dan por completos).
    /// </summary>
    public static bool LooksComplete(ReadOnlySpan<byte> b, string format) => format switch
    {
        _ when b.Length < 12 => false,
        "webp" => b.Length >= BitConverter.ToUInt32(b.Slice(4, 4)) + 8L,
        "jpg" => b[Math.Max(0, b.Length - 64)..].IndexOf(JpegEnd) >= 0,
        "png" => b[Math.Max(0, b.Length - 12)..].IndexOf("IEND"u8) >= 0,
        "gif" => b[^1] == (byte)';',
        _ => true,
    };

    /// <summary>Tipo MIME por la extensión del archivo («x.webp» → «image/webp»); lo desconocido, como JPEG.</summary>
    public static string ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif", ".avif" => "image/avif", ".bmp" => "image/bmp",
        ".jxl" => "image/jxl", ".heic" => "image/heic", ".tif" or ".tiff" => "image/tiff",
        _ => "image/jpeg",
    };
}
