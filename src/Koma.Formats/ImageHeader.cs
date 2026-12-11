using System.Buffers.Binary;
using Koma.Core.Imaging;

namespace Koma.Formats;

/// <summary>
/// Medidas de una imagen leyendo solo su cabecera (sin decodificarla): JPEG, PNG, GIF, BMP y WebP. Para saber si una
/// página es doble antes de dibujarla. Koma.Formats no usa SkiaSharp: esto alcanza para eso.
/// </summary>
public static class ImageHeader
{
    /// <summary>Lo que se lee primero; un JPEG con mucho EXIF o perfil de color puede pedir más (<see cref="MaxPrefix"/>).</summary>
    public const int Prefix = 64 * 1024;

    public const int MaxPrefix = 1024 * 1024;

    /// <summary>Formato y medidas (tal como se ven: con el giro EXIF de un JPEG aplicado). false si no se pudo leer.</summary>
    public static bool TryRead(ReadOnlySpan<byte> h, out string? format, out int width, out int height)
    {
        width = height = 0;
        format = ImageFormat.Detect(h);
        switch (format)
        {
            case "png" when h.Length >= 24:
                width = BinaryPrimitives.ReadInt32BigEndian(h[16..]);
                height = BinaryPrimitives.ReadInt32BigEndian(h[20..]);
                break;
            case "gif" when h.Length >= 10:
                width = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
                height = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
                break;
            case "bmp" when h.Length >= 26:
                width = BinaryPrimitives.ReadInt32LittleEndian(h[18..]);
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(h[22..])); // negativo: de arriba abajo
                break;
            case "webp":
                (width, height) = Webp(h);
                break;
            case "jpg":
                if (Jpeg(h) is not { } j) return false;
                (width, height) = j.Orientation >= 5 ? (j.Height, j.Width) : (j.Width, j.Height); // 5–8: girada 90°
                break;
        }
        return width > 0 && height > 0;
    }

    private static (int, int) Webp(ReadOnlySpan<byte> h)
    {
        if (h.Length < 30) return (0, 0);
        var chunk = h.Slice(12, 4);
        if (chunk.SequenceEqual("VP8 "u8))
        {
            // Cuadro clave: 3 bytes de etiqueta, 9D 01 2A, y ancho y alto de 14 bits.
            if (h[23] != 0x9D || h[24] != 0x01 || h[25] != 0x2A) return (0, 0);
            return (BinaryPrimitives.ReadUInt16LittleEndian(h[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(h[28..]) & 0x3FFF);
        }
        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (h[20] != 0x2F) return (0, 0);
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(h[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }
        if (chunk.SequenceEqual("VP8X"u8))
        {
            return ((h[24] | h[25] << 8 | h[26] << 16) + 1, (h[27] | h[28] << 8 | h[29] << 16) + 1);
        }
        return (0, 0);
    }

    /// <summary>Lo que dice la cabecera de un JPEG.</summary>
    /// <param name="Orientation">Giro EXIF (1 = derecho; 2–8, girado o volteado).</param>
    public readonly record struct JpegInfo(int Width, int Height, int Components, int Orientation);

    /// <summary>Medidas, componentes (1 gris, 3 color, 4 CMYK) y giro EXIF de un JPEG; null si no se encuentra su SOF.</summary>
    public static JpegInfo? Jpeg(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return null;
        var orientation = 1;
        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) return null;
            var marker = b[i + 1];
            if (marker == 0xFF) { i++; continue; } // relleno
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; } // sin largo
            if (marker is 0xD9 or 0xDA) return null; // terminó la cabecera sin SOF
            var len = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
            if (len < 2) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (i + 10 > b.Length) return null;
                return new JpegInfo(BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]), b[i + 9], orientation);
            }
            if (marker == 0xE1 && i + 4 + len <= b.Length) orientation = ExifOrientation(b.Slice(i + 4, len - 2)) ?? orientation;
            i += 2 + len;
        }
        return null;
    }

    /// <summary>La etiqueta 0x0112 (Orientation) del IFD0 de un bloque APP1 «Exif».</summary>
    private static int? ExifOrientation(ReadOnlySpan<byte> app1)
    {
        if (app1.Length < 14 || !app1.StartsWith("Exif\0\0"u8)) return null;
        var tiff = app1[6..];
        var little = tiff[0] == 'I';
        if (!little && tiff[0] != 'M') return null;
        ushort U16(ReadOnlySpan<byte> s) => little ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
        uint U32(ReadOnlySpan<byte> s) => little ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
        var ifd = U32(tiff[4..]);
        if (ifd + 2 > tiff.Length) return null;
        var count = U16(tiff[(int)ifd..]);
        for (var k = 0; k < count; k++)
        {
            var at = (int)ifd + 2 + k * 12;
            if (at + 12 > tiff.Length) return null;
            if (U16(tiff[at..]) == 0x0112) return U16(tiff[(at + 8)..]);
        }
        return null;
    }

    /// <summary>Lee el principio de un flujo (lo justo para la cabecera) y devuelve formato y medidas.</summary>
    public static async ValueTask<(string? Format, int Width, int Height)> ReadAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[Prefix];
        var n = await s.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (TryRead(buffer.AsSpan(0, n), out var f, out var w, out var h) || f != "jpg" || n < buffer.Length) return (f, w, h);
        // Un JPEG con la cabecera más larga: un poco más.
        var more = new byte[MaxPrefix];
        buffer.AsSpan(0, n).CopyTo(more);
        n += await s.ReadAtLeastAsync(more.AsMemory(n), more.Length - n, throwOnEndOfStream: false, ct);
        TryRead(more.AsSpan(0, n), out f, out w, out h);
        return (f, w, h);
    }
}
