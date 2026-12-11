using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Persistence;

namespace Koma.Manga.Engine;

/// <summary>Resultado de poner capítulos en cola.</summary>
/// <param name="SkippedByRules">No se pusieron por las reglas de la serie («solo desde el capítulo N»).</param>
public sealed record EnqueueResult(int QueueId, int Added, int AlreadyQueued, int AlreadyDownloaded, bool NewQueue, int SkippedByRules = 0);

/// <summary>
/// Colas guardadas en la base de datos: una por serie (o por capítulo suelto), en dos carriles. El motor
/// (<see cref="DownloadEngine"/>) las ejecuta; aquí solo se crean y se cambian de estado.
/// </summary>
public sealed class QueueService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock, DownloadEngine engine)
{
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    /// <summary>
    /// Pone en cola estas versiones de capítulos de una serie. Si la serie ya tiene una cola activa, se añaden a ella.
    /// No se repite lo que ya está en cola ni lo que ya está completo en disco (salvo <paramref name="force"/>).
    /// </summary>
    public async Task<EnqueueResult> EnqueueAsync(int seriesId, IReadOnlyCollection<int> versionIds, bool force = false, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var series = await db.Series.FirstAsync(s => s.Id == seriesId, ct);
        var versions = await db.ChapterVersions.Include(v => v.Chapter)
            .Where(v => versionIds.Contains(v.Id) && v.Chapter!.SeriesId == seriesId).ToListAsync(ct);
        versions = versions.OrderBy(v => v.Chapter!.SortKey).ThenBy(v => v.Id).ToList();

        var queue = await db.Queues.Include(q => q.Items)
            .FirstOrDefaultAsync(q => q.SeriesId == seriesId && q.Lane == QueueLane.Download && Active.Contains(q.State), ct);
        var isNew = queue is null;
        if (queue is null)
        {
            queue = new DownloadQueue
            {
                SeriesId = seriesId, Kind = QueueKind.Download, Lane = QueueLane.Download, State = QueueState.Waiting,
                Title = series.Title, CreatedAt = clock.UtcNow, Position = await NextPositionAsync(db, ct),
            };
            db.Queues.Add(queue);
        }

        var queued = queue.Items.Where(i => i.State is QueueItemState.Waiting or QueueItemState.Running)
            .Select(i => i.ChapterVersionId).OfType<int>().ToHashSet();
        var sourceIds = versions.Select(v => v.SourceChapterId).ToList();
        var complete = force ? [] : (await db.LocalChapters
            .Where(c => c.State == LocalChapterState.Complete && (c.ChapterVersionId != null && versionIds.Contains(c.ChapterVersionId.Value)
                || c.SourceId == series.SourceId && c.SourceChapterId != null && sourceIds.Contains(c.SourceChapterId)))
            .Select(c => new ValueTuple<int?, string?>(c.ChapterVersionId, c.SourceChapterId)).ToListAsync(ct));
        // Unificación: un número que ya está completo en la base (lo trajera la fuente que fuera) no se vuelve a descargar.
        var groupBase = series.UnifiedIntoId ?? (await db.Series.AnyAsync(s => s.UnifiedIntoId == seriesId, ct) ? seriesId : null);
        var groupDone = force || groupBase is null ? [] : (await db.LocalChapters
            .Where(c => c.SeriesId == groupBase && c.State == LocalChapterState.Complete && c.ChapterNumber != null)
            .Select(c => c.ChapterNumber!).ToListAsync(ct)).ToHashSet();
        // Reglas de la serie: «solo desde el capítulo N» (forzar o reparar un capítulo concreto no las mira).
        var rules = force ? SeriesRules.None : SeriesRules.Parse(series.Rules);
        int added = 0, inQueue = 0, done = 0, skipped = 0;
        var order = queue.Items.Count == 0 ? 0 : queue.Items.Max(i => i.Order) + 1;
        foreach (var v in versions)
        {
            if (queued.Contains(v.Id)) { inQueue++; continue; }
            if (complete.Any(c => c.Item1 == v.Id || c.Item2 == v.SourceChapterId) || groupDone.Contains(v.Chapter!.Number)) { done++; continue; }
            if (!rules.Allows(v.Chapter.Number)) { skipped++; continue; }
            queue.Items.Add(new QueueItem
            {
                ChapterVersionId = v.Id, Order = order++, State = QueueItemState.Waiting, Force = force,
                Label = "Capítulo " + Label(v.Chapter!.Number), SourceId = series.SourceId, Url = v.Url,
            });
            added++;
        }

        if (added == 0 && isNew)
        {
            await tx.RollbackAsync(ct);
            return new EnqueueResult(0, 0, inQueue, done, false, skipped);
        }
        if (added > 0 && queue.State is QueueState.Done or QueueState.Failed) queue.State = QueueState.Waiting;
        await db.SaveChangesAsync(ct);
        var rulesNote = skipped > 0 ? $" (se saltan {Plural(skipped, "capítulo anterior", "capítulos anteriores")} al {rules.FromChapter}: reglas de la serie)" : "";
        db.QueueLog.Add(new QueueLogEntry { QueueId = queue.Id, At = clock.UtcNow, Level = LogLevelKind.Info, Message = (isNew
            ? $"Cola creada con {Plural(added, "capítulo", "capítulos")}"
            : $"Añadidos {Plural(added, "capítulo", "capítulos")} a la cola") + rulesNote });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        engine.Wake(structural: true);
        return new EnqueueResult(queue.Id, added, inQueue, done, isNew, skipped);
    }

    /// <summary>Un capítulo suelto (analizado en Añadir) sin ficha en la biblioteca: su propia cola.</summary>
    public async Task<EnqueueResult> EnqueueChapterAsync(string sourceId, string url, string title, string label, int? seriesId = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var queue = new DownloadQueue
        {
            SeriesId = seriesId, Kind = QueueKind.Download, Lane = QueueLane.Download, State = QueueState.Waiting, Title = title,
            CreatedAt = clock.UtcNow, Position = await NextPositionAsync(db, ct),
            Items = [new QueueItem { Label = label, SourceId = sourceId, Url = url, State = QueueItemState.Waiting }],
        };
        db.Queues.Add(queue);
        await db.SaveChangesAsync(ct);
        db.QueueLog.Add(new QueueLogEntry { QueueId = queue.Id, At = clock.UtcNow, Level = LogLevelKind.Info, Message = "Cola creada con 1 capítulo" });
        await db.SaveChangesAsync(ct);
        engine.Wake(structural: true);
        return new EnqueueResult(queue.Id, 1, 0, 0, true);
    }

    public Task PauseAsync(int queueId) => SetStateAsync(queueId, QueueState.Paused, [QueueState.Waiting, QueueState.Running],
        "Pausada. Las páginas completas se conservan.", LogLevelKind.Warning);

    public Task ResumeAsync(int queueId) => SetStateAsync(queueId, QueueState.Waiting, [QueueState.Paused, QueueState.Failed, QueueState.Cancelled],
        "Continúa: vuelve a la espera.", LogLevelKind.Info, resetFailed: true);

    public Task CancelAsync(int queueId) => SetStateAsync(queueId, QueueState.Cancelled, [QueueState.Waiting, QueueState.Running, QueueState.Paused],
        "Detenida por el usuario. Lo descargado se conserva.", LogLevelKind.Warning);

    public async Task PauseAllAsync()
    {
        foreach (var id in await IdsAsync(q => q.State == QueueState.Waiting || q.State == QueueState.Running)) await PauseAsync(id);
    }

    public async Task ResumeAllAsync()
    {
        foreach (var id in await IdsAsync(q => q.State == QueueState.Paused)) await ResumeAsync(id);
    }

    /// <summary>«Descargar primero» (al principio de la espera) o «Mover al final».</summary>
    public async Task MoveAsync(int queueId, bool first)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var q = await db.Queues.FirstOrDefaultAsync(x => x.Id == queueId);
        if (q is null) return;
        var lane = db.Queues.Where(x => x.Lane == q.Lane);
        q.Position = first ? (await lane.MinAsync(x => (long?)x.Position) ?? 0) - 1 : (await lane.MaxAsync(x => (long?)x.Position) ?? 0) + 1;
        await db.SaveChangesAsync();
        engine.Wake(structural: true);
    }

    /// <summary>Quita de la lista una cola terminada, con problemas o cancelada (no toca los archivos).</summary>
    public async Task RemoveAsync(int queueId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Queues.Where(q => q.Id == queueId && !Active.Contains(q.State)).ExecuteDeleteAsync();
        engine.Wake(structural: true);
    }

    public async Task<int> CleanFinishedAsync()
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var n = await db.Queues.Where(q => q.State == QueueState.Done || q.State == QueueState.Cancelled).ExecuteDeleteAsync();
        engine.Wake(structural: true);
        return n;
    }

    private async Task SetStateAsync(int queueId, QueueState state, QueueState[] from, string message, LogLevelKind level, bool resetFailed = false)
    {
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            var q = await db.Queues.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == queueId);
            if (q is null || !from.Contains(q.State)) return;
            q.State = state;
            if (state == QueueState.Waiting) q.LastError = null;
            if (state is QueueState.Cancelled) q.FinishedAt = clock.UtcNow;
            if (resetFailed)
            {
                // Reintentar: los capítulos con problemas vuelven a la espera (reanudan lo que tengan descargado).
                foreach (var i in q.Items.Where(i => i.State is QueueItemState.Failed or QueueItemState.Partial or QueueItemState.Cancelled))
                {
                    i.State = QueueItemState.Waiting;
                    i.Error = null;
                }
            }
            if (state is QueueState.Cancelled)
            {
                foreach (var i in q.Items.Where(i => i.State is QueueItemState.Waiting or QueueItemState.Running)) i.State = QueueItemState.Cancelled;
            }
            db.QueueLog.Add(new QueueLogEntry { QueueId = q.Id, At = clock.UtcNow, Level = level, Message = message });
            await db.SaveChangesAsync();
        }
        if (state is QueueState.Paused or QueueState.Cancelled) engine.Stop(queueId);
        engine.Wake(structural: true);
    }

    private async Task<List<int>> IdsAsync(System.Linq.Expressions.Expression<Func<DownloadQueue, bool>> filter)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Queues.Where(filter).Select(q => q.Id).ToListAsync();
    }

    private static async Task<long> NextPositionAsync(MangaDbContext db, CancellationToken ct) =>
        (await db.Queues.MaxAsync(q => (long?)q.Position, ct) ?? 0) + 1;

    private static string Label(string number) => ChapterNumber.TryParse(number, out var n) ? n.Padded() : number;

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
}
