using Koma.Contracts.Series;
using Koma.Core;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Series.Services;

/// <summary>
/// El reproductor de Koma (D-17) visto desde el módulo: qué abrir de un episodio, dónde se dejó y «Continuar viendo». Al
/// pasar el 90 % marca el episodio como visto por la vía de siempre (<see cref="TrackingService"/>, que no repite marcas)
/// y olvida la posición.
/// </summary>
public sealed class PlaybackPositionService(IDbContextFactory<SeriesDbContext> contextFactory, TrackingService tracking, PosterStore posters, IClock clock)
{
    public async Task<EpisodePlayback> GetPlaybackAsync(int episodeId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var episode = await db.Episodes.AsNoTracking().Include(e => e.Season).ThenInclude(s => s.Series).Include(e => e.Tracking)
                          .FirstOrDefaultAsync(e => e.Id == episodeId, ct)
                      ?? throw new CatalogValidationException("El episodio ya no existe.");
        var (_, path) = await PlaybackService.ResolveFileAsync(db, episodeId, ct);

        var t = episode.Tracking;
        return new EpisodePlayback(episode.Id, episode.Season.SeriesId, episode.Season.Series.Title,
            PlaybackRules.Code(episode.Season.Number, episode.Number), episode.Title, path,
            t?.WatchedAt is null ? t?.PositionSeconds : null, t?.DurationSeconds, t?.WatchedAt is not null,
            await NextAsync(db, episode, ct));
    }

    /// <summary>
    /// El siguiente de la serie: el número siguiente de la misma temporada o, si no hay, el primero de la temporada
    /// siguiente. Los especiales (temporada 0) solo siguen a otro especial.
    /// </summary>
    private static async Task<EpisodeLink?> NextAsync(SeriesDbContext db, Episode current, CancellationToken ct)
    {
        var season = current.Season.Number;
        var next = await db.Episodes.AsNoTracking().Include(e => e.Season)
            .Where(e => e.Season.SeriesId == current.Season.SeriesId && !e.IsOrphaned
                        && ((e.Season.Number == season && e.Number > current.Number) || (season > 0 && e.Season.Number > season)))
            .OrderBy(e => e.Season.Number).ThenBy(e => e.Number)
            .Select(e => new { e.Id, Season = e.Season.Number, e.Number, e.Title, HasFile = e.Files.Any() })
            .FirstOrDefaultAsync(ct);
        return next is null ? null : new EpisodeLink(next.Id, PlaybackRules.Code(next.Season, next.Number), next.Title, next.HasFile);
    }

    public async Task<PlaybackPositionResult> SaveAsync(PlaybackPosition position, CancellationToken ct = default)
    {
        if (position.DurationSeconds <= 0 || position.PositionSeconds < 0) return new PlaybackPositionResult(false);
        var seconds = Math.Min(position.PositionSeconds, position.DurationSeconds);

        if (PlaybackRules.IsWatched(seconds, position.DurationSeconds))
        {
            var marked = false;
            try
            {
                var change = await tracking.SetWatchedAsync([position.EpisodeId], true, WatchSource.Player, ct);
                marked = change.ChangedCount > 0;
            }
            catch (CatalogValidationException)
            {
                // Con fecha de emisión futura (fecha equivocada): no se marca, pero tampoco se queda a medias.
            }
            await StoreAsync(position.EpisodeId, null, position.DurationSeconds, ct);
            return new PlaybackPositionResult(marked);
        }

        await StoreAsync(position.EpisodeId, seconds, position.DurationSeconds, ct);
        return new PlaybackPositionResult(false);
    }

    private async Task StoreAsync(int episodeId, int? positionSeconds, int durationSeconds, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var t = await db.EpisodeTracking.FindAsync([episodeId], ct);
        if (t is null)
        {
            if (!await db.Episodes.AnyAsync(e => e.Id == episodeId, ct)) throw new CatalogValidationException("El episodio ya no existe.");
            t = db.EpisodeTracking.Add(new EpisodeTracking { EpisodeId = episodeId }).Entity;
        }
        t.PositionSeconds = positionSeconds;
        t.DurationSeconds = durationSeconds;
        t.PositionUpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.EpisodeTracking.AsNoTracking()
            .Where(t => t.PositionSeconds != null && t.WatchedAt == null && t.PositionUpdatedAt != null)
            .OrderByDescending(t => t.PositionUpdatedAt)
            .Select(t => new
            {
                t.EpisodeId, t.Episode.Season.SeriesId, SeriesTitle = t.Episode.Season.Series.Title, Season = t.Episode.Season.Number,
                t.Episode.Number, t.Episode.Title, Position = t.PositionSeconds!.Value, Duration = t.DurationSeconds ?? 0,
                UpdatedAt = t.PositionUpdatedAt!.Value, t.Episode.Season.Series.PosterPath, t.Episode.Season.Series.BackdropPath,
            })
            .Take(Math.Clamp(limit, 1, 200) * 4) // margen para quedarse con uno por serie
            .ToListAsync(ct);
        // Uno por serie: el último que se dejó a medias.
        return rows.GroupBy(r => r.SeriesId).Select(g => g.First()).Take(Math.Clamp(limit, 1, 200))
            .Select(r => new ContinueWatchingItem(r.EpisodeId, r.SeriesId, r.SeriesTitle, PlaybackRules.Code(r.Season, r.Number), r.Title,
                r.Position, r.Duration, r.UpdatedAt, posters.PathOf(r.PosterPath), posters.PathOf(r.BackdropPath)))
            .ToList();
    }
}
