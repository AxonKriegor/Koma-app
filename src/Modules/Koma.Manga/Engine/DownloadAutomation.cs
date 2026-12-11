using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;

namespace Koma.Manga.Engine;

/// <summary>
/// Automatismos del motor que dependen de las colas: la fuente de respaldo (un capítulo que falla se pide a otra serie de
/// su unificación), la regla «pasar a Listas al terminar» y el Taller por serie de D-06 («optimizar al terminar cada
/// descarga», si se pasa <paramref name="diskJobs"/>). Se engancha una vez al arrancar, antes que las colas.
/// </summary>
public sealed class DownloadAutomation(IDbContextFactory<MangaDbContext> contextFactory, QueueService queues, ReadyService ready, DownloadEngine engine,
    DownloadSettingsService settings, IClock clock, ILogger<DownloadAutomation> logger, DiskJobsService? diskJobs = null)
{
    /// <summary>Principio del mensaje del capítulo que se pidió a otra serie (marca que esa serie ya se intentó).</summary>
    public const string FallbackPrefix = "Se descarga de ";

    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];
    private int _attached;

    public void Attach()
    {
        if (Interlocked.Exchange(ref _attached, 1) == 1) return;
        engine.Fallback = FallbackAsync;
        engine.QueueFinished += OnQueueFinished;
        if (diskJobs is not null) engine.ChapterDownloaded += OnChapterDownloaded;
    }

    // ===================================================================== Taller por serie (D-06)

    private void OnChapterDownloaded(DownloadedChapter c) => _ = Task.Run(async () =>
    {
        try { await OptimizeAfterDownloadAsync(c); }
        catch (Exception e) when (e is InvalidOperationException or DbUpdateException or IOException)
        {
            logger.LogInformation("Taller por serie: no se pudo poner en cola la optimización ({Message})", e.Message);
        }
    });

    /// <summary>
    /// Regla «optimizar al terminar cada descarga»: si la serie (o la base de su unificación, dueña de la carpeta) la tiene,
    /// el capítulo recién descargado va a la cola de optimización del carril de disco. Devuelve si se puso en cola.
    /// </summary>
    public async Task<bool> OptimizeAfterDownloadAsync(DownloadedChapter c)
    {
        if (diskJobs is null) return false;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            var series = await db.Series.AsNoTracking().Where(s => s.Id == c.SeriesId).Select(s => new { s.Rules, s.UnifiedIntoId }).FirstOrDefaultAsync();
            if (series is null) return false;
            var on = SeriesRules.Parse(series.Rules).OptimizeAfterDownload;
            if (!on && series.UnifiedIntoId is { } baseId)
                on = SeriesRules.Parse(await db.Series.AsNoTracking().Where(s => s.Id == baseId).Select(s => s.Rules).FirstOrDefaultAsync()).OptimizeAfterDownload;
            if (!on) return false;
        }
        var r = await diskJobs.OptimizeChaptersAsync([c.LocalChapterId]);
        var added = r.Sum(x => x.Added);
        if (added > 0) logger.LogInformation("Taller por serie: el capítulo {Chapter} de la serie {Series} se optimiza al terminar su descarga", c.LocalChapterId, c.SeriesId);
        return added > 0;
    }

    // ===================================================================== fuente de respaldo

    /// <summary>
    /// Un capítulo falló (error, retirado o 404) en su serie: si es de una unificación, se pone en cola ese número en la
    /// siguiente serie del grupo (por prioridad, la base primero) que lo tenga disponible y que no lo haya intentado ya.
    /// Devuelve el mensaje para el registro de la cola, o null si no hay otra que lo tenga.
    /// </summary>
    public async Task<string?> FallbackAsync(FailedChapter f)
    {
        List<Series> ordered;
        Series failed;
        List<Chapter> chapters;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == f.SeriesId);
            if (series is null) return null;
            failed = series;
            var baseId = series.UnifiedIntoId ?? series.Id;
            var members = await db.Series.AsNoTracking().Where(s => s.Id == baseId || s.UnifiedIntoId == baseId).ToListAsync();
            if (members.Count < 2) return null; // no es una unificación
            ordered = members.OrderBy(s => s.Id == baseId ? -1 : s.UnifyOrder).ThenBy(s => s.Id).ToList();
            var ids = ordered.Select(s => s.Id).ToList();
            // Ya está completo en el grupo (lo trajo otra serie mientras tanto).
            if (await db.LocalChapters.AnyAsync(c => c.SeriesId == baseId && c.State == LocalChapterState.Complete && c.ChapterNumber == f.Number)) return null;
            var items = await db.QueueItems.AsNoTracking()
                .Where(i => i.Id != f.ItemId && i.ChapterVersion != null && ids.Contains(i.ChapterVersion.Chapter!.SeriesId) && i.ChapterVersion.Chapter.Number == f.Number)
                .Select(i => new { i.State, i.Error, i.ChapterVersion!.Chapter!.SeriesId, QueueState = i.Queue!.State }).ToListAsync();
            // Ya viene de camino desde otra serie.
            if (items.Any(i => i.State is QueueItemState.Waiting or QueueItemState.Running && Active.Contains(i.QueueState))) return null;
            var tried = items.Where(i => i.State is QueueItemState.Failed or QueueItemState.Partial
                    || i.State == QueueItemState.Cancelled && i.Error != null && i.Error.StartsWith(FallbackPrefix, StringComparison.Ordinal))
                .Select(i => i.SeriesId).ToHashSet();
            tried.Add(f.SeriesId);
            ordered = ordered.Where(s => !tried.Contains(s.Id)).ToList();
            chapters = await db.Chapters.AsNoTracking().Include(c => c.Versions)
                .Where(c => ids.Contains(c.SeriesId) && c.Number == f.Number).ToListAsync();
        }

        foreach (var s in ordered)
        {
            var chapter = chapters.FirstOrDefault(c => c.SeriesId == s.Id);
            var version = chapter is null ? null : Preferred(chapter, s.PreferredGroup ?? settings.Current.PreferredGroup);
            if (version is null) continue;
            var r = await queues.EnqueueAsync(s.Id, [version.Id]);
            if (r.Added == 0) continue;
            var message = $"{FallbackPrefix}«{s.Title}» ({SourceCatalog.NameOf(s.SourceId)}) en su lugar";
            await using (var db = await contextFactory.CreateDbContextAsync())
            {
                db.QueueLog.Add(new QueueLogEntry
                {
                    QueueId = r.QueueId, At = clock.UtcNow, Level = LogLevelKind.Info,
                    Message = $"Capítulo {f.Number}: fuente de respaldo (falló en «{failed.Title}»{(f.Error is null ? "" : ": " + f.Error)})",
                });
                await db.SaveChangesAsync();
            }
            logger.LogInformation("Fuente de respaldo: el capítulo {Number} de «{Failed}» se pide a «{Other}»", f.Number, failed.Title, s.Title);
            return message;
        }
        return null;
    }

    /// <summary>La versión que se descargaría: la del scan preferido o la más reciente; nunca una retirada.</summary>
    private static ChapterVersion? Preferred(Chapter chapter, string? group)
    {
        var available = chapter.Versions.Where(v => !v.IsUnavailable).OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).ToList();
        return (group is { Length: > 0 } ? available.FirstOrDefault(v => v.GroupName?.Contains(group.Trim(), StringComparison.CurrentCultureIgnoreCase) == true) : null)
            ?? available.FirstOrDefault();
    }

    // ===================================================================== pasar a Listas al terminar

    private void OnQueueFinished(FinishedQueue f)
    {
        // También al terminar una optimización: con el Taller por serie, el paso a Listas espera a que acabe el disco.
        if (f.Kind is not (QueueKind.Download or QueueKind.Optimize) || f.SeriesId is not { } sid) return;
        _ = Task.Run(async () =>
        {
            try { await MoveWhenDoneAsync(sid); }
            catch (Exception e) when (e is InvalidOperationException or DbUpdateException or IOException)
            {
                logger.LogInformation("Reglas: no se pudo pasar a Listas al terminar ({Message})", e.Message);
            }
        });
    }

    /// <summary>Regla «pasar a Listas al terminar»: cuando ya no se descarga nada de la serie (o de su unificación).</summary>
    public async Task<ReadyEnqueueResult?> MoveWhenDoneAsync(int seriesId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId);
        if (series is null) return null;
        var baseId = series.UnifiedIntoId ?? series.Id;
        var root = baseId == series.Id ? series : await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == baseId);
        if (root is null || root.AutoReady) return null; // la unificación ya lo hace sola
        if (!SeriesRules.Parse(series.Rules).MoveToReadyWhenDone && !SeriesRules.Parse(root.Rules).MoveToReadyWhenDone) return null;
        if (ready.Problem() is { } problem)
        {
            logger.LogInformation("Reglas de «{Title}»: no se pasa a Listas ({Problem})", root.Title, problem);
            return null;
        }
        if (await db.Queues.AnyAsync(q => q.SeriesId == baseId && q.Lane == QueueLane.Disk && Active.Contains(q.State))) return null;
        if (await db.Queues.AnyAsync(q => q.SeriesId != null && q.Lane == QueueLane.Download && Active.Contains(q.State)
                && (q.SeriesId == baseId || db.Series.Any(s => s.Id == q.SeriesId && s.UnifiedIntoId == baseId)))) return null;
        if (!await db.LocalChapters.AnyAsync(c => c.SeriesId == baseId && c.Root == LibraryRoot.Downloads && c.State == LocalChapterState.Complete)) return null;
        var r = await ready.MoveToReadyAsync(baseId);
        if (r.Chapters > 0) logger.LogInformation("Reglas de «{Title}»: {N} capítulos pasan solos a Listas", root.Title, r.Chapters);
        return r;
    }
}
