using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Koma.Reader.Engine;

/// <summary>Imagen decodificada: píxeles BGRA premultiplicados (lo que usa directamente la interfaz).</summary>
public sealed record DecodedImage(int Width, int Height, byte[] Pixels)
{
    public int Stride => Width * 4;

    /// <summary>Memoria que ocupa (bytes).</summary>
    public long Bytes => (long)Width * Height * 4;
}

/// <summary>
/// Página decodificada, tal como se muestra (con el giro EXIF y el recorte de bordes aplicados).
/// </summary>
/// <param name="OriginalWidth">Ancho de la imagen original (ya girada según su EXIF).</param>
/// <param name="MeasuredWidth">Ancho de la imagen en la que se buscaron los bordes (<see cref="Crop"/> va en esas medidas).</param>
/// <param name="FullResolution">No se redujo: no hace falta volver a decodificarla por mucho que se amplíe.</param>
public sealed record DecodedPage(DecodedImage Image, int OriginalWidth, int OriginalHeight, CropBox Crop, int MeasuredWidth, int MeasuredHeight,
    bool FullResolution)
{
    /// <summary>Ancho / alto de lo que se ve (ya recortado).</summary>
    public double Aspect => (double)Crop.WidthOf(MeasuredWidth) / Crop.HeightOf(MeasuredHeight);

    /// <summary>Alto que tendría lo que se ve a tamaño original (para el ajuste 1:1).</summary>
    public int NaturalHeight => (int)Math.Round((double)Crop.HeightOf(MeasuredHeight) * OriginalHeight / Math.Max(1, MeasuredHeight));

    /// <summary>Ancho que tendría lo que se ve a tamaño original.</summary>
    public int NaturalWidth => (int)Math.Round((double)Crop.WidthOf(MeasuredWidth) * OriginalWidth / Math.Max(1, MeasuredWidth));
}

/// <summary>
/// Decodifica páginas (JPEG, PNG, WebP, GIF, BMP con SkiaSharp; AVIF, HEIC o JPEG XL con los códecs de Windows si
/// SkiaSharp no puede) en cualquier hilo: la interfaz solo recibe los píxeles listos. Se reduce al tamaño que se va a
/// mostrar para no gastar RAM; un JPEG grande se decodifica ya reducido (el códec lo hace por bloques, mucho más
/// rápido que decodificarlo entero y reducirlo después).
/// </summary>
public static class PageDecoder
{
    /// <summary>Ancho y alto sin decodificar la imagen (solo la cabecera), ya girados según el EXIF.</summary>
    public static (int Width, int Height)? Size(byte[] data)
    {
        using var codec = SKCodec.Create(SKData.CreateCopy(data));
        if (codec is null) return null;
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        return Swaps(codec.EncodedOrigin) ? (h, w) : (w, h);
    }

    /// <param name="maxWidth">Ancho máximo en píxeles (0 = sin límite).</param>
    /// <param name="maxHeight">Alto máximo en píxeles (0 = sin límite).</param>
    public static DecodedImage? Decode(byte[] data, int maxWidth = 0, int maxHeight = 0) => Decode(data, maxWidth, maxHeight, CropMode.None)?.Image;

    /// <summary>
    /// Decodifica con el recorte automático de bordes (<see cref="EdgeCrop"/>) si se pide: los márgenes se buscan en la
    /// imagen antes de reducirla al tamaño pedido (así el recorte no pierde nitidez).
    /// </summary>
    public static DecodedPage? Decode(byte[] data, int maxWidth, int maxHeight, CropMode crop, int tolerance = EdgeCrop.DefaultTolerance)
    {
        using var skData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(skData);
        if (codec is null) return DecodeWithWindows(data, maxWidth, maxHeight, crop, tolerance);
        var origin = codec.EncodedOrigin;
        var swap = Swaps(origin);
        var (ow, oh) = swap ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
        if (ow <= 0 || oh <= 0) return null;

        // El códec puede decodificar ya reducido (JPEG: 1/2, 1/4, 1/8): se pide lo más pequeño que no quede por debajo
        // de lo que se necesita (con el recorte, algo más: lo que se quita no cuenta).
        var need = Fit(ow, oh, maxWidth, maxHeight);
        var slack = crop == CropMode.None ? 1.0 : 1.0 / (1 - 2 * EdgeCrop.MaxPerSide);
        var desired = Math.Min(1.0, need * slack);
        var scaled = codec.Info.Size;
        for (var k = 1; k < 8 && desired < 1; k++)
        {
            // Los pasos del JPEG (k/8); los demás códecs dan lo que se les pida o el tamaño entero.
            if (k / 8.0 < desired) continue;
            var size = codec.GetScaledDimensions(k / 8f);
            if (size.Width >= codec.Info.Width * desired - 0.5 && size.Height >= codec.Info.Height * desired - 0.5) scaled = size;
            break;
        }
        var info = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        var result = codec.GetPixels(info, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            // Algunos códecs no saben reducir: entero y se reduce después.
            if (scaled == codec.Info.Size) return DecodeWithWindows(data, maxWidth, maxHeight, crop, tolerance);
            info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var full = new SKBitmap(info);
            if (codec.GetPixels(info, full.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            return Finish(full, origin, ow, oh, maxWidth, maxHeight, crop, tolerance);
        }
        return Finish(decoded, origin, ow, oh, maxWidth, maxHeight, crop, tolerance);
    }

    /// <summary>Gira según el EXIF, busca los bordes y reduce lo que queda al tamaño pedido.</summary>
    private static DecodedPage Finish(SKBitmap decoded, SKEncodedOrigin origin, int ow, int oh, int maxWidth, int maxHeight, CropMode crop, int tolerance)
    {
        using var oriented = Orient(decoded, origin);
        var bitmap = oriented ?? decoded;
        var box = crop == CropMode.None
            ? CropBox.None
            : EdgeCrop.Detect(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, bitmap.RowBytes, tolerance, topAndBottom: crop == CropMode.All);
        var source = new SKRectI(box.Left, box.Top, bitmap.Width - box.Right, bitmap.Height - box.Bottom);
        var image = Scale(bitmap, source, maxWidth, maxHeight, out var reduced);
        var full = !reduced && bitmap.Width >= ow && bitmap.Height >= oh;
        return new DecodedPage(image, ow, oh, box, bitmap.Width, bitmap.Height, full);
    }

    /// <summary>Escala para que w × h quepa en maxWidth × maxHeight (0 = sin límite); nunca amplía.</summary>
    internal static double Fit(int w, int h, int maxWidth, int maxHeight)
    {
        var scale = 1.0;
        if (maxWidth > 0 && w > maxWidth) scale = Math.Min(scale, (double)maxWidth / w);
        if (maxHeight > 0 && h > maxHeight) scale = Math.Min(scale, (double)maxHeight / h);
        return scale;
    }

    /// <summary>Copia la parte <paramref name="source"/> reducida a como mucho maxWidth × maxHeight, en BGRA premultiplicado.</summary>
    private static DecodedImage Scale(SKBitmap bitmap, SKRectI source, int maxWidth, int maxHeight, out bool reduced)
    {
        var scale = Fit(source.Width, source.Height, maxWidth, maxHeight);
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        reduced = w < source.Width || h < source.Height;
        if (!reduced && source.Left == 0 && source.Top == 0 && source.Width == bitmap.Width && source.Height == bitmap.Height
            && bitmap.RowBytes == bitmap.Width * 4 && bitmap.ColorType == SKColorType.Bgra8888)
        {
            return new DecodedImage(w, h, bitmap.GetPixelSpan().ToArray());
        }
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        using (var image = SKImage.FromBitmap(bitmap))
        {
            // Reducir mucho con un solo filtro deja dientes de sierra: con mipmaps se promedia bien.
            var sampling = reduced ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKFilterMode.Nearest);
            canvas.DrawImage(image, new SKRect(source.Left, source.Top, source.Right, source.Bottom), new SKRect(0, 0, w, h), sampling);
        }
        return new DecodedImage(w, h, target.GetPixelSpan().ToArray());
    }

    private static bool Swaps(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>La imagen girada o volteada según su EXIF, o null si ya está derecha.</summary>
    private static SKBitmap? Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return null;
        var (w, h) = (src.Width, src.Height);
        // x' = scaleX·x + skewX·y + transX ; y' = skewY·x + scaleY·y + transY
        var m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            _ => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1), // LeftBottom
        };
        var swap = Swaps(origin);
        var dst = new SKBitmap(new SKImageInfo(swap ? h : w, swap ? w : h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);
        canvas.SetMatrix(m);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    /// <summary>
    /// Lo que SkiaSharp no sabe abrir (AVIF, HEIC, JPEG XL…) con los códecs de Windows (WIC), si están instalados.
    /// </summary>
    private static DecodedPage? DecodeWithWindows(byte[] data, int maxWidth, int maxHeight, CropMode crop, int tolerance)
    {
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Pbgra32) frame = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            var (w, h) = (frame.PixelWidth, frame.PixelHeight);
            var pixels = new byte[w * h * 4];
            frame.CopyPixels(pixels, w * 4, 0);
            using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            pixels.CopyTo(bitmap.GetPixelSpan());
            return Finish(bitmap, SKEncodedOrigin.TopLeft, w, h, maxWidth, maxHeight, crop, tolerance);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException
                                      or System.Runtime.InteropServices.COMException or OverflowException)
        {
            return null; // no es una imagen o no hay códec
        }
    }
}
