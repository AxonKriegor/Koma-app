using Microsoft.EntityFrameworkCore;
using Koma.Core.Naming;
using Koma.Manga.Domain;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Una tarjeta de Mis series.</summary>
public sealed record SeriesCard(
    int Id, string Title, string SourceId, MangaType Type, string? Demography, PublicationStatus Status, string? CoverUrl, string? FolderName,
    int Chapters, int Downloaded, int Incomplete, long Bytes, DateTime AddedAt, DateTime? LastDownloadAt,
    int? QueueId, QueueState? QueueState, int QueueDone, int QueueTotal, LibraryRoot Root = LibraryRoot.Downloads, int NewInDownloads = 0,
    bool Moving = false, bool IsAdult = false, string? LastRead = null, DateTime? LastReadAt = null, int Feeders = 0, IReadOnlyList<string>? FeederSources = null)
{
    /// <summary>Serie unificada: recibe capítulos de otras series (de otras fuentes o con otro nombre).</summary>
    public bool IsUnified => Feeders > 0;

    public int Pending => Math.Max(0, Chapters - Downloaded);

    /// <summary>Datos para los filtros avanzados y los órdenes nuevos (valoración, estado, géneros, etiquetas…).</summary>
    public SeriesFacets Facets { get; init; } = SeriesFacets.None;
}

/// <summary>
/// Lo que se filtra de una tarjeta además de lo que ya se ve: datos personales, puntuación de AniList, géneros, etiquetas,
/// títulos alternativos (para buscar) y capítulos completos sin leer.
/// </summary>
public sealed record SeriesFacets(int? Rating = null, ReadStatus ReadStatus = ReadStatus.None, int? MetaScore = null, IReadOnlyList<int>? GenreIds = null,
    IReadOnlyList<int>? TagIds = null, string? AltTitles = null, int Unread = 0)
{
    public static readonly SeriesFacets None = new();
    public IReadOnlyList<int> Genres => GenreIds ?? [];
    public IReadOnlyList<int> Tags => TagIds ?? [];
}

/// <summary>Estado de un capítulo de la ficha para la pantalla de la serie.</summary>
public enum ChapterStatus { Pending, Downloaded, Incomplete, Queued, Downloading, Failed }

public sealed record VersionRow(int Id, string SourceChapterId, string Url, string? Group, DateOnly? PublishedAt);

public sealed record ChapterRow(int ChapterId, string Number, double SortKey, string? Title, IReadOnlyList<VersionRow> Versions,
    ChapterStatus Status, int? DownloadedVersionId, string? LocalPath, int? Pages, long Bytes, string? Error, LibraryRoot? LocalRoot = null,
    int? LocalChapterId = null, int? ReadPage = null, int? ReadPages = null, bool ReadFinished = false, DateTime? ReadAt = null,
    DateTime? ViewedAt = null, int? MissingPages = null);

/// <param name="InDownloads">Capítulos de la serie en la carpeta de mangas (para una serie de Listas: los nuevos sin juntar).</param>
/// <param name="InReady">Capítulos de la serie en la carpeta de Listas.</param>
/// <param name="MoveQueueId">Movimiento a o desde Listas en marcha o en espera.</param>
/// <param name="Feeders">Series que alimentan a esta (es la base de una unificación).</param>
/// <param name="UnifiedIntoTitle">Título de la serie unificada a la que alimenta esta, o null.</param>
public sealed record SeriesDetail(Series Series, IReadOnlyList<string> Genres, IReadOnlyList<ChapterRow> Chapters, int? QueueId, QueueState? QueueState,
    int InDownloads = 0, int InReady = 0, int? MoveQueueId = null, int Feeders = 0, string? UnifiedIntoTitle = null);

/// <summary>Un capítulo en disco para Revisar páginas.</summary>
public sealed record ReviewChapterRow(int Id, string? Number, string RelativePath, LibraryRoot Root, int PageCount, int ValidPages, int Excluded, long Bytes,
    LocalChapterState State, double SortKey);

/// <summary>Una cola para la pantalla Descargas.</summary>
public sealed record QueueRow(int Id, int? SeriesId, string Title, string? SourceId, QueueKind Kind, QueueLane Lane, QueueState State, long Position,
    DateTime CreatedAt, DateTime? FinishedAt, string? LastError, int Total, int Done, int Problems, string? CoverUrl, string? FolderName, bool IsAdult = false);

public sealed record QueueItemRow(int Id, string Label, QueueItemState State, int PagesDone, int PagesTotal, string? Error);

public sealed record QueueLogRow(DateTime At, LogLevelKind Level, string Message);

/// <summary>Cifras del disco de una serie (consulta agregada).</summary>
public sealed class LocalStats
{
    public int SeriesId { get; set; }
    public int Complete { get; set; }
    public int Incomplete { get; set; }
    public long Bytes { get; set; }
    public DateTime? LastModified { get; set; }
    public int InDownloads { get; set; }
    /// <summary>Capítulos completos en disco sin terminar de leer.</summary>
    public int Unread { get; set; }
}

/// <summary>Consultas de solo lectura para Mis series, la serie, Descargas e Historial.</summary>
public sealed class LibraryQueries(IDbContextFactory<MangaDbContext> contextFactory)
{
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    // Los enumerados se guardan como texto (Complete, Downloads). Un archivo sin capítulo de la fuente (las series de tu
    // biblioteca, o uno que la fuente no tiene) cuenta por sí mismo: -Id no choca con ningún ChapterId.
    private const string LocalStatsSql = """
        SELECT l."SeriesId" AS "SeriesId",
               COUNT(DISTINCT CASE WHEN l."State" = 'Complete' THEN COALESCE(v."ChapterId", -l."Id") END) AS "Complete",
               COUNT(DISTINCT COALESCE(v."ChapterId", -l."Id")) - COUNT(DISTINCT CASE WHEN l."State" = 'Complete' THEN COALESCE(v."ChapterId", -l."Id") END) AS "Incomplete",
               COALESCE(SUM(l."Bytes"), 0) AS "Bytes",
               MAX(l."ModifiedAt") AS "LastModified",
               SUM(CASE WHEN l."Root" = 'Downloads' THEN 1 ELSE 0 END) AS "InDownloads",
               SUM(CASE WHEN l."State" = 'Complete' AND COALESCE(p."Finished", 0) = 0 THEN 1 ELSE 0 END) AS "Unread"
        FROM "LocalChapters" AS l
        LEFT JOIN "ChapterVersions" AS v ON v."Id" = l."ChapterVersionId"
        LEFT JOIN "ReadingPositions" AS p ON p."LocalChapterId" = l."Id"
        WHERE l."SeriesId" IS NOT NULL
        GROUP BY l."SeriesId"
        """;

    /// <summary>
    /// Tarjetas de Mis series (<paramref name="root"/> = Downloads: las series de la carpeta de mangas y las de Listas con
    /// capítulos nuevos sin juntar) o de Listas (Ready).
    /// </summary>
    public async Task<IReadOnlyList<SeriesCard>> SeriesCardsAsync(LibraryRoot root = LibraryRoot.Downloads, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var all = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.SourceId, s.Type, s.Demography, s.PublicationStatus, CoverUrl = s.CustomCover ?? s.CoverUrl, s.FolderName, s.AddedAt, s.Root, s.IsAdult, s.UnifiedIntoId,
                s.Rating, s.ReadStatus, s.MetaScore, s.AltTitles }).ToListAsync(ct);
        // Géneros y etiquetas de cada serie (filtros avanzados): unas miles de filas pequeñas.
        var genresOf = (await db.SeriesGenres.Select(g => new { g.SeriesId, g.GenreId }).ToListAsync(ct))
            .GroupBy(g => g.SeriesId).ToDictionary(g => g.Key, g => (IReadOnlyList<int>)g.Select(x => x.GenreId).ToArray());
        var tagsOf = (await db.SeriesTags.Select(t => new { t.SeriesId, t.TagId }).ToListAsync(ct))
            .GroupBy(t => t.SeriesId).ToDictionary(g => g.Key, g => (IReadOnlyList<int>)g.Select(x => x.TagId).ToArray());
        // Unificaciones: las series que alimentan a otra no se muestran solas; la base cuenta los números de todo el grupo.
        var feeders = all.Where(s => s.UnifiedIntoId is not null).GroupBy(s => s.UnifiedIntoId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var unified = new Dictionary<int, (int Numbers, int Complete, int Incomplete, int NewInDownloads)>();
        if (feeders.Count > 0)
        {
            var groupIds = feeders.Keys.Concat(feeders.Values.SelectMany(f => f.Select(x => x.Id))).ToList();
            var baseOf = feeders.SelectMany(kv => kv.Value.Select(f => (f.Id, Base: kv.Key))).ToDictionary(x => x.Id, x => x.Base);
            var numbers = (await db.Chapters.Where(c => groupIds.Contains(c.SeriesId)).Select(c => new { c.SeriesId, c.Number }).ToListAsync(ct))
                .Select(c => (Base: baseOf.GetValueOrDefault(c.SeriesId, c.SeriesId), c.Number)).ToList();
            var baseIds = feeders.Keys.ToList();
            var files = await db.LocalChapters.Where(c => c.SeriesId != null && baseIds.Contains(c.SeriesId.Value) && c.ChapterNumber != null)
                .Select(c => new { SeriesId = c.SeriesId!.Value, c.ChapterNumber, c.State, c.Root }).ToListAsync(ct);
            foreach (var id in baseIds)
            {
                var mine = files.Where(f => f.SeriesId == id).ToList();
                var complete = mine.Where(f => f.State == LocalChapterState.Complete).Select(f => f.ChapterNumber!).ToHashSet();
                var ready = mine.Where(f => f.Root == LibraryRoot.Ready).Select(f => f.ChapterNumber!).ToHashSet();
                var known = numbers.Where(n => n.Base == id).Select(n => n.Number).Concat(mine.Select(f => f.ChapterNumber!)).ToHashSet();
                unified[id] = (known.Count, complete.Count, mine.Select(f => f.ChapterNumber!).Distinct().Count(n => !complete.Contains(n)),
                    mine.Where(f => f.Root == LibraryRoot.Downloads && !ready.Contains(f.ChapterNumber!)).Select(f => f.ChapterNumber!).Distinct().Count());
            }
        }
        var chapters = await db.Chapters.GroupBy(c => c.SeriesId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        // Cifras del disco por serie, agregadas en SQLite: una fila por serie en lugar de los ~100.000 capítulos.
        // Incompletos = números con algún archivo en disco pero ninguno completo.
        var local = (await db.Database.SqlQueryRaw<LocalStats>(LocalStatsSql).ToListAsync(ct)).ToDictionary(x => x.SeriesId);
        var queues = (await db.Queues.AsNoTracking().Where(q => q.SeriesId != null && Active.Contains(q.State))
                .Select(q => new { q.Id, SeriesId = q.SeriesId!.Value, q.Lane, q.State, Total = q.Items.Count, Done = q.Items.Count(i => i.State == QueueItemState.Done || i.State == QueueItemState.AlreadyDone) })
                .ToListAsync(ct))
            .GroupBy(q => q.SeriesId).ToDictionary(g => g.Key, g => g.ToList());
        // Último capítulo abierto en el lector de cada serie (solo las posiciones con fecha de lectura: pocas filas).
        var lastRead = (await db.ReadingPositions.AsNoTracking().Where(p => p.ViewedAt != null && p.LocalChapter!.SeriesId != null)
                .Select(p => new
                {
                    SeriesId = p.LocalChapter!.SeriesId!.Value,
                    Number = p.LocalChapter.ChapterNumber ?? p.LocalChapter.ChapterVersion!.Chapter!.Number,
                    p.ViewedAt,
                })
                .ToListAsync(ct))
            .GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => ReadingProgress.Last(g, x => x.ViewedAt, x => ChapterNumber.TryParse(x.Number, out var n) ? n.SortKey : -1));
        var result = new List<SeriesCard>();
        foreach (var s in all)
        {
            if (s.UnifiedIntoId is not null) continue;
            var mine = local.GetValueOrDefault(s.Id);
            var group = unified.TryGetValue(s.Id, out var u) ? u : ((int, int, int, int)?)null;
            var inDownloads = group?.Item4 ?? mine?.InDownloads ?? 0;
            var visible = root == LibraryRoot.Ready ? s.Root == LibraryRoot.Ready : s.Root == LibraryRoot.Downloads || inDownloads > 0;
            if (!visible) continue;
            var members = feeders.GetValueOrDefault(s.Id) ?? [];
            var memberIds = members.Select(m => m.Id).Append(s.Id).ToList();
            var myQueues = memberIds.SelectMany(id => queues.GetValueOrDefault(id) ?? []).ToList();
            var q = myQueues.FirstOrDefault(x => x.Lane == QueueLane.Download && x.SeriesId == s.Id) ?? myQueues.FirstOrDefault(x => x.Lane == QueueLane.Download);
            var read = lastRead.GetValueOrDefault(s.Id);
            result.Add(new SeriesCard(s.Id, s.Title, s.SourceId, s.Type, s.Demography, s.PublicationStatus, s.CoverUrl, s.FolderName,
                group?.Item1 ?? chapters.GetValueOrDefault(s.Id), group?.Item2 ?? mine?.Complete ?? 0, group?.Item3 ?? mine?.Incomplete ?? 0, mine?.Bytes ?? 0, s.AddedAt, mine?.LastModified,
                q?.Id, q?.State, q?.Done ?? 0, q?.Total ?? 0, s.Root, s.Root == LibraryRoot.Ready ? inDownloads : 0, myQueues.Any(x => x.Lane == QueueLane.Disk), s.IsAdult,
                read is null ? null : ChapterNumber.TryParse(read.Number, out var rn) ? rn.Text : read.Number, read?.ViewedAt,
                members.Count, members.Count == 0 ? null : members.Select(m => m.SourceId).Prepend(s.SourceId).Distinct().ToList())
            {
                Facets = new SeriesFacets(s.Rating, s.ReadStatus, s.MetaScore, genresOf.GetValueOrDefault(s.Id), tagsOf.GetValueOrDefault(s.Id), s.AltTitles, mine?.Unread ?? 0),
            });
        }
        return result;
    }

    /// <summary>Nombres de los géneros por id (para el filtro de género).</summary>
    public async Task<IReadOnlyDictionary<int, string>> GenreNamesAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Genres.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, ct);
    }

    public async Task<SeriesDetail?> SeriesDetailAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.AsNoTracking().Include(s => s.Chapters).ThenInclude(c => c.Versions).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return null;
        var genres = await db.SeriesGenres.Where(g => g.SeriesId == seriesId).Select(g => g.Genre!.Name).OrderBy(n => n).ToListAsync(ct);
        var local = await db.LocalChapters.AsNoTracking().Where(l => l.SeriesId == seriesId).ToListAsync(ct);
        var localIds = local.Select(l => l.Id).ToList();
        var positions = await db.ReadingPositions.AsNoTracking().Where(p => localIds.Contains(p.LocalChapterId)).ToDictionaryAsync(p => p.LocalChapterId, ct);
        var queue = await db.Queues.AsNoTracking().Include(q => q.Items)
            .FirstOrDefaultAsync(q => q.SeriesId == seriesId && q.Lane == QueueLane.Download && Active.Contains(q.State), ct);
        var lastItems = await db.QueueItems.AsNoTracking().Where(i => i.Queue!.SeriesId == seriesId && i.ChapterVersionId != null)
            .OrderByDescending(i => i.Id).Select(i => new { i.ChapterVersionId, i.State, i.Error }).ToListAsync(ct);

        // Índices por versión: una serie de 1.000+ capítulos no recorre listas enteras por cada capítulo.
        var localIndex = local.Select((l, k) => (l, k)).Where(x => x.l.ChapterVersionId is not null).ToLookup(x => x.l.ChapterVersionId!.Value);
        var queuedIndex = (queue?.Items ?? []).Select((i, k) => (i, k))
            .Where(x => x.i.ChapterVersionId is not null && x.i.State is QueueItemState.Waiting or QueueItemState.Running).ToLookup(x => x.i.ChapterVersionId!.Value);
        var lastIndex = new Dictionary<int, int>(); // versión → posición en lastItems (0 = el intento más reciente)
        for (var k = 0; k < lastItems.Count; k++) lastIndex.TryAdd(lastItems[k].ChapterVersionId!.Value, k);
        // Los que no vienen de una descarga de esta ficha (copiados a mano, de una carpeta o agregados desde el equipo) se
        // juntan por número.
        var versionIds = series.Chapters.SelectMany(c => c.Versions).Select(v => v.Id).ToHashSet();
        var loose = local.Select((l, k) => (l, k))
            .Where(x => (x.l.ChapterVersionId is not { } v || !versionIds.Contains(v)) && ChapterNumber.TryParse(x.l.ChapterNumber, out _))
            .ToLookup(x => ChapterNumber.Parse(x.l.ChapterNumber!).SortKey);
        var placed = new HashSet<int>();

        var rows = new List<ChapterRow>();
        foreach (var c in series.Chapters.OrderByDescending(c => c.SortKey))
        {
            // Mismo orden que antes: primero el completo y, a igualdad, el que va antes en la lista.
            var onDisk = c.Versions.SelectMany(v => localIndex[v.Id]).Concat(loose[c.SortKey].Where(x => !placed.Contains(x.l.Id)))
                .OrderByDescending(x => x.l.State == LocalChapterState.Complete).ThenBy(x => x.l.ChapterVersionId is null).ThenBy(x => x.k)
                .Select(x => x.l).FirstOrDefault();
            if (onDisk is not null) placed.Add(onDisk.Id);
            var queued = c.Versions.SelectMany(v => queuedIndex[v.Id]).OrderBy(x => x.k).Select(x => x.i).FirstOrDefault();
            var lastPos = c.Versions.Select(v => lastIndex.TryGetValue(v.Id, out var k) ? k : int.MaxValue).DefaultIfEmpty(int.MaxValue).Min();
            var last = lastPos == int.MaxValue ? null : lastItems[lastPos];
            var read = onDisk is not null ? positions.GetValueOrDefault(onDisk.Id) : null;
            var status = onDisk?.State == LocalChapterState.Complete ? ChapterStatus.Downloaded
                : queued?.State == QueueItemState.Running && queue!.State == QueueState.Running ? ChapterStatus.Downloading
                : queued is not null ? ChapterStatus.Queued
                : onDisk is not null ? ChapterStatus.Incomplete
                : last?.State == QueueItemState.Failed ? ChapterStatus.Failed
                : ChapterStatus.Pending;
            rows.Add(new ChapterRow(c.Id, c.Number, c.SortKey, onDisk?.Title ?? c.Title,
                c.Versions.OrderByDescending(v => v.PublishedAt).Select(v => new VersionRow(v.Id, v.SourceChapterId, v.Url, v.GroupName, v.PublishedAt)).ToList(),
                status, onDisk?.ChapterVersionId, onDisk?.RelativePath, onDisk?.PageCount, onDisk?.Bytes ?? 0,
                status is ChapterStatus.Failed or ChapterStatus.Incomplete ? last?.Error : null, onDisk?.Root,
                onDisk?.Id, read?.Page, read?.Pages, read?.Finished ?? false, read?.UpdatedAt, read?.ViewedAt, Missing(onDisk)));
        }
        // Los capítulos en disco que la ficha no tiene (una serie de tu biblioteca, o uno que la fuente no publica): una fila
        // propia, sin versiones, con id negativo para no chocar con los de la fuente.
        foreach (var g in loose.OrderByDescending(g => g.Key))
        {
            if (g.Where(x => !placed.Contains(x.l.Id)).OrderByDescending(x => x.l.State == LocalChapterState.Complete).ThenBy(x => x.k)
                    .Select(x => x.l).FirstOrDefault() is not { } l) continue;
            if (rows.Any(r => r.SortKey == g.Key)) continue; // la ficha ya tiene ese número (con otro archivo en disco)
            placed.Add(l.Id);
            var read = positions.GetValueOrDefault(l.Id);
            rows.Add(new ChapterRow(-l.Id, ChapterNumber.Parse(l.ChapterNumber!).Text, g.Key, l.Title, [],
                l.State == LocalChapterState.Complete ? ChapterStatus.Downloaded : ChapterStatus.Incomplete, null, l.RelativePath, l.PageCount, l.Bytes,
                null, l.Root, l.Id, read?.Page, read?.Pages, read?.Finished ?? false, read?.UpdatedAt, read?.ViewedAt, Missing(l)));
        }
        rows.Sort((a, b) => b.SortKey.CompareTo(a.SortKey));
        var move = await db.Queues.AsNoTracking().Where(q => q.SeriesId == seriesId && q.Lane == QueueLane.Disk && Active.Contains(q.State))
            .Select(q => (int?)q.Id).FirstOrDefaultAsync(ct);
        var feeders = await db.Series.CountAsync(s => s.UnifiedIntoId == seriesId, ct);
        var unifiedInto = series.UnifiedIntoId is { } b ? await db.Series.Where(s => s.Id == b).Select(s => s.Title).FirstOrDefaultAsync(ct) : null;
        return new SeriesDetail(series, genres, rows, queue?.Id, queue?.State,
            local.Count(l => l.Root == LibraryRoot.Downloads), local.Count(l => l.Root == LibraryRoot.Ready), move, feeders, unifiedInto);
    }

    /// <summary>Las páginas que le faltan a un capítulo incompleto (las quitadas a propósito no cuentan); null si está completo.</summary>
    private static int? Missing(LocalChapter? c) => c is { State: not LocalChapterState.Complete }
        ? Math.Max(0, c.PageCount - c.ValidPages - (string.IsNullOrEmpty(c.ExcludedPages) ? 0 : c.ExcludedPages.Split(',').Length))
        : null;

    /// <summary>Capítulos en disco de una serie (las dos carpetas), de menor a mayor.</summary>
    public async Task<IReadOnlyList<ReviewChapterRow>> ReviewChaptersAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == seriesId)
            .Select(c => new { c.Id, c.ChapterNumber, c.RelativePath, c.Root, c.PageCount, c.ValidPages, c.ExcludedPages, c.Bytes, c.State }).ToListAsync(ct);
        return rows.Select(c => new ReviewChapterRow(c.Id, c.ChapterNumber, c.RelativePath, c.Root, c.PageCount, c.ValidPages,
                string.IsNullOrEmpty(c.ExcludedPages) ? 0 : c.ExcludedPages.Split(',').Length, c.Bytes, c.State,
                ChapterNumber.TryParse(c.ChapterNumber, out var n) ? n.SortKey : double.MaxValue))
            .OrderBy(c => c.SortKey).ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<QueueRow>> QueuesAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Queues.AsNoTracking().OrderBy(q => q.Position)
            .Select(q => new QueueRow(q.Id, q.SeriesId, q.Title, q.Series != null ? q.Series.SourceId : q.Items.Select(i => i.SourceId).FirstOrDefault(), q.Kind, q.Lane, q.State, q.Position,
                q.CreatedAt, q.FinishedAt, q.LastError, q.Items.Count,
                q.Items.Count(i => i.State == QueueItemState.Done || i.State == QueueItemState.AlreadyDone),
                q.Items.Count(i => i.State == QueueItemState.Failed || i.State == QueueItemState.Partial),
                q.Series != null ? q.Series.CustomCover ?? q.Series.CoverUrl : null, q.Series != null ? q.Series.FolderName : null, q.Series != null && q.Series.IsAdult))
            .ToListAsync(ct);
    }

    public async Task<(IReadOnlyList<QueueItemRow> Items, IReadOnlyList<QueueLogRow> Log)> QueueDetailAsync(int queueId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var items = await db.QueueItems.AsNoTracking().Where(i => i.QueueId == queueId).OrderBy(i => i.Order)
            .Select(i => new QueueItemRow(i.Id, i.Label, i.State, i.PagesDone, i.PagesTotal, i.Error)).ToListAsync(ct);
        var log = await db.QueueLog.AsNoTracking().Where(l => l.QueueId == queueId).OrderByDescending(l => l.Id).Take(200)
            .Select(l => new QueueLogRow(l.At, l.Level, l.Message)).ToListAsync(ct);
        return (items, log);
    }

    public async Task<IReadOnlyList<DownloadRecord>> HistoryAsync(DownloadStatus? status, string? search, int take = 1000, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var q = db.DownloadHistory.AsNoTracking().AsQueryable();
        if (status is { } s) q = q.Where(h => h.Status == s);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var t = search.Trim().ToLower();
            q = q.Where(h => (h.MangaTitle ?? "").ToLower().Contains(t) || (h.ChapterNumber ?? "") == t);
        }
        return await q.OrderByDescending(h => h.StartedAt).Take(take).ToListAsync(ct);
    }

    public async Task<Dictionary<DownloadStatus, int>> HistoryCountsAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.DownloadHistory.GroupBy(h => h.Status).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
    }

    public async Task DeleteHistoryAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.DownloadHistory.Where(h => h.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>Quita la serie de Mis series (y su cola). Los archivos del disco y el historial se conservan.</summary>
    public async Task RemoveSeriesAsync(int seriesId, DownloadEngine engine, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var queues = await db.Queues.Where(q => q.SeriesId == seriesId && Active.Contains(q.State)).Select(q => q.Id).ToListAsync(ct);
        foreach (var q in queues) engine.Stop(q);
        await UnificationService.ReleaseAllAsync(db, seriesId, ct); // si era una unificación, sus series vuelven con sus capítulos
        await db.Queues.Where(q => q.SeriesId == seriesId).ExecuteDeleteAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteDeleteAsync(ct);
        engine.Wake(structural: true);
    }
}
