using Koma.Contracts.Manga;
using Koma.Core.Naming;
using Koma.Core.Text;
using Microsoft.Extensions.Logging;
using StreamJsonRpc;

namespace Koma.Server.Library;

/// <summary>
/// <see cref="IShareLibrary"/> sobre el contrato del módulo Manga (<see cref="IMangaService"/>, por su pipe). Las listas
/// grandes se piden paginadas (R-16) y las rutas de las raíces se guardan un minuto. Lo que el contrato no tiene se
/// aproxima con lo que hay (ver cada método); los errores del módulo (un capítulo que ya no existe) se devuelven como
/// «no encontrado».
/// </summary>
public sealed class MangaShareLibrary(IMangaService manga, ILogger<MangaShareLibrary> logger) : IShareLibrary
{
    private const int PageSize = 200;
    private const int MaxSeries = 20_000;
    private readonly SemaphoreSlim _rootsGate = new(1, 1);
    private (DateTime At, ShareRoots Roots)? _roots;

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            await RootsAsync(ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(e, "Compartir: el módulo Manga no responde");
            return false;
        }
    }

    public async Task<ShareRoots> RootsAsync(CancellationToken ct = default)
    {
        if (_roots is { } hit && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(1)) return hit.Roots;
        await _rootsGate.WaitAsync(ct);
        try
        {
            if (_roots is { } again && DateTime.UtcNow - again.At < TimeSpan.FromMinutes(1)) return again.Roots;
            var p = await manga.GetPathsAsync(ct);
            var library = new[] { p.Manga, p.Ready }.Concat(p.Extra).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var roots = new ShareRoots(library, string.IsNullOrWhiteSpace(p.Exports) ? null : p.Exports);
            _roots = (DateTime.UtcNow, roots);
            return roots;
        }
        finally { _rootsGate.Release(); }
    }

    // ===================================================================== series

    public async Task<IReadOnlyList<ShareSeries>> SeriesAsync(MangaRoot? root = null, int? tagId = null, string? search = null, CancellationToken ct = default)
    {
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var roots = root is { } r ? [r] : new[] { MangaRoot.Downloads, MangaRoot.Ready };
        var result = new Dictionary<int, ShareSeries>();
        foreach (var each in roots)
        {
            foreach (var card in await CardsAsync(new MangaSeriesQuery(Root: each, Search: term, TagId: tagId), ct))
            {
                // Solo las que tienen algo en el disco (en Mis series cuentan también las que tienen capítulos nuevos sin juntar).
                if (card.Downloaded <= 0 && card.NewInDownloads <= 0) continue;
                result.TryAdd(card.Id, ToSeries(card));
            }
        }
        return result.Values.OrderBy(s => s.Title, ShareText.TitleOrder).ToList();
    }

    private static ShareSeries ToSeries(MangaSeriesCard c) =>
        new(c.Id, c.Title, null, null, c.Kind, c.Root, Math.Max(c.Downloaded, c.NewInDownloads), c.LastDownloadAt ?? c.AddedAt, c.IsAdult,
            ShareText.NumberText(c.LastRead), c.LastReadAt);

    /// <summary>Todas las tarjetas de una consulta (página a página).</summary>
    private async Task<List<MangaSeriesCard>> CardsAsync(MangaSeriesQuery query, CancellationToken ct, int max = MaxSeries)
    {
        var list = new List<MangaSeriesCard>();
        var offset = 0;
        while (list.Count < max)
        {
            var page = await manga.GetSeriesPageAsync(query with { Offset = offset, Count = Math.Min(PageSize, max - list.Count) }, ct);
            list.AddRange(page.Items);
            if (!page.HasMore || page.Items.Count == 0) break;
            offset = page.Offset + page.Items.Count;
        }
        return list;
    }

    public async Task<IReadOnlyList<ShareTag>> TagsAsync(CancellationToken ct = default) =>
        (await manga.GetTagsAsync(ct)).OrderBy(t => t.Order).ThenBy(t => t.Name, ShareText.TitleOrder)
            .Select(t => new ShareTag(t.Id, t.Name, t.Color, t.Count)).ToList();

    public async Task<ShareSeriesDetail?> SeriesDetailAsync(int seriesId, CancellationToken ct = default)
    {
        var d = await manga.GetSeriesDetailAsync(seriesId, ct);
        if (d is null) return null;
        var all = await ChaptersOfAsync(d, ct);
        // Un número repetido (dos scans en disco): uno solo, como en el lector (el leído más reciente, si no el completo).
        var chapters = all
            .GroupBy(c => ChapterNumber.TryParse(c.Chapter.Number, out var n) ? n.Text : "\u0001" + c.Chapter.Id)
            .Select(g => g.OrderByDescending(c => c.Chapter.ViewedAt ?? DateTime.MinValue).ThenByDescending(c => c.Complete).ThenBy(c => c.Chapter.Id).First().Chapter)
            .OrderBy(c => c.SortKey).ThenBy(c => c.Label, NaturalComparer.Instance).ToList();
        var updated = d.CheckedAt ?? d.AddedAt;
        var series = new ShareSeries(d.Id, d.Title, d.Authors, d.MetaSynopsis ?? d.Synopsis, d.Kind, d.Root, chapters.Count, updated, d.IsAdult);
        ShareContinue? cont = null;
        if (d.Continue is { LocalChapterId: { } cid } c)
        {
            var target = chapters.FirstOrDefault(x => x.Id == cid) ?? all.Select(x => x.Chapter).FirstOrDefault(x => x.Id == cid);
            if (target is not null)
            {
                var start = c.Kind == MangaContinueKind.Resume ? ShareText.StartIndex(c.Page ?? target.ReadPage, target.ReadPages, false, target.Pages) : 0;
                cont = new ShareContinue(target, c.Kind, start);
            }
        }
        return new ShareSeriesDetail(series, chapters, cont, d.Genres, d.Artists, d.ReaderDirection, d.FolderName);
    }

    /// <summary>Capítulos en disco de la serie con su lectura (la del catálogo de la ficha, por id del capítulo en disco).</summary>
    private async Task<List<(ShareChapter Chapter, bool Complete)>> ChaptersOfAsync(MangaSeriesDetail d, CancellationToken ct, DateTime? modified = null)
    {
        var locals = await manga.GetLocalChaptersAsync(d.Id, ct);
        var byLocal = (await CatalogAsync(d.Id, ct)).Where(c => c.LocalChapterId is not null)
            .GroupBy(c => c.LocalChapterId!.Value).ToDictionary(g => g.Key, g => g.First());
        var when = modified ?? d.CheckedAt ?? d.AddedAt;
        return locals.Select(l =>
        {
            byLocal.TryGetValue(l.Id, out var info);
            var number = l.Number ?? info?.Number;
            var chapter = new ShareChapter(l.Id, d.Id, d.Title, number, ShareText.Label(number, l.RelativePath), info?.Title, ShareText.ReaderPages(l), when,
                info?.ReadPage, info?.ReadPages, info?.ReadFinished ?? false, info?.ViewedAt, ShareText.SortKey(number));
            return (chapter, l.State == MangaLocalState.Complete);
        }).ToList();
    }

    private async Task<List<MangaChapterDto>> CatalogAsync(int seriesId, CancellationToken ct)
    {
        var list = new List<MangaChapterDto>();
        var offset = 0;
        while (list.Count < 50_000)
        {
            var page = await manga.GetChaptersAsync(seriesId, offset, PageSize, ct);
            list.AddRange(page.Items);
            if (!page.HasMore || page.Items.Count == 0) break;
            offset = page.Offset + page.Items.Count;
        }
        return list;
    }

    /// <summary>
    /// El contrato no da la fecha de cada archivo: se toman las series con descargas más recientes y, de cada una, sus
    /// capítulos de número más alto (con la fecha de la última descarga de la serie).
    /// </summary>
    public async Task<IReadOnlyList<ShareChapter>> LatestAsync(int take, CancellationToken ct = default)
    {
        var cards = new List<MangaSeriesCard>();
        foreach (var root in new[] { MangaRoot.Downloads, MangaRoot.Ready })
            cards.AddRange(await CardsAsync(new MangaSeriesQuery(Root: root, Sort: MangaSeriesSort.LastDownload, Descending: true), ct, max: 30));
        var result = new List<ShareChapter>();
        foreach (var card in cards.Where(c => c.LastDownloadAt is not null && c.Downloaded > 0).OrderByDescending(c => c.LastDownloadAt).DistinctBy(c => c.Id))
        {
            if (result.Count >= take) break;
            var d = await manga.GetSeriesDetailAsync(card.Id, ct);
            if (d is null) continue;
            var chapters = (await ChaptersOfAsync(d, ct, card.LastDownloadAt)).Select(x => x.Chapter)
                .OrderByDescending(c => c.SortKey == double.MaxValue ? double.MinValue : c.SortKey).ThenByDescending(c => c.Id);
            result.AddRange(chapters.Take(Math.Min(10, take - result.Count)));
        }
        return result;
    }

    public async Task<IReadOnlyList<ShareContinueItem>> ContinueAsync(int take, CancellationToken ct = default)
    {
        var overview = await manga.GetReadingOverviewAsync(Math.Max(20, take * 4), 1, ct);
        var ids = overview.Recent.Where(r => r.SeriesId is not null).OrderByDescending(r => r.ViewedAt)
            .Select(r => r.SeriesId!.Value).Distinct().Take(take * 2).ToList();
        var result = new List<ShareContinueItem>();
        foreach (var id in ids)
        {
            if (result.Count >= take) break;
            if (await SeriesDetailAsync(id, ct) is { Continue: { } c } d) result.Add(new ShareContinueItem(d.Series, c));
        }
        return result;
    }

    // ===================================================================== capítulos

    public async Task<ShareChapterFile?> ChapterAsync(int localChapterId, CancellationToken ct = default)
    {
        MangaReadTarget t;
        try
        {
            t = await manga.ResolveChapterAsync(localChapterId, ct);
        }
        catch (RemoteInvocationException e)
        {
            logger.LogDebug("Compartir: el capítulo {Id} no se pudo resolver: {Message}", localChapterId, e.Message);
            return null;
        }
        return new ShareChapterFile(t.LocalChapterId, t.SeriesId, t.SeriesTitle, ShareText.Label(t.Number, t.Path), t.Title, t.Path,
            t.Previous is { } p ? new ShareLink(p.LocalChapterId, p.Label) : null, t.Next is { } n ? new ShareLink(n.LocalChapterId, n.Label) : null,
            t.SavedPage, t.SavedPages, t.Finished, t.StartPage);
    }

    public async Task<string?> CoverFileAsync(int seriesId, CancellationToken ct = default) =>
        (await manga.GetSeriesDetailAsync(seriesId, ct))?.CoverPath;

    public async Task<bool> SaveProgressAsync(int localChapterId, int page, int pages, bool finished, CancellationToken ct = default)
    {
        if (page < 1 || pages < 1) return false;
        try
        {
            await manga.SaveReadingPositionAsync(localChapterId, page, pages, finished, ct);
            return true;
        }
        catch (RemoteInvocationException e)
        {
            logger.LogDebug("Compartir: no se guardó la posición del capítulo {Id}: {Message}", localChapterId, e.Message);
            return false;
        }
    }

    // ===================================================================== progreso

    public async Task<IReadOnlyList<ShareSeriesKey>> SeriesKeysAsync(CancellationToken ct = default)
    {
        var cards = new List<MangaSeriesCard>();
        foreach (var root in new[] { MangaRoot.Downloads, MangaRoot.Ready }) cards.AddRange(await CardsAsync(new MangaSeriesQuery(Root: root), ct));
        // Los títulos alternativos y la URL solo vienen en la ficha: una llamada por serie (la importación es rara).
        var keys = new List<ShareSeriesKey>();
        foreach (var card in cards.DistinctBy(c => c.Id))
        {
            var d = await manga.GetSeriesDetailAsync(card.Id, ct);
            keys.Add(d is null
                ? new ShareSeriesKey(card.Id, card.Title, [], card.SourceId, null)
                : new ShareSeriesKey(d.Id, d.Title, (d.AltTitles ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), d.SourceId, d.Url));
        }
        return keys;
    }

    public async Task<IReadOnlyList<ShareReading>> ReadingsAsync(IReadOnlyCollection<int>? seriesIds, CancellationToken ct = default)
    {
        IEnumerable<int> ids;
        if (seriesIds is not null) ids = seriesIds;
        else
        {
            var cards = new List<MangaSeriesCard>();
            foreach (var root in new[] { MangaRoot.Downloads, MangaRoot.Ready }) cards.AddRange(await CardsAsync(new MangaSeriesQuery(Root: root), ct));
            // Las que tienen algo leído: última lectura o menos «sin leer» que descargados.
            ids = cards.Where(c => c.LastReadAt is not null || c.Unread < c.Downloaded).Select(c => c.Id).Distinct();
        }
        var result = new List<ShareReading>();
        foreach (var id in ids)
        {
            var d = await manga.GetSeriesDetailAsync(id, ct);
            if (d is null) continue;
            var locals = await manga.GetLocalChaptersAsync(id, ct);
            var byLocal = (await CatalogAsync(id, ct)).Where(c => c.LocalChapterId is not null)
                .GroupBy(c => c.LocalChapterId!.Value).ToDictionary(g => g.Key, g => g.First());
            foreach (var l in locals)
            {
                byLocal.TryGetValue(l.Id, out var info);
                var number = l.Number ?? info?.Number;
                var label = ChapterNumber.TryParse(number, out var n) ? n.Text : Path.GetFileNameWithoutExtension(l.RelativePath.Replace('\\', '/').Split('/').Last());
                var hasReading = info is not null && (info.ReadPage is not null || info.ReadFinished);
                result.Add(new ShareReading(l.Id, id, d.Title, d.SourceId, d.Url, label, l.PageCount, ShareText.ReaderPages(l),
                    hasReading ? info!.ReadPage ?? info.ReadPages : null, hasReading ? info!.ReadPages : null, info?.ReadFinished ?? false,
                    info?.ViewedAt, info?.ViewedAt));
            }
        }
        return result;
    }

    /// <summary>
    /// «Leído» va con <see cref="IMangaService.MarkReadAsync"/>; una página a medias, con
    /// <see cref="IMangaService.SaveReadingPositionAsync"/>. El contrato no deja fijar la fecha de lectura: el módulo pone
    /// la de ahora (pendiente: un método de importación con fechas).
    /// </summary>
    public async Task ApplyReadingsAsync(IReadOnlyList<ShareReadingChange> changes, CancellationToken ct = default)
    {
        var read = changes.Where(c => c.Finished).Select(c => c.LocalChapterId).Distinct().ToList();
        for (var i = 0; i < read.Count; i += 500) await manga.MarkReadAsync(read.GetRange(i, Math.Min(500, read.Count - i)), true, ct);
        foreach (var c in changes.Where(c => !c.Finished))
        {
            try { await manga.SaveReadingPositionAsync(c.LocalChapterId, c.Page, c.Pages, false, ct); }
            catch (RemoteInvocationException e) { logger.LogWarning("Compartir: no se importó la lectura del capítulo {Id}: {Message}", c.LocalChapterId, e.Message); }
        }
    }
}
