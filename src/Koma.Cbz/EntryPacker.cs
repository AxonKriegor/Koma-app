using System.IO.Compression;
using Koma.Core.Imaging;

namespace Koma.Cbz;

/// <summary>Cómo se guardan las entradas del ZIP.</summary>
public enum CompressionMode
{
    /// <summary>Cada página como ocupe menos: Deflate al máximo si gana al menos un 0,3 % (y 1 KB); si no, sin comprimir.</summary>
    Best,
    /// <summary>Todo sin comprimir: lo más rápido de crear y de abrir (lo que se usa para las páginas de un capítulo descargado).</summary>
    Store,
}

/// <summary>Una entrada del ZIP lista para escribir: comprimida con Deflate si gana algo de verdad, o tal cual.</summary>
/// <remarks>
/// El 0,3 % + 1 KB de aquí es la regla de compresión ZIP de cada entrada (como 7-Zip), no la de optimizar imágenes: esa
/// es <see cref="Optimize.OptimizeSettings.MinSavingPercent"/>.
/// </remarks>
public static class EntryPacker
{
    /// <param name="wasDeflated">Cómo estaba en el CBZ que se vuelve a guardar: false = sin comprimir, sin probar otra vez (lo más lento).</param>
    public static (ZipEntryData Entry, bool Deflated) Pack(string name, byte[] bytes, CompressionMode compression, DateTime modified, bool? wasDeflated = null)
    {
        var crc = Crc32.Compute(bytes);
        if (compression == CompressionMode.Best && wasDeflated != false)
        {
            // Como 7-Zip: se prueba en todas; se queda comprimida si gana algo de verdad (≥ 0,3 % y 1 KB, o cualquier
            // cosa en archivos chicos de texto como ComicInfo.xml).
            var packed = Deflate(bytes);
            var gain = bytes.Length - packed.Length;
            if (gain > 0 && (bytes.Length < 64 * 1024 && !ImageFormat.IsImageName(name) || (packed.Length <= bytes.Length * 0.997 && gain >= 1024)))
            {
                return (new ZipEntryData(name, packed, true, crc, bytes.LongLength, modified), true);
            }
        }
        return (new ZipEntryData(name, bytes, false, crc, bytes.LongLength, modified), false);
    }

    /// <summary>Sin comprimir (las páginas de un capítulo descargado).</summary>
    public static ZipEntryData Stored(string name, byte[] bytes, DateTime modified) =>
        new(name, bytes, false, Crc32.Compute(bytes), bytes.LongLength, modified);

    /// <summary>Deflate al máximo de zlib (nivel 9), sin cabecera: lo que va dentro de un ZIP.</summary>
    public static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream(data.Length);
        using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            d.Write(data);
        }
        return ms.ToArray();
    }
}
