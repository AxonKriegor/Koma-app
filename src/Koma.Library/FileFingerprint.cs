using System.Security.Cryptography;
using System.Text;
using Koma.Core.IO;

namespace Koma.Library;

/// <summary>
/// Huella parcial de un archivo: SHA-256 del tamaño y de los primeros y últimos 64 KB. Basta para
/// reconocer un vídeo movido o renombrado sin leerlo entero. Solo lectura. No se puede cambiar:
/// las huellas ya guardadas en series.db siguen valiendo.
/// </summary>
public static class FileFingerprint
{
    private const int Block = 64 * 1024;
    private static readonly byte[] Separator = [0];

    public static string Compute(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, Block, FileOptions.SequentialScan);
        var length = stream.Length;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(BitConverter.GetBytes(length));

        var buffer = new byte[Block];
        var read = ReadBlock(stream, buffer);
        sha.AppendData(buffer, 0, read);
        if (length > Block)
        {
            stream.Seek(Math.Max(Block, length - Block), SeekOrigin.Begin);
            read = ReadBlock(stream, buffer);
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// <see cref="Compute"/> con turno de disco (<see cref="DiskGate"/>). Devuelve null si el archivo no se puede leer (en
    /// uso, borrado entretanto): sin huella no se reconoce como movido, pero el escaneo sigue.
    /// </summary>
    public static async Task<string?> TryComputeAsync(string path, CancellationToken ct = default)
    {
        using (await DiskGate.EnterAsync(path, ct).ConfigureAwait(false))
        {
            try { return Compute(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>
    /// Huella de una carpeta de capítulo sin abrir las páginas: SHA-256 de los nombres y tamaños, en orden. Reconoce una
    /// carpeta renombrada o movida a otra serie; con el prefijo «D:» no se confunde nunca con la de un archivo.
    /// </summary>
    public static string ComputeFolder(IEnumerable<(string Name, long Length)> pages)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, length) in pages.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(name.ToLowerInvariant()));
            sha.AppendData(Separator);
            sha.AppendData(BitConverter.GetBytes(length));
        }
        return "D:" + Convert.ToHexString(sha.GetHashAndReset());
    }

    private static int ReadBlock(Stream stream, byte[] buffer)
    {
        var total = 0;
        int n;
        while (total < buffer.Length && (n = stream.Read(buffer, total, buffer.Length - total)) > 0) total += n;
        return total;
    }
}
