using Koma.Contracts.Series;
using Koma.Core;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Series.Services;

/// <summary>Seguimiento personal: vistos, estado, puntuación y notas. Nunca toca los metadatos.</summary>
public sealed class TrackingService(IDbContextFactory<SeriesDbContext> contextFactory, IClock clock)
{
    /// <summary>
    /// Marca o desmarca episodios de una misma serie. Los episodios con fecha de emisión futura no se
    /// pueden marcar. Si la serie estaba pendiente, al marcar el primer episodio pasa a «Siguiendo».
    /// </summary>
    public async Task<WatchChange> SetWatchedAsync(IReadOnlyCollection<int> episodeIds, bool watched, WatchSource source, CancellationToken ct = default)
    {
        if (episodeIds.Count == 0) throw new CatalogValidationException("No se indicó ningún episodio.");

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var episodes = await db.Episodes.Include(e => e.Tracking).Include(e => e.Season)
            .Where(e => episodeIds.Contains(e.Id)).ToListAsync(ct);
        if (episodes.Count == 0) throw new CatalogValidationException("Los episodios ya no existen.");
        var seriesId = episodes[0].Season.SeriesId;
        if (episodes.Any(e => e.Season.SeriesId != seriesId))
            throw new CatalogValidationException("Todos los episodios deben pertenecer a la misma serie.");

        var today = clock.Today;
        var now = clock.UtcNow;
        var targets = watched
            ? episodes.Where(e => e.Tracking?.WatchedAt is null && ProgressCalculator.IsAvailable(e.AirDate, today)).ToList()
            : episodes.Where(e => e.Tracking?.WatchedAt is not null).ToList();

        if (watched && targets.Count == 0 && episodes.All(e => !ProgressCalculator.IsAvailable(e.AirDate, today)))
            throw new CatalogValidationException(episodes.Count == 1
                ? "Este episodio todavía no se ha emitido según su fecha. Si la fecha es incorrecta, corrígela primero."
                : "Ninguno de estos episodios se ha emitido todavía según sus fechas.");

        var before = targets.Select(e => new EpisodeWatchState(e.Id, e.Tracking?.WatchedAt)).ToList();
        foreach (var e in targets)
        {
            e.Tracking ??= new EpisodeTracking { EpisodeId = e.Id };
            e.Tracking.WatchedAt = watched ? now : null;
            db.WatchEvents.Add(new WatchEvent { EpisodeId = e.Id, Kind = watched ? WatchEventKind.Watched : WatchEventKind.Unwatched, Source = source, OccurredAt = now });
        }
        var after = targets.Select(e => new EpisodeWatchState(e.Id, e.Tracking!.WatchedAt)).ToList();

        var tracking = await GetOrCreateTrackingAsync(db, seriesId, ct);
        var trackingBefore = Snapshot(tracking);
        if (watched && targets.Count > 0 && tracking.Status == PersonalStatus.Pending)
        {
            tracking.Status = PersonalStatus.Watching;
            tracking.StartedAt ??= today;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new WatchChange(seriesId, before, after, trackingBefore, Snapshot(tracking));
    }

    /// <summary>Toda una temporada: al marcar se saltan los episodios aún no emitidos y los ya vistos.</summary>
    public async Task<WatchChange> SetSeasonWatchedAsync(int seasonId, bool watched, CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            ids = await db.Episodes.Where(e => e.SeasonId == seasonId).Select(e => e.Id).ToListAsync(ct);
        if (ids.Count == 0) throw new CatalogValidationException("La temporada no tiene episodios.");
        return await SetWatchedAsync(ids, watched, WatchSource.Season, ct);
    }

    /// <summary>Revierte un cambio de <see cref="SetWatchedAsync"/>, restaurando fechas y estado anteriores.</summary>
    public async Task UndoAsync(WatchChange change, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.UtcNow;

        var ids = change.Before.Select(b => b.EpisodeId).ToList();
        var trackings = await db.EpisodeTracking.Where(t => ids.Contains(t.EpisodeId)).ToDictionaryAsync(t => t.EpisodeId, ct);
        foreach (var b in change.Before)
        {
            if (!trackings.TryGetValue(b.EpisodeId, out var t))
            {
                if (!await db.Episodes.AnyAsync(e => e.Id == b.EpisodeId, ct)) continue;
                t = db.EpisodeTracking.Add(new EpisodeTracking { EpisodeId = b.EpisodeId }).Entity;
            }
            if (t.WatchedAt == b.WatchedAt) continue;
            t.WatchedAt = b.WatchedAt;
            db.WatchEvents.Add(new WatchEvent
            {
                EpisodeId = b.EpisodeId,
                Kind = b.WatchedAt is null ? WatchEventKind.Unwatched : WatchEventKind.Watched,
                Source = WatchSource.Manual,
                OccurredAt = now,
            });
        }

        var tracking = await db.SeriesTracking.FindAsync([change.SeriesId], ct);
        if (tracking is not null)
        {
            tracking.Status = change.TrackingBefore.Status;
            tracking.StartedAt = change.TrackingBefore.StartedAt;
            tracking.FinishedAt = change.TrackingBefore.FinishedAt;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Cambia el estado personal. Devuelve el estado anterior para poder deshacerlo.</summary>
    public async Task<SeriesTrackingSnapshot> SetStatusAsync(int seriesId, PersonalStatus status, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(status)) throw new CatalogValidationException("Estado no válido.");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tracking = await GetOrCreateTrackingAsync(db, seriesId, ct);
        var before = Snapshot(tracking);
        var today = clock.Today;

        tracking.Status = status;
        if (status != PersonalStatus.Pending) tracking.StartedAt ??= today;
        tracking.FinishedAt = status == PersonalStatus.Completed ? tracking.FinishedAt ?? today : null;

        await db.SaveChangesAsync(ct);
        return before;
    }

    public async Task RestoreTrackingAsync(SeriesTrackingSnapshot snapshot, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tracking = await GetOrCreateTrackingAsync(db, snapshot.SeriesId, ct);
        tracking.Status = snapshot.Status;
        tracking.StartedAt = snapshot.StartedAt;
        tracking.FinishedAt = snapshot.FinishedAt;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetRatingAsync(int seriesId, int? rating, CancellationToken ct = default)
    {
        if (rating is { } r && (r < 1 || r > 10)) throw new CatalogValidationException("La puntuación debe estar entre 1 y 10.");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tracking = await GetOrCreateTrackingAsync(db, seriesId, ct);
        tracking.Rating = rating;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetSeriesNotesAsync(int seriesId, string notes, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tracking = await GetOrCreateTrackingAsync(db, seriesId, ct);
        tracking.Notes = LimitNotes(notes);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetEpisodeNotesAsync(int episodeId, string notes, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tracking = await db.EpisodeTracking.FindAsync([episodeId], ct);
        if (tracking is null)
        {
            if (!await db.Episodes.AnyAsync(e => e.Id == episodeId, ct)) throw new CatalogValidationException("El episodio ya no existe.");
            tracking = db.EpisodeTracking.Add(new EpisodeTracking { EpisodeId = episodeId }).Entity;
        }
        tracking.Notes = LimitNotes(notes);
        await db.SaveChangesAsync(ct);
    }

    private static string LimitNotes(string? notes)
    {
        notes = (notes ?? "").Trim();
        return notes.Length > 10_000 ? throw new CatalogValidationException("Las notas no pueden superar 10 000 caracteres.") : notes;
    }

    private static async Task<SeriesTracking> GetOrCreateTrackingAsync(SeriesDbContext db, int seriesId, CancellationToken ct)
    {
        var tracking = await db.SeriesTracking.FindAsync([seriesId], ct);
        if (tracking is not null) return tracking;
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) throw new CatalogValidationException("La serie ya no existe.");
        return db.SeriesTracking.Add(new SeriesTracking { SeriesId = seriesId, Status = PersonalStatus.Pending }).Entity;
    }

    private static SeriesTrackingSnapshot Snapshot(SeriesTracking t) => new(t.SeriesId, t.Status, t.StartedAt, t.FinishedAt);
}
