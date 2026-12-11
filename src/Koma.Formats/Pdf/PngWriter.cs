using System.Buffers.Binary;
using System.IO.Compression;

namespace Koma.Formats.Pdf;

/// <summary>
/// PNG de color de 8 bits (RGB, sin transparencia: la página de PDF tiene fondo blanco) con zlib rápido y el filtro «Up»
/// en cada fila. Es el codificador de serie de una página dibujada cuando no hay SkiaSharp (Koma.Formats no lo usa): sin
/// pérdida y lo bastante rápido para el lector. Para guardar en un CBZ, Koma pasa el de Koma.Cbz (WebP o JPEG).
/// </summary>
public static class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrc();

    /// <summary>El codificador de serie (no usa la calidad).</summary>
    public static readonly PdfPageEncoder Encoder = (page, _) => Encode(page);

    public static byte[] Encode(PdfBitmap page)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, page.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], page.Height);
        ihdr[8] = 8; // bits por canal
        ihdr[9] = 2; // RGB
        Chunk(ms, "IHDR"u8, ihdr);
        Chunk(ms, "IDAT"u8, Pixels(page));
        Chunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    /// <summary>Las filas (BGRA → RGB, filtro «Up»: cada byte menos el de arriba) comprimidas con zlib.</summary>
    private static byte[] Pixels(PdfBitmap page)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowBytes = page.Width * 3;
            var row = new byte[rowBytes + 1];
            var previous = new byte[rowBytes];
            var current = new byte[rowBytes];
            for (var y = 0; y < page.Height; y++)
            {
                var src = page.Bgra.AsSpan(y * page.Stride, page.Width * 4);
                for (int x = 0, j = 0; x < src.Length; x += 4, j += 3)
                {
                    current[j] = src[x + 2];
                    current[j + 1] = src[x + 1];
                    current[j + 2] = src[x];
                }
                row[0] = 2; // Up
                for (var j = 0; j < rowBytes; j++) row[j + 1] = (byte)(current[j] - previous[j]);
                z.Write(row);
                (previous, current) = (current, previous);
            }
        }
        return ms.ToArray();
    }

    private static void Chunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        s.Write(n);
        s.Write(type);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(n, crc);
        s.Write(n);
    }

    private static uint Crc(uint c, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }
}
