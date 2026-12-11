using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Reading;

/// <summary>Otro capítulo de la misma serie (para anterior, siguiente y la lista del lector).</summary>
public sealed record ReaderLink(int LocalChapterId, string Label)
{
    // La lista desplegable del lector muestra el elemento elegido con ToString().
    public override string ToString() => Label;
}

/// <summary>
/// Un capítulo de la biblioteca listo para abrir en el lector (que corre en su propio proceso y lee el archivo él mismo).
/// </summary>
/// <param name="Path">Ruta completa del CBZ o de la carpeta del capítulo.</param>
/// <param name="NextPath">Ruta en el disco del capítulo siguiente (para precargarlo), o null.</param>
public sealed record ReaderChapter(
    int LocalChapterId, int? SeriesId, string Manga, MangaType Type, string? Number, string? Title, string? Scan, string Path, int PageCount,
    ReaderLink? Prev, ReaderLink? Next, IReadOnlyList<ReaderLink> Chapters, ReadingPosition? Saved, string? SeriesMode, string? SeriesDirection,
    string? NextPath = null)
{
    public string Label => ReaderService.LabelOf(Number, System.IO.Path.GetFileNameWithoutExtension(Path));
}

/// <summary>
/// Lado del módulo del lector (sin la parte de imágenes): resuelve un capítulo
/// del índice a su archivo con sus vecinos y la posición guardada, guarda la posición de cada capítulo y el modo y sentido
/// por serie («Recordar»), marca leídos y da el historial de lectura con sus estadísticas. Decodificar y precargar
/// páginas es cosa del proceso del lector (Koma.Reader).
/// </summary>
public sealed class ReaderService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, IClock clock)
{
    public async Task<ReaderChapter> OpenAsync(int localChapterId, CancellationToken ct = default)
    {
        LocalChapter row;
        List<(int Id, string Path, string? Number, LocalChapterState State)> siblings;
        ReadingPosition? saved;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            row = await db.LocalChapters.AsNoTracking().Include(c => c.Series).Include(c => c.ChapterVersion).ThenInclude(v => v!.Chapter)
                .FirstOrDefaultAsync(c => c.Id == localChapterId, ct) ?? throw new ArgumentException("El capítulo ya no está en la biblioteca.");
            // Los demás capítulos de la serie (en las dos carpetas) o, sin serie, los de la misma carpeta.
            var folder = row.RelativePath.Split('/')[0] + "/";
            var query = row.SeriesId is { } sid
                ? db.LocalChapters.Where(c => c.SeriesId == sid)
                : db.LocalChapters.Where(c => c.SeriesId == null && c.Root == row.Root && c.RelativePath.StartsWith(folder));
            siblings = (await query.Select(c => new { c.Id, c.RelativePath, c.ChapterNumber, c.State, c.Root }).ToListAsync(ct))
                .Select(c => (c.Id, c.Root + "|" + c.RelativePath, c.ChapterNumber, c.State)).ToList();
            saved = await db.ReadingPositions.AsNoTracking().FirstOrDefaultAsync(p => p.LocalChapterId == localChapterId, ct);
        }

        var path = PathOf(row);
        if (!File.Exists(path) && !Directory.Exists(path)) throw new ArgumentException("El capítulo ya no está en el disco (se movió, se borró o su disco está desconectado).");
        var meta = File.Exists(path) ? ChapterArchive.ReadManifest(path) : ChapterManifest.Load(System.IO.Path.Combine(path, ChapterManifest.FileName));

        var ordered = Order(siblings, localChapterId);
        var index = ordered.FindIndex(c => c.Id == localChapterId);
        var links = ordered.Select(c => new ReaderLink(c.Id, LabelOf(c.Number, System.IO.Path.GetFileNameWithoutExtension(c.Path)))).ToList();
        var prev = index > 0 ? links[index - 1] : null;
        var next = index >= 0 && index < links.Count - 1 ? links[index + 1] : null;
        var nextPath = next is not null ? FindOnDisk(ordered[index + 1].Path) : null;

        return new ReaderChapter(
            localChapterId, row.SeriesId, row.Series?.Title ?? meta?.Text("manga") ?? row.RelativePath.Split('/')[0], row.Series?.Type ?? MangaType.Unknown,
            row.ChapterNumber ?? row.ChapterVersion?.Chapter?.Number ?? meta?.Text("chapter"),
            meta?.Text("title") ?? row.ChapterVersion?.Chapter?.Title, meta?.Text("scan") ?? row.ChapterVersion?.GroupName, path, row.PageCount,
            prev, next, links, saved, row.Series?.ReaderMode, row.Series?.ReaderDirection, nextPath);
    }
    /// <summary>
    /// Orden de lectura: por número de capítulo (los que no tienen, por nombre). Si un número tiene varios archivos
    /// (dos scans), se queda el abierto o, si no, el completo.
    /// </summary>
    private static List<(int Id, string Path, string? Number, LocalChapterState State)> Order(
        List<(int Id, string Path, string? Number, LocalChapterState State)> chapters, int current) =>
        chapters
            .GroupBy(c => c.Number is { } n && ChapterNumber.TryParse(n, out var cn) ? cn.Text : "\u0001" + c.Path)
            .Select(g => g.OrderByDescending(c => c.Id == current).ThenByDescending(c => c.State == LocalChapterState.Complete).ThenBy(c => c.Path).First())
            .OrderBy(c => ChapterNumber.TryParse(c.Number, out var n) ? n.SortKey : double.MaxValue)
            .ThenBy(c => c.Path, NaturalComparer.Instance)
            .ToList();

    /// <summary>Ruta en el disco de otro capítulo de la serie («raíz|ruta relativa»), o null si no está.</summary>
    private string? FindOnDisk(string key)
    {
        var parts = key.Split('|', 2);
        var root = Enum.Parse<LibraryRoot>(parts[0]);
        var p = settings.Library.FullPath(root, parts[1]);
        return File.Exists(p) || Directory.Exists(p) ? p : null;
    }

    /// <summary>
    /// Historial de lectura: los últimos <paramref name="take"/> capítulos abiertos en el lector (el más reciente primero)
    /// y las estadísticas de las últimas <paramref name="weeks"/> semanas.
    /// </summary>
    public async Task<ReadingOverview> ReadingOverviewAsync(int take = 60, int weeks = 12, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.ReadingPositions.AsNoTracking().Where(p => p.ViewedAt != null)
            .Select(p => new
            {
                p.LocalChapterId,
                p.LocalChapter!.SeriesId,
                Series = p.LocalChapter.Series != null ? p.LocalChapter.Series.Title : null,
                p.LocalChapter.RelativePath,
                Number = p.LocalChapter.ChapterNumber ?? p.LocalChapter.ChapterVersion!.Chapter!.Number,
                p.Page,
                p.Pages,
                p.Finished,
                ViewedAt = p.ViewedAt!.Value,
                p.UpdatedAt,
            })
            .ToListAsync(ct);
        var now = clock.UtcNow;
        var since = now.AddDays(-ReadingStats.RecentDays - 1);
        var recentSeries = rows.Where(r => r.SeriesId is not null && r.ViewedAt >= since).Select(r => r.SeriesId!.Value).Distinct().ToList();
        // Series leídas hace poco con algún capítulo en el disco sin terminar.
        var withUnread = (await db.LocalChapters.AsNoTracking()
                .Where(c => c.SeriesId != null && recentSeries.Contains(c.SeriesId.Value))
                .Where(c => !db.ReadingPositions.Any(p => p.LocalChapterId == c.Id && p.Finished))
                .Select(c => c.SeriesId!.Value).Distinct().ToListAsync(ct))
            .ToHashSet();
        var summary = ReadingStats.Compute(rows.Select(r => new ReadingEvent(r.SeriesId, r.Finished, r.ViewedAt, r.UpdatedAt)), now, weeks, withUnread);
        var recent = rows.OrderByDescending(r => r.ViewedAt).Take(take)
            .Select(r => new ReadingEntry(r.LocalChapterId, r.SeriesId, r.Series ?? r.RelativePath.Split('/')[0],
                LabelOf(r.Number, System.IO.Path.GetFileNameWithoutExtension(r.RelativePath)), r.Page, r.Pages, r.Finished, r.ViewedAt, r.UpdatedAt))
            .ToList();
        return new ReadingOverview(recent, summary);
    }

    /// <summary>
    /// Guarda la posición (página desde 1) y la fecha de lectura: el capítulo pasa a ser el último leído de su serie.
    /// «Terminado» se conserva aunque se vuelva a leer desde el principio.
    /// </summary>
    public async Task SavePositionAsync(int localChapterId, int page, int pages, bool finished, CancellationToken ct = default)
    {
        if (pages < 1) return;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var row = await db.ReadingPositions.FirstOrDefaultAsync(p => p.LocalChapterId == localChapterId, ct);
        if (row is null)
        {
            if (!await db.LocalChapters.AnyAsync(c => c.Id == localChapterId, ct)) return;
            row = new ReadingPosition { LocalChapterId = localChapterId };
            db.ReadingPositions.Add(row);
        }
        row.Pages = pages;
        row.Page = Math.Clamp(page, 1, pages);
        row.Finished = row.Finished || finished || page >= pages;
        row.UpdatedAt = clock.UtcNow;
        row.ViewedAt = row.UpdatedAt;
        await db.SaveChangesAsync(ct);
        if (PositionSaved is { } saved)
            saved(await db.LocalChapters.Where(c => c.Id == localChapterId).Select(c => c.SeriesId).FirstOrDefaultAsync(ct));
    }

    /// <summary>Se guardó la posición de un capítulo (id de su serie, si tiene): la ficha que esté a la vista se refresca.</summary>
    public event Action<int?>? PositionSaved;

    /// <summary>Página con la que se abre: donde se dejó (aunque ya se hubiera terminado antes) o, si se llegó al final, la primera.</summary>
    public static int StartIndex(ReadingPosition? saved, int pageCount) =>
        saved is { } s && s.Page < s.Pages && s.Page >= 1 && s.Page - 1 < pageCount ? s.Page - 1 : 0;

    /// <summary>
    /// «Marcar como leídos» (al final del capítulo) o «como no leídos» (se olvida la posición) desde la serie. Devuelve los
    /// capítulos cambiados. Marcar a mano no cambia cuál es el último leído (solo cuenta abrirlo en el lector).
    /// </summary>
    public async Task<int> MarkAsync(IReadOnlyCollection<int> localChapterIds, bool read, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        if (!read) return await db.ReadingPositions.Where(p => localChapterIds.Contains(p.LocalChapterId)).ExecuteDeleteAsync(ct);
        var chapters = await db.LocalChapters.Where(c => localChapterIds.Contains(c.Id)).Select(c => new { c.Id, c.PageCount }).ToListAsync(ct);
        var existing = await db.ReadingPositions.Where(p => localChapterIds.Contains(p.LocalChapterId)).ToDictionaryAsync(p => p.LocalChapterId, ct);
        foreach (var c in chapters)
        {
            var pages = Math.Max(1, c.PageCount);
            if (!existing.TryGetValue(c.Id, out var row))
            {
                row = new ReadingPosition { LocalChapterId = c.Id };
                db.ReadingPositions.Add(row);
            }
            row.Pages = pages;
            row.Page = pages;
            row.Finished = true;
            row.UpdatedAt = clock.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return chapters.Count;
    }

    /// <summary>Modo y sentido que recuerda una serie (null en los dos: usar la configuración).</summary>
    public async Task SaveSeriesPrefsAsync(int seriesId, string? mode, string? direction, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.ReaderMode, mode).SetProperty(s => s.ReaderDirection, direction), ct);
    }

    /// <summary>
    /// Modo con el que se abre: el que recuerda la serie, el general (<paramref name="defaultMode"/>, de las preferencias
    /// del lector en core.db) o, en automático, continuo para manhwa y manhua y página a página para manga.
    /// </summary>
    public static string ResolveMode(string? defaultMode, string? seriesMode, MangaType type) =>
        seriesMode is "scroll" or "page" or "book" ? seriesMode
        : defaultMode is "scroll" or "page" or "book" ? defaultMode
        : type is MangaType.Manhwa or MangaType.Manhua ? "scroll" : "page";

    public string PathOf(LocalChapter row) => settings.Library.FullPath(row.Root, row.RelativePath);

    public static string LabelOf(string? number, string fallback) =>
        ChapterNumber.TryParse(number, out var n) ? "Capítulo " + n.Padded() : fallback;
}
