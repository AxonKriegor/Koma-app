using SkiaSharp;

namespace Koma.Server.Epub;

/// <summary>
/// Prepara una página para tinta electrónica: recorte de márgenes lisos, ajuste a la pantalla (sin ampliar), escala de
/// grises (JPEG de un canal) y JPEG con la calidad pedida.
/// </summary>
public static class EpubImage
{
    private static readonly SKSamplingOptions Smooth = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>JPEG listo y su tamaño, o null si SkiaSharp no puede decodificar la imagen (p. ej. AVIF).</summary>
    public static (byte[] Jpeg, int Width, int Height)? Process(byte[] source, EpubOptions o)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(source));
        if (codec is null) return null;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null || bitmap.Width < 4 || bitmap.Height < 4) return null;

        var crop = o.Trim ? TrimRect(bitmap) : new SKRectI(0, 0, bitmap.Width, bitmap.Height);
        var scale = o.Width > 0 && o.Height > 0 ? Math.Min(1.0, Math.Min((double)o.Width / crop.Width, (double)o.Height / crop.Height)) : 1.0;
        var w = Math.Max(1, (int)Math.Round(crop.Width * scale));
        var h = Math.Max(1, (int)Math.Round(crop.Height * scale));

        using var target = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        using (var decoded = SKImage.FromBitmap(bitmap))
        {
            canvas.Clear(SKColors.White); // las transparencias de los PNG quedan sobre blanco
            using var paint = new SKPaint { IsAntialias = true };
            if (o.Grayscale)
            {
                paint.ColorFilter = SKColorFilter.CreateColorMatrix(
                [
                    0.299f, 0.587f, 0.114f, 0, 0,
                    0.299f, 0.587f, 0.114f, 0, 0,
                    0.299f, 0.587f, 0.114f, 0, 0,
                    0, 0, 0, 1, 0,
                ]);
            }
            canvas.DrawImage(decoded, new SKRect(crop.Left, crop.Top, crop.Right, crop.Bottom), new SKRect(0, 0, w, h), Smooth, paint);
        }
        SKImage image;
        if (o.Grayscale)
        {
            // Ya es gris (R = G = B): se queda un canal y el JPEG sale en escala de grises de verdad.
            var rgba = target.GetPixelSpan();
            var gray = new byte[w * h];
            for (int i = 0, j = 0; i < gray.Length; i++, j += 4) gray[i] = rgba[j];
            image = SKImage.FromPixelCopy(new SKImageInfo(w, h, SKColorType.Gray8, SKAlphaType.Opaque), gray, w);
        }
        else image = SKImage.FromBitmap(target);
        using (image)
        {
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(o.Quality, 40, 100));
            return data is null ? null : (data.ToArray(), w, h);
        }
    }

    /// <summary>
    /// Zona con contenido: se quitan los márgenes del color de las esquinas (si las cuatro coinciden y son casi blancas o
    /// casi negras). Se analiza una copia pequeña; nunca se recorta más de la mitad de la página.
    /// </summary>
    internal static SKRectI TrimRect(SKBitmap bitmap)
    {
        var full = new SKRectI(0, 0, bitmap.Width, bitmap.Height);
        var sw = Math.Min(400, bitmap.Width);
        var sh = Math.Max(1, (int)Math.Round(bitmap.Height * (double)sw / bitmap.Width));
        using var small = new SKBitmap(new SKImageInfo(sw, sh, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(small))
        using (var decoded = SKImage.FromBitmap(bitmap))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(decoded, new SKRect(0, 0, sw, sh), new SKSamplingOptions(SKFilterMode.Linear));
        }
        var px = small.GetPixelSpan().ToArray();
        int Lum(int x, int y)
        {
            var i = (y * sw + x) * 4;
            return (px[i] + px[i + 1] + px[i + 2]) / 3;
        }
        int[] corners = [Lum(0, 0), Lum(sw - 1, 0), Lum(0, sh - 1), Lum(sw - 1, sh - 1)];
        if (corners.Max() - corners.Min() > 30) return full;
        var bg = (int)corners.Average();
        if (bg is > 55 and < 200) return full;
        const int threshold = 48;
        bool RowHas(int y)
        {
            var n = 0;
            for (var x = 0; x < sw; x++) if (Math.Abs(Lum(x, y) - bg) > threshold && ++n > Math.Max(1, sw / 200)) return true;
            return false;
        }
        bool ColHas(int x, int top, int bottom)
        {
            var n = 0;
            for (var y = top; y <= bottom; y++) if (Math.Abs(Lum(x, y) - bg) > threshold && ++n > Math.Max(1, sh / 200)) return true;
            return false;
        }
        int t = 0, b = sh - 1;
        while (t < b && !RowHas(t)) t++;
        while (b > t && !RowHas(b)) b--;
        int l = 0, r = sw - 1;
        while (l < r && !ColHas(l, t, b)) l++;
        while (r > l && !ColHas(r, t, b)) r--;
        // Un pequeño margen para no pegar el dibujo al borde de la pantalla.
        var mx = Math.Max(1, sw / 100);
        var my = Math.Max(1, sh / 100);
        l = Math.Max(0, l - mx); r = Math.Min(sw - 1, r + mx);
        t = Math.Max(0, t - my); b = Math.Min(sh - 1, b + my);
        if (r - l + 1 < sw / 2 || b - t + 1 < sh / 2) return full; // página casi vacía: mejor no tocarla
        var k = (double)bitmap.Width / sw;
        var rect = new SKRectI((int)Math.Floor(l * k), (int)Math.Floor(t * k), (int)Math.Ceiling((r + 1) * k), (int)Math.Ceiling((b + 1) * k));
        rect.Intersect(full);
        return rect.Width < 4 || rect.Height < 4 ? full : rect;
    }
}
