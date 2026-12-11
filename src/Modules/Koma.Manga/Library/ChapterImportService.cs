using Microsoft.EntityFrameworkCore;
using Koma.Core.IO;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Cbz;
using Koma.Manga.Domain;
using Koma.Manga.Downloads;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Library;

/// <summary>Un capítulo agregado a mano: su fila del índice y dónde quedó.</summary>
public sealed record ChapterImportResult(int LocalChapterId, string RelativePath, int Pages);

/// <summary>
/// «Agregar desde el equipo» un capítulo que falta (o uno que la fuente no tiene): se <b>copia</b> el cómic (CBZ, CBR, 7z,
/// PDF…) o la carpeta de imágenes a la carpeta de la serie, con el nombre de capítulo de Configuración › Descargas
/// («Capitulo 012»), y se indexa al momento. Las imágenes de una carpeta se copian numeradas (001.jpg, 002.png…) en orden
/// natural, que es como el índice reconoce las páginas. El original no se toca.
/// </summary>
public sealed class ChapterImportService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, LibraryIndexer indexer,
    LibraryWatcher? watcher = null)
{
    public async Task<ChapterImportResult> ImportAsync(int seriesId, string number, string source, CancellationToken ct = default)
    {
        if (!ChapterNumber.TryParse(number, out var parsed)) throw new ArgumentException("Escribe el número del capítulo (admite decimales, p. ej. 12 o 12.5).");
        var isFolder = Directory.Exists(source);
        if (!isFolder && !File.Exists(source)) throw new ArgumentException("Ese archivo ya no está.");
        if (!isFolder && !Koma.Formats.PageSource.Extensions.Contains(Path.GetExtension(source)))
            throw new ArgumentException($"«{Path.GetFileName(source)}» no es un cómic (CBZ, CBR, CB7, ZIP, RAR, 7z, TAR o PDF) ni una carpeta de imágenes.");
        var images = isFolder ? Images(source) : [];
        if (isFolder && images.Count == 0) throw new ArgumentException($"La carpeta «{Path.GetFileName(source)}» no tiene imágenes.");

        Series series;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct) ?? throw new ArgumentException("La serie ya no está en la biblioteca.");
            if (series.UnifiedIntoId is { } baseId)
                series = await db.Series.FirstAsync(s => s.Id == baseId, ct); // lo que se agrega a una fuente fusionada va a la base
            var taken = await db.LocalChapters.AnyAsync(c => c.SeriesId == series.Id && c.ChapterNumber == parsed.Text, ct);
            if (taken) throw new ArgumentException($"El capítulo {parsed.Text} ya está en disco.");
            if (string.IsNullOrEmpty(series.FolderName))
            {
                // Una serie que nunca bajó nada: su carpeta, la misma que usarán las descargas.
                series.FolderName = PathSanitizer.Segment(series.Title, 120);
                await db.SaveChangesAsync(ct);
            }
        }

        var root = series.Root;
        var physical = settings.Library.SeriesRoot(root, series.FolderName);
        var dir = Path.Combine(physical, series.FolderName!.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        var s = settings.Current;
        var info = new Koma.Manga.Sources.ChapterInfo("", "") { MangaTitle = series.Title, ChapterNumber = parsed.Text };
        var stem = new ChapterPathBuilder(physical, s.FolderPattern, mangaFolder: true, chapterFolder: true, s.ChapterPadding, null).ChapterName(info.Identity());
        var ext = isFolder ? "" : Path.GetExtension(source).ToLowerInvariant();
        var target = Path.Combine(dir, stem + ext);
        for (var i = 2; File.Exists(target) || Directory.Exists(target); i++) target = Path.Combine(dir, $"{stem} ({i}){ext}");

        using (watcher?.Pause())
        {
            if (isFolder) await CopyImagesAsync(images, target, ct);
            else await CopyFileAsync(source, target, ct);
            var row = await indexer.IndexChapterAsync(root, physical, target, ct)
                      ?? throw new InvalidOperationException("Se copió, pero no se pudo leer como capítulo. Revisa que el archivo no esté dañado.");
            await using var db = await contextFactory.CreateDbContextAsync(ct);
            // El número es el elegido (el del nombre podría leerse distinto) y la serie, esta.
            await db.LocalChapters.Where(c => c.Id == row.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.ChapterNumber, parsed.Text).SetProperty(c => c.SeriesId, series.Id), ct);
            return new ChapterImportResult(row.Id, row.RelativePath, row.PageCount);
        }
    }

    /// <summary>Las imágenes de una carpeta, en orden natural (sin la portada de la serie ni las subcarpetas).</summary>
    private static List<string> Images(string folder) =>
        [.. Directory.EnumerateFiles(folder).Where(f => Koma.Library.ScanRules.IsPage(Path.GetFileName(f)))
            .OrderBy(f => Path.GetFileName(f), NaturalComparer.Instance)];

    private static async Task CopyImagesAsync(IReadOnlyList<string> images, string target, CancellationToken ct)
    {
        var work = target + ".part";
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        try
        {
            var digits = Math.Max(3, images.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length);
            for (var i = 0; i < images.Count; i++)
                await CopyFileAsync(images[i], Path.Combine(work, (i + 1).ToString(new string('0', digits), System.Globalization.CultureInfo.InvariantCulture)
                                                              + Path.GetExtension(images[i]).ToLowerInvariant()), ct);
            Directory.Move(work, target);
        }
        catch
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Copia a «.part» y renombra al final: si se corta, no queda un capítulo a medias con su nombre.</summary>
    private static async Task CopyFileAsync(string from, string to, CancellationToken ct)
    {
        var part = to + ".part";
        try
        {
            await using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await input.CopyToAsync(output, ct);
            File.Move(part, to);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }
}
