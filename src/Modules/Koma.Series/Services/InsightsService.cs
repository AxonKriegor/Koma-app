using Koma.Contracts.Series;
using Koma.Core;
using Koma.Series.Catalog;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Series.Services;

/// <summary>
/// Datos de Inicio, Estadísticas y Calendario, siempre calculados desde la base de datos. Ninguna cifra es
/// fija ni inventada; las fechas de emisión son las registradas (a mano, desde TMDB o desde AniList).
/// </summary>
public sealed class InsightsService(IDbContextFactory<SeriesDbContext> contextFactory, PosterStore posters, IClock clock)
{
    /// <summary>Rango máximo del calendario (un año): evita pedir siglos por error.</summary>
    public const int MaxCalendarDays = 400;

    private sealed record EpisodeRow(int Id, int SeriesId, string SeriesTitle, string? Poster, PersonalStatus Status, AirStatus AirStatus,
        int Season, int Number, string Title, DateOnly? AirDate, bool Provisional, int? Runtime, int? DefaultRuntime, DateTime? WatchedAt, bool HasFile,
        string? Country);

    private static async Task<List<EpisodeRow>> LoadEpisodesAsync(SeriesDbContext db, CancellationToken ct) =>
        await db.Episodes.AsNoTracking()
            .Select(e => new EpisodeRow(e.Id, e.Season.SeriesId, e.Season.Series.Title, e.Season.Series.PosterPath,
                e.Season.Series.Tracking != null ? e.Season.Series.Tracking.Status : PersonalStatus.Pending, e.Season.Series.AirStatus,
                e.Season.Number, e.Number, e.Title, e.AirDate, e.AirDateProvisional, e.RuntimeMinutes, e.Season.Series.DefaultRuntimeMinutes,
                e.Tracking != null ? e.Tracking.WatchedAt : null,
                e.Files.Any(f => f.IsPrimary && f.MediaFile.Status == FileStatus.Present),
                e.Season.Series.OriginCountry))
            .ToListAsync(ct);

    private static async Task<ILookup<int, string>> GenresAsync(SeriesDbContext db, CancellationToken ct) =>
        (await db.SeriesGenres.AsNoTracking().Select(g => new { g.SeriesId, g.Genre.Name }).ToListAsync(ct))
            .ToLookup(g => g.SeriesId, g => g.Name);

    private EpisodeItem Item(EpisodeRow e, ILookup<int, string>? genres = null) =>
        new(e.SeriesId, e.SeriesTitle, e.Poster, e.Id, e.Season, e.Number, e.Title, e.AirDate, e.Provisional, e.WatchedAt, e.HasFile,
            posters.PathOf(e.Poster), genres is not null && AnimeRules.IsAnime(e.Country, genres[e.SeriesId]));

    private static DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(utc.ToLocalTime());

    // ===================== Inicio =====================

    public async Task<DashboardData> GetDashboardAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var today = clock.Today;
        var episodes = await LoadEpisodesAsync(db, ct);
        var genres = await GenresAsync(db, ct);
        var series = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.FirstAirYear, s.PosterPath, s.AddedAt, Status = s.Tracking != null ? s.Tracking.Status : PersonalStatus.Pending })
            .ToListAsync(ct);

        int Count(PersonalStatus st) => series.Count(s => s.Status == st);
        var regular = episodes.Where(e => e.Season > 0).ToList();
        var seasonsCompleted = regular.GroupBy(e => (e.SeriesId, e.Season))
            .Count(g => ProgressCalculator.Calculate(g.Select(ToState), today).IsComplete);
        var watched = episodes.Where(e => e.WatchedAt is not null).ToList();
        var pending = regular.Count(e => e.WatchedAt is null && ProgressCalculator.IsAvailable(e.AirDate, today) && e.Status != PersonalStatus.Dropped);
        var measured = await db.PlaybackSessions.Where(p => p.MeasuredSeconds != null).SumAsync(p => (int?)p.MeasuredSeconds, ct) ?? 0;

        var kpis = new DashboardKpis(series.Count, Count(PersonalStatus.Watching), Count(PersonalStatus.Completed), Count(PersonalStatus.Paused),
            Count(PersonalStatus.Dropped), Count(PersonalStatus.Pending), seasonsCompleted, watched.Count, pending,
            watched.Sum(e => e.Runtime ?? e.DefaultRuntime ?? 0), measured / 60, watched.Count(e => (e.Runtime ?? e.DefaultRuntime) is null));

        // Continuar viendo: series en seguimiento con un siguiente episodio disponible, por actividad reciente.
        var continueItems = regular.Where(e => e.Status == PersonalStatus.Watching).GroupBy(e => e.SeriesId)
            .Select(g =>
            {
                var p = ProgressCalculator.Calculate(g.Select(ToState), today);
                if (p.Next is null) return null;
                var next = g.First(e => e.Id == p.Next.Id);
                return new ContinueItem(g.Key, next.SeriesTitle, next.Poster, p.Percent, p.Watched, p.Available, next.Id, next.Season, next.Number,
                    next.Title, next.HasFile, g.Max(e => e.WatchedAt), posters.PathOf(next.Poster));
            })
            .Where(c => c is not null).Cast<ContinueItem>()
            .OrderByDescending(c => c.LastWatchedAt ?? DateTime.MinValue).Take(6).ToList();

        var upcoming = episodes.Where(e => e.AirDate is { } d && d >= today && e.WatchedAt is null && e.Status != PersonalStatus.Dropped)
            .OrderBy(e => e.AirDate).ThenBy(e => e.SeriesTitle).Take(6).Select(e => Item(e, genres)).ToList();
        var recent = watched.OrderByDescending(e => e.WatchedAt).Take(6).Select(e => Item(e, genres)).ToList();
        var added = series.OrderByDescending(s => s.AddedAt).Take(8)
            .Select(s => new AddedItem(s.Id, s.Title, s.FirstAirYear, s.PosterPath, s.AddedAt, posters.PathOf(s.PosterPath))).ToList();

        var withFile = regular.Where(e => e.HasFile).ToList();
        var pendingFiles = await db.MediaFiles.CountAsync(f => f.Status == FileStatus.Present && f.Association == null && f.ReviewState != ReviewState.None, ct);
        var library = new LibraryCounts(withFile.Count, withFile.Count(e => e.WatchedAt is null && e.Status != PersonalStatus.Dropped), pendingFiles,
            regular.Count(e => !e.HasFile && e.WatchedAt is null && ProgressCalculator.IsAvailable(e.AirDate, today)
                               && e.Status is PersonalStatus.Watching or PersonalStatus.Pending or PersonalStatus.Paused));

        var from = new DateOnly(today.Year, today.Month, 1).AddMonths(-5);
        var months = StatisticsCalculator.Compute(ToRecords(watched), [], [], from, today).Months;

        return new DashboardData(kpis, continueItems, upcoming, recent, added, library, months);
    }

    // ===================== Estadísticas =====================

    /// <param name="months">Meses hacia atrás desde hoy, o null para todo el historial.</param>
    public async Task<StatisticsData> GetStatisticsAsync(int? months, CancellationToken ct = default)
    {
        if (months is < 1 or > 1200) throw new CatalogValidationException("El periodo debe estar entre 1 y 1200 meses.");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var today = clock.Today;
        var episodes = await LoadEpisodesAsync(db, ct);
        var genres = await GenresAsync(db, ct);
        var watched = episodes.Where(e => e.WatchedAt is not null).ToList();
        var records = watched.Select(e => new WatchedRecord(e.Id, e.SeriesId, e.SeriesTitle, genres[e.SeriesId].ToList(),
            LocalDate(e.WatchedAt!.Value), e.Runtime ?? e.DefaultRuntime)).ToList();

        var sessions = (await db.PlaybackSessions.AsNoTracking().Select(p => new { p.StartedAt, p.MeasuredSeconds }).ToListAsync(ct))
            .Select(p => new SessionRecord(LocalDate(p.StartedAt), p.MeasuredSeconds / 60)).ToList();
        var finished = await db.SeriesTracking.AsNoTracking().Where(t => t.FinishedAt != null)
            .Select(t => new SeriesFinishedRecord(t.SeriesId, t.Series.Title, t.FinishedAt!.Value)).ToListAsync(ct);

        var from = months is int m
            ? new DateOnly(today.Year, today.Month, 1).AddMonths(-(m - 1))
            : records.Count == 0 ? new DateOnly(today.Year, today.Month, 1) : new DateOnly(records.Min(r => r.WatchedOn).Year, records.Min(r => r.WatchedOn).Month, 1);
        if (from > today) from = new DateOnly(today.Year, today.Month, 1);

        var result = StatisticsCalculator.Compute(records, sessions, finished, from, today);

        var progress = episodes.Where(e => e.Season > 0 && e.Status is PersonalStatus.Watching or PersonalStatus.Paused)
            .GroupBy(e => (e.SeriesId, e.SeriesTitle))
            .Select(g => new SeasonProgressItem(g.Key.SeriesId, g.Key.SeriesTitle, g.GroupBy(e => e.Season).OrderBy(s => s.Key).Select(s =>
            {
                var p = ProgressCalculator.Calculate(s.Select(ToState), today);
                return new SeasonPercent(s.Key, p.Percent, p.Watched, p.Available);
            }).ToList()))
            .OrderBy(s => s.SeriesTitle, StringComparer.CurrentCultureIgnoreCase).ToList();

        return new StatisticsData(result, progress);
    }

    // ===================== Calendario =====================

    public async Task<CalendarData> GetCalendarAsync(DateOnly from, DateOnly to, int? seriesId, CancellationToken ct = default)
    {
        if (to < from) throw new CatalogValidationException("El final del periodo no puede ser anterior al inicio.");
        if (to.DayNumber - from.DayNumber > MaxCalendarDays) throw new CatalogValidationException($"El calendario abarca como mucho {MaxCalendarDays} días.");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var today = clock.Today;
        var genres = await GenresAsync(db, ct);
        var episodes = (await LoadEpisodesAsync(db, ct)).Where(e => seriesId is null || e.SeriesId == seriesId).ToList();

        var inRange = episodes.Where(e => e.AirDate is { } d && d >= from && d <= to)
            .OrderBy(e => e.AirDate).ThenBy(e => e.SeriesTitle).ThenBy(e => e.Season).ThenBy(e => e.Number).Select(e => Item(e, genres)).ToList();
        var next = episodes.Where(e => e.AirDate is { } d && d >= today && d <= today.AddDays(14) && e.Status != PersonalStatus.Dropped)
            .OrderBy(e => e.AirDate).ThenBy(e => e.SeriesTitle).Select(e => Item(e, genres)).ToList();
        // Sin fecha: solo de series en emisión (en las registradas a mano sin fechas no aportaría nada).
        var undated = episodes.Where(e => e.AirDate is null && e.WatchedAt is null && e.AirStatus == AirStatus.Airing && e.Status != PersonalStatus.Dropped)
            .OrderBy(e => e.SeriesTitle).ThenBy(e => e.Season).ThenBy(e => e.Number).Take(30).Select(e => Item(e, genres)).ToList();

        return new CalendarData(from, to, inRange, next, undated);
    }

    private static EpisodeState ToState(EpisodeRow e) => new(e.Id, e.Season, e.Number, e.AirDate, e.WatchedAt);

    private static List<WatchedRecord> ToRecords(IEnumerable<EpisodeRow> watched) =>
        watched.Select(e => new WatchedRecord(e.Id, e.SeriesId, e.SeriesTitle, [], LocalDate(e.WatchedAt!.Value), e.Runtime ?? e.DefaultRuntime)).ToList();
}
