using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Koma.Net;
using Koma.Manga.Services;
using Koma.Manga.Sources;
using SkiaSharp;

namespace Koma.Manga.Services;

/// <summary>
/// Portadas remotas en caché: se descargan una vez con el acceso a la red de la fuente (solo de sus servidores de
/// imágenes), se comprueba que son imágenes de verdad, se reducen y se guardan como JPEG en Cache\covers.
/// </summary>
public sealed class CoverService(MangaPaths paths, SourceNetwork network, SourceRegistry sources, ILogger<CoverService> logger)
{
    private const int MaxWidth = 360, MaxHeight = 540;

    public string CoversDirectory => Path.Combine(paths.CacheDirectory, "covers");

    /// <summary>Ruta local de la portada (descargándola si hace falta), o null si no se pudo.</summary>
    public async Task<string?> GetAsync(string sourceId, string? url, string? referer = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var file = CachedFile(url);
        if (File.Exists(file)) return file;
        var source = sources.Find(sourceId);
        if (source is null || !source.IsAllowedImageUrl(url))
        {
            logger.LogInformation("Portada descartada (servidor no permitido): {Url}", url);
            return null;
        }
        try
        {
            var headers = referer is null ? null : new Dictionary<string, string> { ["Referer"] = referer };
            var r = await network.For(sourceId).GetAsync(url, headers, "image/avif,image/webp,image/*,*/*;q=0.8", NetPriority.Interactive, ct);
            if (!r.Ok || r.Body.Length < 100) return null;
            var jpeg = Thumbnail(r.Body);
            if (jpeg is null) return null;
            Directory.CreateDirectory(CoversDirectory);
            // Temporal propio: dos pedidos a la vez de la misma portada (Explorar pide varias en paralelo) no chocan.
            var tmp = $"{file}.{Guid.NewGuid():N}.part";
            try
            {
                await File.WriteAllBytesAsync(tmp, jpeg, ct);
                File.Move(tmp, file, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Otro pedido pudo dejarla mientras tanto.
            if (File.Exists(file)) return file;
            logger.LogWarning(e, "No se pudo guardar la portada {Url}", url);
            return null;
        }
    }

    /// <summary>Decodifica (WebP, AVIF, JPEG, PNG, GIF), reduce y codifica en JPEG. null si no es una imagen.</summary>
    public static byte[]? Thumbnail(byte[] data) => Thumbnail(data, MaxWidth, MaxHeight);

    /// <summary>Como <see cref="Thumbnail(byte[])"/> con otro tamaño máximo (portadas personalizadas: más grandes).</summary>
    public static byte[]? Thumbnail(byte[] data, int maxWidth, int maxHeight)
    {
        // SKBitmap.Decode lanza si no reconoce el formato: primero se comprueba que hay un códec.
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec is null) return null;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null || bitmap.Width < 8 || bitmap.Height < 8) return null;
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / bitmap.Width, (double)maxHeight / bitmap.Height));
        using var resized = scale < 1
            ? bitmap.Resize(new SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)), new SKSamplingOptions(SKCubicResampler.Mitchell))
            : bitmap.Copy();
        if (resized is null) return null;
        using var image = SKImage.FromBitmap(resized);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 86);
        return encoded?.ToArray();
    }

    /// <summary>
    /// Portada de una carpeta de serie sin portada propia (las de la biblioteca): la primera página de su primer capítulo
    /// (CBZ o carpeta con imágenes, en orden natural), reducida y guardada en la caché. No escribe nada en la carpeta. Se
    /// rehace si la carpeta cambia. null si no tiene nada que sirva.
    /// </summary>
    public string? FolderCover(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var file = Path.Combine(CoversDirectory, "carpeta-" + Hash($"{Path.GetFullPath(folder).ToUpperInvariant()}|{Directory.GetLastWriteTimeUtc(folder).Ticks}") + ".jpg");
            if (File.Exists(file)) return file;
            if (FirstPage(folder, depth: 0) is not { } jpeg) return null;
            Directory.CreateDirectory(CoversDirectory);
            var tmp = $"{file}.{Guid.NewGuid():N}.part";
            File.WriteAllBytes(tmp, jpeg);
            File.Move(tmp, file, overwrite: true);
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            logger.LogDebug(e, "Sin portada para la carpeta {Folder}", folder);
            return null;
        }
    }

    private static byte[]? FirstPage(string folder, int depth)
    {
        var comparer = new Koma.Core.Text.NaturalComparer();
        var files = new DirectoryInfo(folder).EnumerateFiles().OrderBy(f => f.Name, comparer).ToList();
        if (files.FirstOrDefault(f => Koma.Core.Imaging.ImageFormat.IsImageName(f.Name)) is { } image)
            return Thumbnail(File.ReadAllBytes(image.FullName));
        if (files.FirstOrDefault(f => f.Extension.Equals(".cbz", StringComparison.OrdinalIgnoreCase)) is { } cbz)
            return Koma.Cbz.CbzArchive.Thumbnail(cbz.FullName, MaxWidth, MaxHeight);
        if (files.FirstOrDefault(f => Koma.Manga.Library.ComicFile.IsOther(f.FullName) && !f.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) is { } other)
            return ArchiveCover(other.FullName, comparer);
        if (depth >= 3) return null;
        foreach (var sub in new DirectoryInfo(folder).EnumerateDirectories().OrderBy(d => d.Name, comparer))
        {
            if (FirstPage(sub.FullName, depth + 1) is { } found) return found;
        }
        return null;
    }

    /// <summary>La primera imagen (en orden natural) de un RAR, 7z, TAR o ZIP, reducida. null si no tiene o no se puede leer.</summary>
    private static byte[]? ArchiveCover(string file, Koma.Core.Text.NaturalComparer comparer)
    {
        try
        {
            using var archive = SharpCompress.Archives.ArchiveFactory.OpenArchive(file);
            var first = archive.Entries.Where(e => !e.IsDirectory && e.Key is { } k && Koma.Library.ScanRules.IsPage(Path.GetFileName(k)))
                .OrderBy(e => e.Key, comparer).FirstOrDefault();
            if (first is null) return null;
            using var stream = first.OpenEntryStream();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return Thumbnail(ms.ToArray());
        }
        catch (Exception e) when (e is SharpCompress.Common.ArchiveException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Archivo de la caché donde queda la portada de esa URL (exista o no todavía).</summary>
    public string CachedFile(string url) => Path.Combine(CoversDirectory, FileName(url));

    /// <summary>Nombre del archivo de la caché de una portada (también lo usa la de AniList de las series sin portada propia).</summary>
    public static string FileName(string url) => Hash(url) + ".jpg";

    private static string Hash(string url) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..20].ToLowerInvariant();
}
