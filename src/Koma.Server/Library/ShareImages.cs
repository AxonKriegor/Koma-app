using Koma.Formats;
using SkiaSharp;

namespace Koma.Server.Library;

public sealed record ShareImage(byte[] Bytes, string ContentType);

public sealed record ShareFile(byte[] Bytes, string FileName, string ContentType);

/// <summary>Conversiones de imagen de Compartir (SkiaSharp 3): JPEG reducido, miniaturas y el aviso de página que falta.</summary>
public static class ShareImages
{
    private static readonly SKSamplingOptions Smooth = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static byte[]? _placeholder;

    /// <summary>Ancho según la cabecera (sin decodificar), o null si no se reconoce.</summary>
    public static int? Width(byte[] bytes) =>
        ImageHeader.TryRead(bytes.AsSpan(0, Math.Min(bytes.Length, ImageHeader.Prefix)), out _, out var w, out _) && w > 0 ? w : null;

    /// <summary>Decodifica (null si SkiaSharp no entiende el formato: lanza en vez de devolver null con algunos).</summary>
    private static SKBitmap? Decode(byte[] bytes)
    {
        try { return SKBitmap.Decode(bytes); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Decodifica y codifica en JPEG (reduciendo al ancho máximo si se pide); null si SkiaSharp no la entiende.</summary>
    public static byte[]? Jpeg(byte[] bytes, int? maxWidth, int quality = 88)
    {
        using var bitmap = Decode(bytes);
        if (bitmap is null) return null;
        SKBitmap? resized = null;
        try
        {
            if (maxWidth is { } mw && bitmap.Width > mw)
            {
                var h = Math.Max(1, (int)Math.Round(bitmap.Height * (double)mw / bitmap.Width));
                resized = bitmap.Resize(new SKImageInfo(mw, h), Smooth);
            }
            using var image = SKImage.FromBitmap(resized ?? bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            return data?.ToArray();
        }
        finally { resized?.Dispose(); }
    }

    /// <summary>Miniatura en JPEG que cabe en <paramref name="width"/>×<paramref name="height"/> (sin ampliar).</summary>
    public static byte[]? Thumbnail(byte[] bytes, int width, int height)
    {
        using var bitmap = Decode(bytes);
        if (bitmap is null || bitmap.Width < 1 || bitmap.Height < 1) return null;
        var scale = Math.Min(1.0, Math.Min((double)width / bitmap.Width, (double)height / bitmap.Height));
        SKBitmap? resized = null;
        try
        {
            if (scale < 1)
                resized = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(bitmap.Width * scale)), Math.Max(1, (int)Math.Round(bitmap.Height * scale))), Smooth);
            using var image = SKImage.FromBitmap(resized ?? bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 82);
            return data?.ToArray();
        }
        finally { resized?.Dispose(); }
    }

    /// <summary>Imagen de «falta esta página» (como el aviso del lector de escritorio).</summary>
    public static byte[] Placeholder()
    {
        if (_placeholder is { } p) return p;
        using var bitmap = new SKBitmap(800, 1200);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x2A, 0x2D, 0x34));
            using var font = new SKFont(SKTypeface.Default, 46);
            using var paint = new SKPaint { Color = new SKColor(0xE6, 0xE8, 0xEC), IsAntialias = true };
            canvas.DrawText("Falta esta página", 400, 580, SKTextAlign.Center, font, paint);
            font.Size = 28;
            paint.Color = new SKColor(0xA0, 0xA6, 0xB0);
            canvas.DrawText("Repárala desde Koma", 400, 640, SKTextAlign.Center, font, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 80);
        return _placeholder = data.ToArray();
    }
}
