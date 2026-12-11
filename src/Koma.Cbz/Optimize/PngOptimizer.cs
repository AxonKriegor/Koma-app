using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Koma.Cbz.Optimize;

/// <summary>
/// Optimización de PNG SIN PÉRDIDA: los mismos píxeles en menos bytes. Una página en blanco y negro guardada en color
/// (RGB) pasa a gris de 8 bits, y se vuelve a comprimir con zlib al máximo y todos los filtros. El resultado se
/// decodifica y se compara píxel a píxel con el original: si no es idéntico o no es más chico, se queda el original.
/// No se tocan PNG de 16 bits, animados ni con perfil de color propio (iCCP, o gAMA/cHRM distintos de sRGB): ahí
/// cambiaría cómo se ven. Los que solo declaran sRGB (lo habitual) sí: sin la marca se toman igual como sRGB.
/// </summary>
public static class PngOptimizer
{
    public static byte[] Optimize(byte[] png)
    {
        if (!Eligible(png))
        {
            return png;
        }
        try
        {
            var original = DecodeRgba(png, out var width, out var height);
            if (original is null)
            {
                return png;
            }
            var opaque = true;
            var gray = true;
            for (var i = 0; i < original.Length; i += 4)
            {
                if (original[i + 3] != 255) opaque = false;
                if (original[i] != original[i + 1] || original[i] != original[i + 2]) gray = false;
                if (!opaque && !gray) break;
            }
            byte[]? candidate;
            if (gray && opaque)
            {
                var g = new byte[width * height];
                for (int i = 0, j = 0; j < g.Length; i += 4, j++) g[j] = original[i];
                candidate = Encode(g, new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque), width, level: 9);
            }
            else
            {
                // Color: zlib 6. El 9 tarda 5 veces más (2,5 s por página) para ganar un 3 %; en gris, con un cuarto de datos, sí compensa.
                candidate = Encode(original, new SKImageInfo(width, height, SKColorType.Rgba8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul), width * 4, level: 6);
            }
            if (candidate is null || candidate.Length >= png.Length)
            {
                return png;
            }
            // Comprobación: mismos píxeles exactos.
            var check = DecodeRgba(candidate, out var w2, out var h2);
            return check is not null && w2 == width && h2 == height && check.AsSpan().SequenceEqual(original) ? candidate : png;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            return png; // PNG raro: se deja tal cual
        }
    }

    /// <summary>8 bits o menos por canal, sin animación ni gestión de color.</summary>
    internal static bool Eligible(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || !png.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }
        if (png[24] > 8) return false; // 16 bits por canal
        var pos = 8;
        bool srgb = false, otherColor = false;
        while (pos + 12 <= png.Length)
        {
            var len = BinaryPrimitives.ReadUInt32BigEndian(png[pos..]);
            var type = png.Slice(pos + 4, 4);
            if (type.SequenceEqual("iCCP"u8) || type.SequenceEqual("acTL"u8))
            {
                return false; // perfil de color propio o PNG animado
            }
            if (type.SequenceEqual("sRGB"u8))
            {
                srgb = true;
            }
            else if (type.SequenceEqual("cHRM"u8))
            {
                otherColor = true;
            }
            else if (type.SequenceEqual("gAMA"u8) && len == 4 && pos + 12 <= png.Length)
            {
                // 45455 = 1/2,2: la gamma de sRGB, lo mismo que no decir nada.
                var gamma = BinaryPrimitives.ReadUInt32BigEndian(png[(pos + 8)..]);
                if (gamma is not (45454 or 45455)) otherColor = true;
            }
            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
            {
                // Con sRGB, gAMA y cHRM son solo el respaldo de lo mismo: se pueden quitar sin cambiar cómo se ve.
                return srgb || !otherColor;
            }
            pos += 12 + (int)Math.Min(len, int.MaxValue - 12);
        }
        return false;
    }

    /// <summary>Píxeles RGBA (sin premultiplicar) tal como están en el archivo.</summary>
    private static byte[]? DecodeRgba(byte[] data, out int width, out int height)
    {
        width = height = 0;
        using var stream = new SKMemoryStream(data);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var pixels = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var r = codec.GetPixels(info, handle.AddrOfPinnedObject());
            if (r is not (SKCodecResult.Success)) return null;
        }
        finally
        {
            handle.Free();
        }
        width = info.Width;
        height = info.Height;
        return pixels;
    }

    private static byte[]? Encode(byte[] pixels, SKImageInfo info, int rowBytes, int level)
    {
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), rowBytes);
            using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, level));
            return data?.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }
}
