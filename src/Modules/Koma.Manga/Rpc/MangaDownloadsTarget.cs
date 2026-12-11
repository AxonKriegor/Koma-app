using Koma.Contracts.Manga;
using Koma.Core.Naming;
using Koma.Manga.Domain;
using Koma.Manga.Downloads;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;
using Koma.Manga.Services;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Rpc;

/// <summary>Atiende <see cref="IMangaDownloadsService"/>: colas en dos carriles, carril de disco, historial y ajustes.</summary>
internal sealed class MangaDownloadsTarget(
    IDbContextFactory<MangaDbContext> contextFactory,
    DownloadEngine engine,
    QueueService queues,
    ReadyService ready,
    DiskJobsService diskJobs,
    LibraryQueries queries,
    AnalysisService analysis,
    DownloadSettingsService downloadSettings,
    NetworkSettingsService networkSettings) : IMangaDownloadsService
{
    // ===================== Colas =====================

    public async Task<MangaDownloadsState> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        var rows = await queries.QueuesAsync(cancellationToken);
        return new MangaDownloadsState(
            rows.Select(q => new MangaQueueDto(q.Id, q.SeriesId, q.Title, q.SourceId, q.Kind.To<MangaQueueKind>(), q.Lane.To<MangaQueueLane>(),
                q.State.To<MangaQueueState>(), q.Position, q.CreatedAt, q.FinishedAt, q.LastError, q.Total, q.Done, q.Problems, q.IsAdult)).ToList(),
            engine.Live.Select(ToDto).ToList(), engine.Hold is { } h ? new MangaHoldDto(h.Reason, h.Schedule) : null, engine.IgnoringSchedule,
            engine.TotalSpeed, engine.SpeedLimitBps);
    }

    internal static MangaLiveProgress ToDto(LiveProgress p) => new(p.QueueId, p.CurrentLabel, p.PagesDone, p.PagesTotal, p.Bytes, p.SpeedBps, p.At, p.IsMove);

    public async Task<MangaQueueDetail?> GetQueueDetailAsync(int queueId, CancellationToken cancellationToken = default)
    {
        var (items, log) = await queries.QueueDetailAsync(queueId, cancellationToken);
        return new MangaQueueDetail(queueId,
            items.Select(i => new MangaQueueItemDto(i.Id, i.Label, i.State.To<MangaQueueItemState>(), i.PagesDone, i.PagesTotal, i.Error)).ToList(),
            log.Select(l => new MangaQueueLogDto(l.At, l.Level.To<MangaLogLevel>(), l.Message)).ToList());
    }

    public async Task<MangaEnqueueResult> EnqueueAsync(int seriesId, IReadOnlyList<int> versionIds, bool force = false, CancellationToken cancellationToken = default) =>
        (await queues.EnqueueAsync(seriesId, [.. versionIds], force, cancellationToken)).ToDto();

    public async Task<MangaEnqueueResult> EnqueueMissingAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        List<int> versionIds;
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, cancellationToken)
                ?? throw new ArgumentException("La serie ya no está en la biblioteca.");
            var preferred = series.PreferredGroup ?? downloadSettings.Current.PreferredGroup;
            var chapters = await db.Chapters.AsNoTracking().Include(c => c.Versions).Where(c => c.SeriesId == seriesId).ToListAsync(cancellationToken);
            var complete = (await db.LocalChapters.AsNoTracking().Where(l => l.SeriesId == seriesId && l.State == LocalChapterState.Complete)
                .Select(l => l.ChapterNumber).ToListAsync(cancellationToken)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            versionIds = chapters.Where(c => !complete.Contains(c.Number)).OrderBy(c => c.SortKey).Select(c =>
            {
                var available = c.Versions.Where(v => !v.IsUnavailable).OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).ToList();
                return ((string.IsNullOrWhiteSpace(preferred) ? null
                        : available.FirstOrDefault(v => v.GroupName?.Contains(preferred.Trim(), StringComparison.CurrentCultureIgnoreCase) == true))
                    ?? available.FirstOrDefault())?.Id;
            }).OfType<int>().ToList();
        }
        if (versionIds.Count == 0) return new MangaEnqueueResult(0, 0, 0, 0, false, 0);
        return (await queues.EnqueueAsync(seriesId, versionIds, ct: cancellationToken)).ToDto();
    }

    public async Task<MangaEnqueueResult> EnqueueChapterUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        var result = await analysis.AnalyzeAsync(url, cancellationToken);
        if (result is AnalysisError e) throw new InvalidOperationException(e.Message);
        if (result is not ChapterAnalysis c) throw new InvalidOperationException("Esa URL es de una ficha: añádela a la Biblioteca y elige los capítulos.");
        var label = "Capítulo " + (ChapterNumber.TryParse(c.Chapter.ChapterNumber, out var n) ? n.Padded() : c.Chapter.ChapterNumber ?? "?");
        var r = await queues.EnqueueChapterAsync(c.Source.Descriptor.Id, c.Chapter.SourceUrl, c.Chapter.MangaTitle ?? label, label, c.ExistingSeriesId, cancellationToken);
        return r.ToDto();
    }

    public Task PauseQueueAsync(int queueId, CancellationToken cancellationToken = default) => queues.PauseAsync(queueId);

    public Task ResumeQueueAsync(int queueId, CancellationToken cancellationToken = default) => queues.ResumeAsync(queueId);

    public Task CancelQueueAsync(int queueId, CancellationToken cancellationToken = default) => queues.CancelAsync(queueId);

    public Task PauseAllQueuesAsync(CancellationToken cancellationToken = default) => queues.PauseAllAsync();

    public Task ResumeAllQueuesAsync(CancellationToken cancellationToken = default) => queues.ResumeAllAsync();

    public Task MoveQueueAsync(int queueId, bool first, CancellationToken cancellationToken = default) => queues.MoveAsync(queueId, first);

    public Task RemoveQueueAsync(int queueId, CancellationToken cancellationToken = default) => queues.RemoveAsync(queueId);

    public Task<int> CleanFinishedQueuesAsync(CancellationToken cancellationToken = default) => queues.CleanFinishedAsync();

    public Task RunNowAnywayAsync(CancellationToken cancellationToken = default)
    {
        engine.RunNowAnyway();
        return Task.CompletedTask;
    }

    // ===================== Carril de disco =====================

    public async Task<MangaDiskJobResult> MoveToReadyAsync(int seriesId, IReadOnlyList<int>? localChapterIds = null, CancellationToken cancellationToken = default)
    {
        if (ready.Problem() is { } problem) throw new InvalidOperationException(problem);
        var r = localChapterIds is { Count: > 0 }
            ? await ready.MoveChaptersToReadyAsync(seriesId, [.. localChapterIds], cancellationToken)
            : await ready.MoveToReadyAsync(seriesId, cancellationToken);
        return r.ToDto();
    }

    public async Task<MangaDiskJobResult> ReturnFromReadyAsync(int seriesId, CancellationToken cancellationToken = default) =>
        (await ready.ReturnAsync(seriesId, cancellationToken)).ToDto();

    public async Task<MangaDiskJobResult> ExportAsync(int seriesId, IReadOnlyList<int>? localChapterIds = null, CancellationToken cancellationToken = default) =>
        (await diskJobs.ExportAsync(seriesId, localChapterIds is { Count: > 0 } ? [.. localChapterIds] : null, cancellationToken)).ToDto();

    public async Task<IReadOnlyList<MangaDiskJobResult>> ConvertFoldersAsync(int? seriesId, CancellationToken cancellationToken = default) =>
        (await diskJobs.ConvertAsync(seriesId, cancellationToken)).Select(r => r.ToDto()).ToList();

    public async Task<IReadOnlyList<MangaDiskJobResult>> OptimizeAsync(int? seriesId, CancellationToken cancellationToken = default) =>
        (await diskJobs.OptimizeAsync(seriesId, cancellationToken)).Select(r => r.ToDto()).ToList();

    // ===================== Historial =====================

    public async Task<MangaPage<MangaHistoryDto>> GetHistoryAsync(MangaHistoryQuery query, CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var q = db.DownloadHistory.AsNoTracking();
        if (query.Status is { } st) q = q.Where(h => h.Status == st.To<DownloadStatus>());
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var s = query.Search.Trim();
            q = q.Where(h => (h.MangaTitle != null && EF.Functions.Like(h.MangaTitle, "%" + s + "%")) || (h.ChapterNumber != null && h.ChapterNumber == s));
        }
        var total = await q.CountAsync(cancellationToken);
        var offset = Math.Max(0, query.Offset);
        var rows = await q.OrderByDescending(h => h.StartedAt).ThenByDescending(h => h.Id).Skip(offset).Take(Math.Clamp(query.Count, 0, 2000)).ToListAsync(cancellationToken);
        return new MangaPage<MangaHistoryDto>(rows.Select(h => new MangaHistoryDto(h.Id, h.SeriesId, h.SourceId, h.Url, h.MangaTitle, h.ChapterNumber,
            h.ChapterTitle, h.GroupName, h.PageCount, h.PagesOk, h.PagesFailed, h.Bytes, h.Path, h.Status.To<MangaDownloadStatus>(), h.Error, h.StartedAt,
            h.CompletedAt)).ToList(), total, offset);
    }

    public async Task<IReadOnlyDictionary<MangaDownloadStatus, int>> GetHistoryCountsAsync(CancellationToken cancellationToken = default) =>
        (await queries.HistoryCountsAsync(cancellationToken)).ToDictionary(kv => kv.Key.To<MangaDownloadStatus>(), kv => kv.Value);

    public Task DeleteHistoryAsync(int id, CancellationToken cancellationToken = default) => queries.DeleteHistoryAsync(id, cancellationToken);

    // ===================== Ajustes =====================

    public Task<MangaDownloadSettings> GetDownloadSettingsAsync(CancellationToken cancellationToken = default)
    {
        var s = downloadSettings.Current;
        return Task.FromResult(new MangaDownloadSettings(s.Format, s.FolderPattern, s.ChapterPadding, s.MaxParallelQueues, s.PagesAtOnce, s.VerifyExisting,
            s.OverwriteFiles, s.MinImageBytes, s.PreferredGroup, s.SaveHistory, s.MinFreeGb, s.ScheduleEnabled,
            s.Schedule.Select(w => new MangaScheduleWindow(w.Days, w.From, w.To, w.LimitKBps)).ToList(), s.SpeedLimitKBps, s.OptimizeQuality, s.ExportWebpToJpg));
    }

    public async Task<MangaSaveResult> SaveDownloadSettingsAsync(MangaDownloadSettings s, CancellationToken cancellationToken = default) =>
        Mapping.Saved(await downloadSettings.SaveAsync(downloadSettings.Current with
        {
            Format = s.Format, FolderPattern = s.FolderPattern, ChapterPadding = s.ChapterPadding, MaxParallelQueues = s.MaxParallelQueues,
            PagesAtOnce = s.PagesAtOnce, VerifyExisting = s.VerifyExisting, OverwriteFiles = s.OverwriteFiles, MinImageBytes = s.MinImageBytes,
            PreferredGroup = s.PreferredGroup ?? "", SaveHistory = s.SaveHistory, MinFreeGb = s.MinFreeGb, ScheduleEnabled = s.ScheduleEnabled,
            Schedule = [.. (s.Schedule ?? []).Select(w => new ScheduleWindow { Days = w.Days, From = w.From, To = w.To, LimitKBps = w.LimitKBps })],
            SpeedLimitKBps = s.SpeedLimitKBps, OptimizeQuality = s.OptimizeQuality, ExportWebpToJpg = s.ExportWebpToJpg,
        }, cancellationToken));

    public Task<MangaNetworkSettings> GetNetworkSettingsAsync(CancellationToken cancellationToken = default)
    {
        var n = networkSettings.Current;
        return Task.FromResult(new MangaNetworkSettings(n.RequestsPerSecond, n.DelayBetweenMs, n.MaxRetries, n.RetryBackoffMs, n.TimeoutSeconds,
            n.ConnectTimeoutSeconds, n.UserAgent, n.AcceptLanguage, n.CacheSeconds));
    }

    public async Task<MangaSaveResult> SaveNetworkSettingsAsync(MangaNetworkSettings n, CancellationToken cancellationToken = default) =>
        Mapping.Saved(await networkSettings.SaveAsync(new NetworkSettings(n.RequestsPerSecond, n.DelayBetweenMs, n.MaxRetries, n.RetryBackoffMs,
            n.TimeoutSeconds, n.ConnectTimeoutSeconds, n.UserAgent, n.AcceptLanguage, n.CacheSeconds), cancellationToken));
}
