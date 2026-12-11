using System.Collections.Concurrent;
using System.IO.Compression;
using Koma.Cbz;
using Koma.Core.Imaging;
using Koma.Core.IO;
using Koma.Formats;
using Microsoft.Extensions.Logging;

namespace Koma.Server.Library;

/// <summary>Una página tal como la muestra el lector (desde 0); <paramref name="Entry"/> es el nombre en el CBZ o en la carpeta.</summary>
public sealed record SharePage(int Index, string? Entry, bool IsMissing);

/// <summary>Un capítulo abierto: su archivo y sus páginas en el orden del lector, sin las quitadas.</summary>
public sealed record ShareOpenChapter(ShareChapterFile File, IReadOnlyList<SharePage> Pages, bool IsArchive, string? ComicInfoXml, ChapterManifest? Manifest);

/// <summary>Opciones de <see cref="ShareContent"/>.</summary>
/// <param name="CoverRoots">Carpetas, además de la biblioteca, de donde se pueden servir portadas (la caché y las portadas propias, en la carpeta de datos).</param>
public sealed record ShareContentOptions(IReadOnlyList<string> CoverRoots);

/// <summary>
/// Lo que Compartir lee del disco, siempre por id y dentro de las carpetas de la biblioteca: páginas (las mismas que el
/// lector de escritorio: sin las quitadas del chapter.json y con aviso en las que faltan), CBZ limpios y portadas. Cada
/// página se lee por streaming con <see cref="CbzReader"/> (solo se descomprime esa entrada) y con turno de disco
/// (<see cref="DiskGate"/>): un móvil hojeando no hace saltar el cabezal mientras el módulo Manga descarga.
/// </summary>
public sealed class ShareContent(IShareLibrary library, ShareContentOptions options, ILogger<ShareContent> logger)
{
    private readonly ConcurrentDictionary<int, (DateTime At, long Stamp, ShareOpenChapter Chapter)> _open = new();
    private readonly ConcurrentDictionary<string, (string Key, byte[] Jpeg)> _thumbs = new();

    // ===================================================================== capítulos

    /// <summary>
    /// El capítulo tal como lo abre el lector, o null si no existe, no está en el disco, no es un CBZ ni una carpeta o su
    /// ruta queda fuera de la biblioteca. Se reutiliza un minuto (las páginas se piden de una en una); con
    /// <paramref name="fresh"/> se vuelve a pedir la posición guardada.
    /// </summary>
    public async Task<ShareOpenChapter?> OpenAsync(int localChapterId, bool fresh = false, CancellationToken ct = default)
    {
        if (!fresh && _open.TryGetValue(localChapterId, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(1)
            && LoadedChapter.StampOf(hit.Chapter.File.Path) == hit.Stamp)
            return hit.Chapter;
        var file = await library.ChapterAsync(localChapterId, ct);
        if (file is null) return null;
        var roots = await library.RootsAsync(ct);
        if (!IsInside(roots.Library, file.Path)) return null;
        var isArchive = file.Path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
        if (isArchive ? !File.Exists(file.Path) : !Directory.Exists(file.Path)) return null;
        var stamp = LoadedChapter.StampOf(file.Path);
        if (_open.TryGetValue(localChapterId, out var same) && same.Stamp == stamp && same.Chapter.File.Path == file.Path)
        {
            var refreshed = same.Chapter with { File = file };
            _open[localChapterId] = (DateTime.UtcNow, stamp, refreshed);
            return refreshed;
        }
        try
        {
            ShareOpenChapter chapter;
            using (await DiskGate.EnterAsync(file.Path, ct))
                chapter = await Task.Run(() => Layout(file, isArchive), ct);
            if (_open.Count > 200) _open.Clear();
            _open[localChapterId] = (DateTime.UtcNow, stamp, chapter);
            return chapter;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Compartir: no se pudo abrir el capítulo {Id}", localChapterId);
            return null;
        }
    }

    /// <summary>
    /// Páginas en el orden del lector: con chapter.json y nombres planos («007.webp»), todas las del índice salvo las quitadas,
    /// y las que faltan como aviso; si no, las imágenes en orden natural.
    /// </summary>
    internal static ShareOpenChapter Layout(ShareChapterFile file, bool isArchive)
    {
        List<string> names;
        ChapterManifest? manifest;
        string? comicInfo;
        if (isArchive)
        {
            using var reader = CbzReader.Open(file.Path);
            names = reader.Pages.Select(p => p.Name).ToList();
            manifest = reader.ReadManifest();
            comicInfo = reader.ComicInfoXml();
        }
        else
        {
            names = PageOrder.Sort(Directory.EnumerateFiles(file.Path).Select(Path.GetFileName).OfType<string>().Where(ImageFormat.IsImageName)).ToList();
            var manifestFile = Path.Combine(file.Path, ChapterManifest.FileName);
            manifest = File.Exists(manifestFile) ? ChapterManifest.Load(manifestFile) : null;
            var infoFile = Path.Combine(file.Path, ComicInfo.FileName);
            comicInfo = File.Exists(infoFile) ? File.ReadAllText(infoFile) : null;
        }
        var excluded = manifest?.ExcludedPages().ToHashSet() ?? [];
        var indexed = names.Select(n => (Name: n, Index: ChapterArchive.PageIndex(n))).ToList();
        var pages = new List<SharePage>();
        if (manifest is not null && indexed.Count > 0 && indexed.All(x => x.Index is not null))
        {
            var present = indexed.GroupBy(x => x.Index!.Value).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).First().Name);
            var count = Math.Max(manifest.PageCount, present.Keys.Max());
            for (var i = 1; i <= count; i++)
            {
                if (excluded.Contains(i)) continue;
                pages.Add(present.TryGetValue(i, out var name) ? new SharePage(pages.Count, name, false) : new SharePage(pages.Count, null, true));
            }
        }
        else
        {
            foreach (var (name, index) in indexed)
                if (index is not { } i || !excluded.Contains(i)) pages.Add(new SharePage(pages.Count, name, false));
        }
        return new ShareOpenChapter(file, pages, isArchive, comicInfo, manifest);
    }

    /// <summary>Los bytes de una página (null si falta o no se pudo leer), con turno de disco.</summary>
    public async Task<byte[]?> ReadPageAsync(ShareOpenChapter chapter, SharePage page, CancellationToken ct = default)
    {
        if (page.IsMissing || page.Entry is null) return null;
        try
        {
            using (await DiskGate.EnterAsync(chapter.File.Path, ct))
                return await Task.Run(() => ReadEntry(chapter, page.Entry), ct);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Compartir: no se pudo leer la página {Page} del capítulo {Id}", page.Entry, chapter.File.Id);
            return null;
        }
    }

    /// <summary>Varias páginas con un solo turno de disco y un solo lector del CBZ (en orden: lectura secuencial).</summary>
    public async Task<byte[]?[]> ReadPagesAsync(ShareOpenChapter chapter, IReadOnlyList<SharePage> pages, CancellationToken ct = default)
    {
        var result = new byte[]?[pages.Count];
        try
        {
            using (await DiskGate.EnterAsync(chapter.File.Path, ct))
            {
                await Task.Run(() =>
                {
                    using var reader = chapter.IsArchive ? CbzReader.Open(chapter.File.Path) : null;
                    for (var i = 0; i < pages.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (pages[i] is { IsMissing: false, Entry: { } entry }) result[i] = ReadEntry(chapter, entry, reader);
                    }
                }, ct);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Compartir: no se pudieron leer las páginas del capítulo {Id}", chapter.File.Id);
        }
        return result;
    }

    private static byte[]? ReadEntry(ShareOpenChapter chapter, string entry, CbzReader? open = null)
    {
        if (chapter.IsArchive)
        {
            var reader = open ?? CbzReader.Open(chapter.File.Path);
            try { return reader.Find(entry) is { } e ? reader.ReadEntry(e) : null; }
            finally { if (open is null) reader.Dispose(); }
        }
        var file = Path.Combine(chapter.File.Path, entry);
        return PathAuthorizer.IsInside(chapter.File.Path, file) && File.Exists(file) ? DiskGate.ReadAll(file) : null;
    }

    /// <summary>
    /// Una página (desde 0, en el orden del lector). Con <paramref name="compatible"/> (apps OPDS) los formatos que no son
    /// JPEG, PNG o GIF se convierten a JPEG; con <paramref name="maxWidth"/> se reduce si es más ancha. Las páginas que
    /// faltan se sirven como una imagen de aviso.
    /// </summary>
    public async Task<ShareImage?> PageAsync(int localChapterId, int index, int? maxWidth = null, bool compatible = false, CancellationToken ct = default)
    {
        var chapter = await OpenAsync(localChapterId, ct: ct);
        if (chapter is null || index < 0 || index >= chapter.Pages.Count) return null;
        var page = chapter.Pages[index];
        if (page.IsMissing) return new ShareImage(ShareImages.Placeholder(), "image/jpeg");
        var bytes = await ReadPageAsync(chapter, page, ct);
        if (bytes is null) return null;
        var format = ImageFormat.Detect(bytes);
        var tooWide = maxWidth is > 0 && ShareImages.Width(bytes) is { } w && w > maxWidth.Value;
        if (tooWide || (compatible && format is not ("jpg" or "png" or "gif")))
        {
            if (await Task.Run(() => ShareImages.Jpeg(bytes, tooWide ? maxWidth : null), ct) is { } jpeg) return new ShareImage(jpeg, "image/jpeg");
        }
        return new ShareImage(bytes, format is null ? "application/octet-stream" : ImageFormat.ContentType("x." + format));
    }

    /// <summary>Ancho y alto de cada página leyendo solo su cabecera (null en las que faltan), para reservar su sitio.</summary>
    public async Task<IReadOnlyList<int[]?>> PageSizesAsync(ShareOpenChapter chapter, CancellationToken ct = default)
    {
        var result = new int[]?[chapter.Pages.Count];
        try
        {
            using (await DiskGate.EnterAsync(chapter.File.Path, ct))
            {
                await Task.Run(() =>
                {
                    using var reader = chapter.IsArchive ? CbzReader.Open(chapter.File.Path) : null;
                    foreach (var p in chapter.Pages)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (p.Entry is null) continue;
                        using var s = reader is not null
                            ? reader.Find(p.Entry) is { } e ? reader.OpenEntry(e) : null
                            : File.OpenRead(Path.Combine(chapter.File.Path, p.Entry));
                        if (s is null) continue;
                        var buffer = new byte[ImageHeader.Prefix];
                        var n = s.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                        if (ImageHeader.TryRead(buffer.AsSpan(0, n), out _, out var w, out var h) && w > 0) result[p.Index] = [w, h];
                    }
                }, ct);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogDebug(e, "Compartir: tamaños de página del capítulo {Id}", chapter.File.Id);
        }
        return result;
    }

    /// <summary>
    /// CBZ limpio del capítulo, en memoria: solo las páginas que hay, sin las quitadas, renumeradas, con ComicInfo.xml y sin
    /// chapter.json (como «Exportar a CBZ»).
    /// </summary>
    public async Task<ShareFile?> CbzAsync(int localChapterId, CancellationToken ct = default)
    {
        var chapter = await OpenAsync(localChapterId, ct: ct);
        if (chapter is null) return null;
        var pages = chapter.Pages.Where(p => !p.IsMissing).ToList();
        if (pages.Count == 0) return null;
        var data = await ReadPagesAsync(chapter, pages, ct);
        var title = $"{chapter.File.SeriesTitle} - {chapter.File.Label}";
        var bytes = await Task.Run(() =>
        {
            var padding = PathSanitizer.PagePadding(pages.Count);
            var sizes = new List<long>();
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (var i = 0; i < pages.Count; i++)
                {
                    if (data[i] is not { } page) continue;
                    var ext = Path.GetExtension(pages[i].Entry!).TrimStart('.').ToLowerInvariant();
                    using var s = zip.CreateEntry((sizes.Count + 1).ToString().PadLeft(padding, '0') + "." + ext, CompressionLevel.NoCompression).Open();
                    s.Write(page);
                    sizes.Add(page.Length);
                }
                var xml = ComicInfo.Build(chapter.ComicInfoXml, title, sizes, fill: chapter.Manifest is { } m ? ComicInfo.Metadata(m) : null);
                using var w = new StreamWriter(zip.CreateEntry(ComicInfo.FileName, CompressionLevel.Optimal).Open(), new System.Text.UTF8Encoding(false));
                w.Write(xml);
            }
            return ms.ToArray();
        }, ct);
        return new ShareFile(bytes, PathSanitizer.Segment(title, 180) + ".cbz", "application/vnd.comicbook+zip");
    }

    // ===================================================================== portadas

    /// <summary>
    /// Portada de la serie en JPEG reducido: la que da la biblioteca (elegida, de la carpeta o de la caché) si está en un
    /// sitio permitido o, si no hay ninguna, la primera página del primer capítulo. Nunca se descarga nada desde aquí.
    /// </summary>
    public async Task<ShareImage?> CoverAsync(int seriesId, CancellationToken ct = default)
    {
        var file = await library.CoverFileAsync(seriesId, ct);
        if (file is not null)
        {
            var roots = await library.RootsAsync(ct);
            if (File.Exists(file) && ImageFormat.IsImageName(file) && (IsInside(roots.Library, file) || IsInside(options.CoverRoots, file)))
            {
                var key = file + "|" + File.GetLastWriteTimeUtc(file).Ticks;
                return await ThumbnailAsync("s" + seriesId, key, async () => await File.ReadAllBytesAsync(file, ct), 480, 720);
            }
        }
        var detail = await library.SeriesDetailAsync(seriesId, ct);
        return detail?.Chapters.FirstOrDefault() is { } first ? await ChapterThumbAsync(first.Id, ct) : null;
    }

    /// <summary>Miniatura de un capítulo: su primera página.</summary>
    public async Task<ShareImage?> ChapterThumbAsync(int localChapterId, CancellationToken ct = default)
    {
        var chapter = await OpenAsync(localChapterId, ct: ct);
        if (chapter?.Pages.FirstOrDefault(p => !p.IsMissing) is not { } first) return null;
        return await ThumbnailAsync("c" + localChapterId, chapter.File.Path + "|" + LoadedChapter.StampOf(chapter.File.Path) + "|" + first.Entry,
            () => ReadPageAsync(chapter, first, ct), 360, 540);
    }

    private async Task<ShareImage?> ThumbnailAsync(string id, string key, Func<Task<byte[]?>> load, int width, int height)
    {
        if (_thumbs.TryGetValue(id, out var hit) && hit.Key == key) return new ShareImage(hit.Jpeg, "image/jpeg");
        var bytes = await load();
        if (bytes is null) return null;
        var jpeg = await Task.Run(() => ShareImages.Thumbnail(bytes, width, height));
        if (jpeg is null) return null;
        if (_thumbs.Count > 600) _thumbs.Clear();
        _thumbs[id] = (key, jpeg);
        return new ShareImage(jpeg, "image/jpeg");
    }

    private static bool IsInside(IReadOnlyList<string> roots, string path) => roots.Any(r => PathAuthorizer.IsInside(r, path));
}
