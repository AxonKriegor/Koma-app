using System.Security.Cryptography;
using System.Text;
using Koma.Contracts.Manga;
using Koma.Core;
using Koma.Core.IO;
using Koma.Core.Naming;
using Koma.Server.Library;
using Microsoft.Extensions.Logging;

namespace Koma.Server.Epub;

/// <summary>Un tomo de la serie: un bloque de capítulos en disco en orden de lectura.</summary>
/// <param name="LocalChapterIds">Los capítulos del tomo (en orden).</param>
public sealed record EpubVolume(int Number, string Range, IReadOnlyList<int> LocalChapterIds)
{
    public string Label => $"Tomo {Number}";
}

public sealed record EpubSeriesInfo(int SeriesId, string Title, IReadOnlyList<EpubVolume> Volumes, IReadOnlyList<ShareChapter> Chapters, bool RightToLeft, int PerVolume);

public sealed record EpubProgress(int Done, int Total, string Text);

/// <param name="Skipped">Páginas que faltaban o no se pudieron convertir (p. ej. AVIF).</param>
public sealed record EpubResult(string Path, int Pages, long Bytes, int Chapters, int Skipped);

/// <summary>
/// Exportar a Kindle o Kobo: capítulos o tomos de una serie a EPUB 3 de imágenes para tinta electrónica, en la carpeta de
/// exportaciones (subcarpeta «EPUB»). Es un servicio propio con su progreso (no una cola del motor de Manga): no compite con
/// las descargas y no toca la biblioteca (lee los capítulos del disco y escribe solo el EPUB, con «.part» y renombrado).
/// </summary>
public sealed class EpubExportService(IShareLibrary library, ShareContent content, ShareExportFolder exports, IClock clock, ILogger<EpubExportService> logger)
{
    /// <summary>
    /// Tomos y capítulos de la serie. Los tomos son bloques de <paramref name="perVolume"/> capítulos en disco, en orden de
    /// lectura.
    /// </summary>
    public async Task<EpubSeriesInfo?> SeriesInfoAsync(int seriesId, int perVolume, CancellationToken ct = default)
    {
        var detail = await library.SeriesDetailAsync(seriesId, ct);
        if (detail is null) return null;
        var per = Math.Max(1, perVolume);
        var ordered = detail.Chapters;
        var volumes = new List<EpubVolume>();
        for (var i = 0; i < ordered.Count; i += per)
        {
            var block = ordered.Skip(i).Take(per).ToList();
            static string Num(ShareChapter c) => ChapterNumber.TryParse(c.Number, out var n) ? n.Text : c.Label;
            var range = block.Count == 1 || Num(block[0]) == Num(block[^1]) ? $"Capítulo {Num(block[0])}" : $"Capítulos {Num(block[0])} – {Num(block[^1])}";
            volumes.Add(new EpubVolume(i / per + 1, range, block.Select(c => c.Id).ToList()));
        }
        return new EpubSeriesInfo(seriesId, detail.Series.Title, volumes, detail.Chapters, DefaultRightToLeft(detail.ReaderDirection, detail.Series.Kind), per);
    }

    /// <summary>La dirección de la serie si la recuerda el lector; si no, manga de derecha a izquierda y manhwa/manhua al revés.</summary>
    public static bool DefaultRightToLeft(string? seriesDirection, MangaKind kind) =>
        seriesDirection is "rtl" ? true : seriesDirection is "ltr" ? false : kind is not (MangaKind.Manhwa or MangaKind.Manhua);

    /// <summary>
    /// Crea el EPUB con estos capítulos (en este orden). <paramref name="label"/> va en el título y en el nombre del archivo
    /// («Tomo 3», «Capítulos 1–5»). Las páginas quitadas no se incluyen y las que faltan se saltan.
    /// </summary>
    public async Task<EpubResult> ExportAsync(int seriesId, IReadOnlyList<int> localChapterIds, string label, int? volume, EpubOptions options,
        IProgress<EpubProgress>? progress = null, CancellationToken ct = default)
    {
        if (localChapterIds.Count == 0) throw new InvalidOperationException("No hay capítulos en el disco que exportar.");
        var detail = await library.SeriesDetailAsync(seriesId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        var series = detail.Series;
        var exportRoot = Path.GetFullPath(await exports.GetAsync(ct));
        var folder = PathSanitizer.Segment(detail.FolderName ?? series.Title, 120);
        var safeLabel = string.IsNullOrWhiteSpace(label) ? "Capítulos" : label.Trim();
        var title = $"{series.Title} - {safeLabel}";
        var output = Path.GetFullPath(Path.Combine(exportRoot, "EPUB", folder, PathSanitizer.Segment(title, 180) + ".epub"));
        if (!PathAuthorizer.IsInside(exportRoot, output)) throw new IOException("Ruta de exportación no válida.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var tmp = output + ".part";

        var pages = 0;
        var skipped = 0;
        var chapters = 0;
        try
        {
            await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var epub = new EpubWriter(file))
            {
                for (var k = 0; k < localChapterIds.Count; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    var chapter = await content.OpenAsync(localChapterIds[k], ct: ct);
                    if (chapter is null)
                    {
                        logger.LogInformation("EPUB: el capítulo {Id} ya no está en el disco; se salta", localChapterIds[k]);
                        continue;
                    }
                    progress?.Report(new EpubProgress(k, localChapterIds.Count, $"{chapter.File.Label} · {k + 1} de {localChapterIds.Count}"));
                    var present = chapter.Pages.Where(p => !p.IsMissing).ToList();
                    skipped += chapter.Pages.Count - present.Count;
                    var raw = await content.ReadPagesAsync(chapter, present, ct);
                    var processed = new (byte[] Jpeg, int Width, int Height)?[present.Count];
                    await Task.Run(() => Parallel.For(0, present.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = ct },
                        i => processed[i] = raw[i] is { Length: > 0 } bytes ? EpubImage.Process(bytes, options) : null), ct);
                    var first = true;
                    foreach (var page in processed)
                    {
                        if (page is not { } p)
                        {
                            skipped++;
                            continue;
                        }
                        if (first)
                        {
                            epub.Chapter(chapter.File.Label + (string.IsNullOrWhiteSpace(chapter.File.Title) ? "" : " · " + chapter.File.Title));
                            first = false;
                        }
                        epub.AddPage(p.Jpeg, p.Width, p.Height);
                        pages++;
                    }
                    if (!first) chapters++;
                }
                if (pages == 0) throw new InvalidOperationException("Ninguna página se pudo convertir.");
                var authors = string.Join(", ", new[] { series.Authors, detail.Artists }.Where(a => !string.IsNullOrWhiteSpace(a))
                    .SelectMany(a => a!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.CurrentCultureIgnoreCase));
                epub.Finish(new EpubBook(title, Identifier(seriesId, localChapterIds, options), series.Title, volume, authors.Length > 0 ? authors : null,
                    series.Synopsis, detail.Genres, options.RightToLeft, options.Width, options.Height), clock.UtcNow);
            }
            File.Move(tmp, output, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        progress?.Report(new EpubProgress(localChapterIds.Count, localChapterIds.Count, "Terminado"));
        logger.LogInformation("EPUB creado: {Path} ({Pages} páginas)", output, pages);
        return new EpubResult(output, pages, new FileInfo(output).Length, chapters, skipped);
    }

    /// <summary>urn:uuid estable para la misma selección: al volver a exportarla, el lector la trata como el mismo libro.</summary>
    private static string Identifier(int seriesId, IReadOnlyList<int> ids, EpubOptions o)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"koma:{seriesId}:{string.Join(',', ids)}:{o.RightToLeft}"))[..16];
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return "urn:uuid:" + new Guid(hash, bigEndian: true).ToString();
    }
}
