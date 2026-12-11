using System.Runtime.InteropServices;
using System.Text;
using static Koma.Formats.Pdf.Pdfium;

namespace Koma.Formats.Pdf;

/// <summary>Una página dibujada: píxeles BGRA (premultiplicados, fondo blanco), fila tras fila.</summary>
public sealed record PdfBitmap(int Width, int Height, int Stride, byte[] Bgra);

/// <summary>
/// Cómo se guarda una página dibujada. <paramref name="quality"/>: la calidad WebP pedida (null: sin WebP). El de
/// serie (<see cref="PngWriter.Encode"/>) da PNG y no la usa; Koma pasa el de Koma.Cbz (WebP, o JPEG de calidad alta).
/// </summary>
public delegate byte[] PdfPageEncoder(PdfBitmap page, int? quality);

/// <summary>
/// Un PDF abierto una sola vez para todas sus páginas. De una página escaneada se saca su foto tal cual
/// (<see cref="Original"/>); las demás se dibujan (<see cref="Render"/>). Un PDF con contraseña no se abre (se avisa).
/// </summary>
/// <remarks>
/// Sin SkiaSharp: la página dibujada sale como píxeles (<see cref="PdfBitmap"/>) y la
/// comprobación de la foto original (medidas, sin giro EXIF) se hace leyendo la cabecera del JPEG.
/// </remarks>
public sealed class PdfDocument : IDisposable
{
    private GCHandle _pin;
    private IntPtr _doc;

    public int Count { get; }

    public PdfDocument(byte[] pdf)
    {
        try
        {
            lock (Sync)
            {
                Init();
                _pin = GCHandle.Alloc(pdf, GCHandleType.Pinned);
                _doc = FPDF_LoadMemDocument64(_pin.AddrOfPinnedObject(), (nuint)pdf.Length, null);
                if (_doc == IntPtr.Zero)
                {
                    var error = FPDF_GetLastError();
                    _pin.Free();
                    throw new InvalidDataException("No se pudo leer el PDF: " + error switch
                    {
                        4 => "tiene contraseña",
                        5 => "está protegido",
                        3 => "no es un PDF válido o está dañado",
                        _ => "error " + error,
                    });
                }
                Count = FPDF_GetPageCount(_doc);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("Falta pdfium.dll (reinstala Koma).", e);
        }
    }

    /// <summary>Un dato del PDF («Title», «Author»…), o null si no lo declara.</summary>
    public string? Meta(string tag)
    {
        lock (Sync)
        {
            var length = FPDF_GetMetaText(_doc, tag, null, 0);
            if (length <= 2) return null;
            var buffer = new byte[length];
            FPDF_GetMetaText(_doc, tag, buffer, length);
            var text = Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
            return text.Length == 0 ? null : text;
        }
    }

    /// <summary>Tamaño de la página en puntos (1/72 de pulgada).</summary>
    public (float Width, float Height) PageSize(int index)
    {
        lock (Sync)
        {
            var page = FPDF_LoadPage(_doc, index);
            if (page == IntPtr.Zero) return (0, 0);
            try
            {
                return (FPDF_GetPageWidthF(page), FPDF_GetPageHeightF(page));
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>
    /// La foto de una página escaneada tal como está guardada en el PDF (un JPEG), sin volver a dibujarla: es lo más rápido
    /// y no pierde nada. null si la página tiene algo más que esa foto (texto visible, dibujos, anotaciones…), si está
    /// girada, volteada o no ocupa la página entera, o si la foto no es un JPEG en gris o color que se vea igual fuera del PDF.
    /// </summary>
    public byte[]? Original(int index)
    {
        byte[] jpeg;
        int width, height;
        lock (Sync)
        {
            var page = FPDF_LoadPage(_doc, index);
            if (page == IntPtr.Zero) return null;
            try
            {
                if (FPDFPage_GetRotation(page) != 0 || FPDFPage_GetAnnotCount(page) > 0) return null;
                var image = IntPtr.Zero;
                var objects = FPDFPage_CountObjects(page);
                for (var i = 0; i < objects; i++)
                {
                    var obj = FPDFPage_GetObject(page, i);
                    switch (FPDFPageObj_GetType(obj))
                    {
                        case ObjImage when image == IntPtr.Zero:
                            image = obj;
                            break;
                        case ObjText when FPDFTextObj_GetTextRenderMode(obj) == TextInvisible:
                            break; // el texto de un OCR: no se ve
                        default:
                            return null;
                    }
                }
                if (image == IntPtr.Zero || FPDF_GetPageBoundingBox(page, out var box) == 0
                    || FPDFPageObj_GetBounds(image, out var left, out var bottom, out var right, out var top) == 0
                    || FPDFPageObj_GetMatrix(image, out var m) == 0)
                {
                    return null;
                }
                // Derecha (sin girar ni voltear) y cubriendo la página entera (con un 2 % de margen).
                float pw = box.Right - box.Left, ph = Math.Abs(box.Top - box.Bottom);
                float boxBottom = Math.Min(box.Top, box.Bottom), boxTop = Math.Max(box.Top, box.Bottom);
                if (Math.Abs(m.B) > 0.001 || Math.Abs(m.C) > 0.001 || m.A <= 0 || m.D <= 0 || pw <= 0 || ph <= 0
                    || Math.Abs(left - box.Left) > pw * 0.02 || Math.Abs(right - box.Right) > pw * 0.02
                    || Math.Abs(bottom - boxBottom) > ph * 0.02 || Math.Abs(top - boxTop) > ph * 0.02)
                {
                    return null;
                }
                if (FPDFImageObj_GetImageFilterCount(image) != 1 || Filter(image) != "DCTDecode") return null;
                // Gris o RGB (CMYK y otros espacios de color se verían distinto fuera del PDF).
                if (FPDFImageObj_GetImageMetadata(image, page, out var meta) == 0 || meta.BitsPerPixel is not (8 or 24)
                    || meta.ColorSpace is not (1 or 2 or 4 or 5 or 7))
                {
                    return null;
                }
                var size = FPDFImageObj_GetImageDataRaw(image, null, 0);
                if (size == 0) return null;
                jpeg = new byte[size];
                if (FPDFImageObj_GetImageDataRaw(image, jpeg, size) != size) return null;
                (width, height) = ((int)meta.Width, (int)meta.Height);
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }
        // Fuera del candado: que se lea igual afuera (mismo tamaño, gris o color, y sin giro EXIF, que el PDF no aplica).
        return ImageHeader.Jpeg(jpeg) is { Orientation: 1, Components: 1 or 3 } j && j.Width == width && j.Height == height ? jpeg : null;
    }

    private static string Filter(IntPtr image)
    {
        var length = FPDFImageObj_GetImageFilter(image, 0, null, 0);
        if (length == 0 || length > 64) return "";
        var buffer = new byte[length];
        FPDFImageObj_GetImageFilter(image, 0, buffer, length);
        return Encoding.ASCII.GetString(buffer).TrimEnd('\0');
    }

    /// <summary>La página dibujada, del tamaño de <see cref="PdfPages.PixelSize"/>.</summary>
    public PdfBitmap Render(int index)
    {
        lock (Sync)
        {
            var page = FPDF_LoadPage(_doc, index);
            if (page == IntPtr.Zero) throw new InvalidDataException($"No se pudo leer el PDF: la página {index + 1} está dañada");
            try
            {
                var (width, height) = PdfPages.PixelSize(FPDF_GetPageWidthF(page), FPDF_GetPageHeightF(page));
                var stride = width * 4;
                var pixels = new byte[(long)stride * height];
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    var bitmap = FPDFBitmap_CreateEx(width, height, BitmapBgra, pin.AddrOfPinnedObject(), stride);
                    if (bitmap == IntPtr.Zero) throw new InvalidDataException($"No se pudo dibujar la página {index + 1} del PDF");
                    try
                    {
                        FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF); // fondo blanco
                        FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, RenderAnnotations);
                    }
                    finally
                    {
                        FPDFBitmap_Destroy(bitmap);
                    }
                }
                finally
                {
                    pin.Free();
                }
                return new PdfBitmap(width, height, stride, pixels);
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (_doc != IntPtr.Zero) FPDF_CloseDocument(_doc);
            _doc = IntPtr.Zero;
        }
        if (_pin.IsAllocated) _pin.Free();
    }
}

/// <summary>
/// Medidas de las páginas dibujadas: 300 ppp con un alto máximo de <see cref="MaxHeight"/> px (un PDF de escaneos queda
/// nítido y uno con páginas enormes no da imágenes gigantes), y nunca más ancho que lo que admite WebP.
/// </summary>
public static class PdfPages
{
    public const int MaxHeight = 2400;

    /// <summary>Lado máximo de una imagen WebP (el mismo que <c>WebpEncoder.MaxSide</c> de Koma.Cbz).</summary>
    public const int MaxSide = 16383;

    /// <summary>Tamaño en píxeles de una página de <paramref name="w"/>×<paramref name="h"/> puntos: 300 ppp, con los topes.</summary>
    public static (int Width, int Height) PixelSize(float w, float h)
    {
        if (w <= 0 || h <= 0) (w, h) = (595, 842);
        var height = (int)Math.Clamp(Math.Round(h * 300 / 72), 200, MaxHeight);
        var width = (int)Math.Max(1, Math.Round(height * (double)w / h));
        // Una página muy apaisada no pasa del ancho que admite WebP.
        if (width > MaxSide)
        {
            width = MaxSide;
            height = (int)Math.Max(1, Math.Round(width * (double)h / w));
        }
        return (width, height);
    }
}
