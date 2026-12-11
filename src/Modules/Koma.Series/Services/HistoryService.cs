using Koma.Contracts.Series;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Series.Services;

/// <summary>Historial personal: marcas de visto (y desmarcado) y sesiones de reproducción.</summary>
public sealed class HistoryService(IDbContextFactory<SeriesDbContext> contextFactory)
{
    public const int MaxLimit = 5000;

    public async Task<IReadOnlyList<HistoryEntry>> GetAsync(HistoryFilter filter, CancellationToken ct = default)
    {
        var limit = Math.Clamp(filter.Limit, 1, MaxLimit);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var entries = new List<HistoryEntry>();

        if (filter.Kind is null or HistoryKind.Watched or HistoryKind.Unwatched)
        {
            var q = db.WatchEvents.AsNoTracking();
            if (filter.SeriesId is int sid) q = q.Where(w => w.Episode.Season.SeriesId == sid);
            if (filter.Kind == HistoryKind.Watched) q = q.Where(w => w.Kind == WatchEventKind.Watched);
            if (filter.Kind == HistoryKind.Unwatched) q = q.Where(w => w.Kind == WatchEventKind.Unwatched);
            entries.AddRange(await q.OrderByDescending(w => w.OccurredAt).Take(limit)
                .Select(w => new HistoryEntry(
                    w.Kind == WatchEventKind.Watched ? HistoryKind.Watched : HistoryKind.Unwatched,
                    w.OccurredAt, w.Episode.Season.SeriesId, w.Episode.Season.Series.Title, w.EpisodeId,
                    w.Episode.Season.Number, w.Episode.Number, w.Episode.Title, w.Source, null, null, null,
                    w.Episode.Tracking != null && w.Episode.Tracking.WatchedAt != null))
                .ToListAsync(ct));
        }

        if (filter.Kind is null or HistoryKind.Playback)
        {
            var q = db.PlaybackSessions.AsNoTracking();
            if (filter.SeriesId is int sid) q = q.Where(p => p.Episode.Season.SeriesId == sid);
            entries.AddRange(await q.OrderByDescending(p => p.StartedAt).Take(limit)
                .Select(p => new HistoryEntry(HistoryKind.Playback, p.StartedAt, p.Episode.Season.SeriesId, p.Episode.Season.Series.Title,
                    p.EpisodeId, p.Episode.Season.Number, p.Episode.Number, p.Episode.Title, null, p.Player, p.PlayerClosedAt,
                    p.MeasuredSeconds, p.Episode.Tracking != null && p.Episode.Tracking.WatchedAt != null))
                .ToListAsync(ct));
        }

        return entries.OrderByDescending(e => e.OccurredAt).Take(limit).ToList();
    }

    /// <summary>
    /// Borra el registro de cambios y las sesiones de reproducción. El estado de visto de cada episodio
    /// se conserva. Debe llamarse tras crear una copia de seguridad y con confirmación del usuario.
    /// </summary>
    public async Task<(int Events, int Sessions)> ClearAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var events = await db.WatchEvents.ExecuteDeleteAsync(ct);
        var sessions = await db.PlaybackSessions.ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return (events, sessions);
    }

    public async Task<HistorySummary> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return new HistorySummary(
            await db.WatchEvents.CountAsync(w => w.Kind == WatchEventKind.Watched, ct),
            await db.PlaybackSessions.CountAsync(ct),
            await db.PlaybackSessions.CountAsync(p => p.MeasuredSeconds != null, ct));
    }
}
