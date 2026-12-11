using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Persistence;

namespace Koma.Manga.Engine;

public sealed record DiskJobResult(int QueueId, int Added, int AlreadyQueued);

/// <summary>Capítulos guardados como carpeta (para convertirlos a CBZ).</summary>
public sealed record FolderChapters(int Chapters, int Series);

/// <summary>
/// Trabajos del carril de disco que pide el usuario: exportar una serie a CBZ limpios y convertir capítulos guardados
/// como carpeta a CBZ. Una cola por serie; si ya hay una activa del mismo tipo, se añade a ella. Los ejecuta
/// <see cref="DownloadEngine"/> de uno en uno, sin esperar a las descargas.
/// </summary>
public sealed class DiskJobsService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock, DownloadEngine engine)
{
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    /// <summary>Exporta los capítulos completos de la serie (de Mis series y de Listas), o solo estos.</summary>
    public async Task<DiskJobResult> ExportAsync(int seriesId, IReadOnlyCollection<int>? localChapterIds = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var chapters = await db.LocalChapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.State == LocalChapterState.Complete && c.Format != ChapterFormat.Archive
                        && (localChapterIds == null || localChapterIds.Contains(c.Id)))
            .Select(c => new { c.Id, c.ChapterNumber, c.RelativePath }).ToListAsync(ct);
        return await EnqueueAsync(db, seriesId, QueueKind.Export, chapters.Select(c => (c.Id, c.ChapterNumber, c.RelativePath)).ToList(), "Exportar", ct);
    }

    /// <summary>Convierte a CBZ los capítulos completos guardados como carpeta de una serie (o de todas: una cola por serie).</summary>
    public async Task<IReadOnlyList<DiskJobResult>> ConvertAsync(int? seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var chapters = await db.LocalChapters.AsNoTracking()
            .Where(c => c.Format == ChapterFormat.Folder && c.State == LocalChapterState.Complete && c.SeriesId != null && (seriesId == null || c.SeriesId == seriesId))
            .Select(c => new { c.Id, SeriesId = c.SeriesId!.Value, c.ChapterNumber, c.RelativePath }).ToListAsync(ct);
        var results = new List<DiskJobResult>();
        foreach (var g in chapters.GroupBy(c => c.SeriesId))
            results.Add(await EnqueueAsync(db, g.Key, QueueKind.Convert, g.Select(c => (c.Id, c.ChapterNumber, c.RelativePath)).ToList(), "Convertir", ct));
        return results;
    }

    /// <summary>
    /// Optimiza las imágenes (recomprime a WebP) de los capítulos completos de una serie, o de toda la biblioteca (una cola
    /// por serie). Solo cambia los capítulos que ahorran lo suficiente, y siempre tras comprobar la copia.
    /// </summary>
    public async Task<IReadOnlyList<DiskJobResult>> OptimizeAsync(int? seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var chapters = await db.LocalChapters.AsNoTracking()
            .Where(c => c.State == LocalChapterState.Complete && c.Format != ChapterFormat.Archive && c.SeriesId != null && (seriesId == null || c.SeriesId == seriesId))
            .Select(c => new { c.Id, SeriesId = c.SeriesId!.Value, c.ChapterNumber, c.RelativePath }).ToListAsync(ct);
        var results = new List<DiskJobResult>();
        foreach (var g in chapters.GroupBy(c => c.SeriesId))
            results.Add(await EnqueueAsync(db, g.Key, QueueKind.Optimize, g.Select(c => (c.Id, c.ChapterNumber, c.RelativePath)).ToList(), "Optimizar imágenes", ct));
        return results;
    }

    /// <summary>
    /// Optimiza solo estos capítulos completos (Taller por serie, D-06: el que acaba de descargarse). Van a la cola de
    /// optimización activa de su serie o a una nueva; los que ya esperan en ella no se repiten.
    /// </summary>
    public async Task<IReadOnlyList<DiskJobResult>> OptimizeChaptersAsync(IReadOnlyCollection<int> localChapterIds, CancellationToken ct = default)
    {
        if (localChapterIds.Count == 0) return [];
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var chapters = await db.LocalChapters.AsNoTracking()
            .Where(c => localChapterIds.Contains(c.Id) && c.State == LocalChapterState.Complete && c.Format != ChapterFormat.Archive && c.SeriesId != null)
            .Select(c => new { c.Id, SeriesId = c.SeriesId!.Value, c.ChapterNumber, c.RelativePath }).ToListAsync(ct);
        var results = new List<DiskJobResult>();
        foreach (var g in chapters.GroupBy(c => c.SeriesId))
            results.Add(await EnqueueAsync(db, g.Key, QueueKind.Optimize, g.Select(c => (c.Id, c.ChapterNumber, c.RelativePath)).ToList(), "Taller por serie: optimizar al descargar", ct));
        return results;
    }

    /// <summary>Capítulos completos que siguen como carpeta (Diagnóstico › Mantenimiento).</summary>
    public async Task<FolderChapters> FolderChaptersAsync(int? seriesId = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var q = db.LocalChapters.Where(c => c.Format == ChapterFormat.Folder && c.State == LocalChapterState.Complete && c.SeriesId != null && (seriesId == null || c.SeriesId == seriesId));
        return new FolderChapters(await q.CountAsync(ct), await q.Select(c => c.SeriesId).Distinct().CountAsync(ct));
    }

    private async Task<DiskJobResult> EnqueueAsync(MangaDbContext db, int seriesId, QueueKind kind, List<(int Id, string? Number, string Path)> chapters, string verb, CancellationToken ct)
    {
        if (chapters.Count == 0) return new DiskJobResult(0, 0, 0);
        var title = await db.Series.Where(s => s.Id == seriesId).Select(s => s.Title).FirstAsync(ct);
        var queue = await db.Queues.Include(q => q.Items)
            .FirstOrDefaultAsync(q => q.SeriesId == seriesId && q.Kind == kind && Active.Contains(q.State), ct);
        var isNew = queue is null;
        if (queue is null)
        {
            queue = new DownloadQueue
            {
                SeriesId = seriesId, Kind = kind, Lane = QueueLane.Disk, State = QueueState.Waiting, Title = title, CreatedAt = clock.UtcNow,
                Position = (await db.Queues.MaxAsync(q => (long?)q.Position, ct) ?? 0) + 1,
            };
            db.Queues.Add(queue);
        }
        var queued = queue.Items.Where(i => i.State is QueueItemState.Waiting or QueueItemState.Running).Select(i => i.LocalChapterId).OfType<int>().ToHashSet();
        var order = queue.Items.Count == 0 ? 0 : queue.Items.Max(i => i.Order) + 1;
        int added = 0, already = 0;
        foreach (var c in chapters.OrderBy(c => c.Number is not null && ChapterNumber.TryParse(c.Number, out var n) ? n.SortKey : double.MaxValue).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!queued.Add(c.Id)) { already++; continue; }
            queue.Items.Add(new QueueItem
            {
                LocalChapterId = c.Id, Order = order++, State = QueueItemState.Waiting,
                Label = c.Number is not null && ChapterNumber.TryParse(c.Number, out var n) ? "Capítulo " + n.Padded() : Path.GetFileNameWithoutExtension(c.Path.Split('/').Last()),
            });
            added++;
        }
        if (added == 0)
        {
            if (isNew) return new DiskJobResult(0, 0, already);
            return new DiskJobResult(queue.Id, 0, already);
        }
        if (queue.State is QueueState.Done or QueueState.Failed) queue.State = QueueState.Waiting;
        await db.SaveChangesAsync(ct);
        db.QueueLog.Add(new QueueLogEntry
        {
            QueueId = queue.Id, At = clock.UtcNow, Level = LogLevelKind.Info,
            Message = $"{verb}: {(isNew ? "cola creada con" : "añadidos")} {added} {(added == 1 ? "capítulo" : "capítulos")}",
        });
        await db.SaveChangesAsync(ct);
        engine.Wake(structural: true);
        return new DiskJobResult(queue.Id, added, already);
    }
}
