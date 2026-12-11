namespace Koma.Contracts.Series;

// Inicio, estadísticas, calendario e historial.

public sealed record MonthPoint(int Year, int Month, int Episodes, int EstimatedMinutes, int MeasuredMinutes, int CumulativeEpisodes);

public sealed record RankedValue(string Label, int Minutes, int Episodes);

public sealed record DayActivity(DateOnly Day, int Episodes);

public sealed record SeriesFinishedRecord(int SeriesId, string Title, DateOnly FinishedOn);

/// <summary>
/// Estadísticas de un periodo. El tiempo <b>estimado</b> suma la duración conocida de cada episodio visto; el
/// <b>medido</b> solo sale de sesiones en las que el reproductor informó la duración (con el reproductor externo, nunca).
/// </summary>
public sealed record StatisticsResult(
    DateOnly From,
    DateOnly To,
    int Episodes,
    int EstimatedMinutes,
    int MeasuredMinutes,
    int EpisodesWithoutRuntime,
    int Sessions,
    int SessionsWithMeasuredTime,
    double EpisodesPerDay,
    double EpisodesPerWeek,
    IReadOnlyList<SeriesFinishedRecord> SeriesFinished,
    IReadOnlyList<MonthPoint> Months,
    IReadOnlyList<RankedValue> TopSeries,
    IReadOnlyList<RankedValue> Genres,
    IReadOnlyList<DayActivity> Daily)
{
    /// <summary>Hay episodios sin duración o sesiones sin tiempo medido: las cifras de tiempo son parciales.</summary>
    public bool IsTimeIncomplete => EpisodesWithoutRuntime > 0 || SessionsWithMeasuredTime < Sessions;
}

public sealed record SeasonPercent(int Season, int Percent, int Watched, int Available);

public sealed record SeasonProgressItem(int SeriesId, string SeriesTitle, IReadOnlyList<SeasonPercent> Seasons);

public sealed record StatisticsData(StatisticsResult Result, IReadOnlyList<SeasonProgressItem> SeasonProgress);

public sealed record DashboardKpis(
    int TotalSeries, int Watching, int Completed, int Paused, int Dropped, int Pending,
    int SeasonsCompleted, int EpisodesWatched, int EpisodesPending, int EstimatedMinutes, int MeasuredMinutes, int EpisodesWithoutRuntime);

public sealed record ContinueItem(int SeriesId, string SeriesTitle, string? PosterFile, int Percent, int Watched, int Available,
    int EpisodeId, int Season, int Number, string EpisodeTitle, bool HasFile, DateTime? LastWatchedAt, string? PosterPath = null);

public sealed record EpisodeItem(int SeriesId, string SeriesTitle, string? PosterFile, int EpisodeId, int Season, int Number, string EpisodeTitle,
    DateOnly? AirDate, bool AirDateProvisional, DateTime? WatchedAt, bool HasFile, string? PosterPath = null, bool IsAnime = false);

public sealed record AddedItem(int SeriesId, string Title, int? Year, string? PosterFile, DateTime AddedAt, string? PosterPath = null);

public sealed record LibraryCounts(int EpisodesWithFile, int UnwatchedWithFile, int PendingFiles, int AvailableWithoutFile);

/// <summary>«Continuar viendo», próximos, recientes y cifras para Inicio.</summary>
public sealed record DashboardData(
    DashboardKpis Kpis,
    IReadOnlyList<ContinueItem> Continue,
    IReadOnlyList<EpisodeItem> Upcoming,
    IReadOnlyList<EpisodeItem> RecentlyWatched,
    IReadOnlyList<AddedItem> RecentlyAdded,
    LibraryCounts Library,
    IReadOnlyList<MonthPoint> LastMonths);

/// <summary>Episodios con fecha en el rango, los de los próximos 14 días y los sin fecha de series en emisión.</summary>
public sealed record CalendarData(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<EpisodeItem> Episodes,
    IReadOnlyList<EpisodeItem> NextDays,
    IReadOnlyList<EpisodeItem> Undated);

// ---------- Historial ----------

public sealed record HistoryEntry(
    HistoryKind Kind,
    DateTime OccurredAt,
    int SeriesId,
    string SeriesTitle,
    int EpisodeId,
    int Season,
    int Number,
    string EpisodeTitle,
    WatchSource? Source,
    string? Player,
    DateTime? PlayerClosedAt,
    int? MeasuredSeconds,
    bool IsCurrentlyWatched);

public sealed record HistoryFilter(int? SeriesId = null, HistoryKind? Kind = null, int Limit = 300);

public sealed record HistorySummary(int WatchedEvents, int Sessions, int SessionsWithMeasuredTime);

/// <param name="BackupFile">Copia de series.db hecha antes de borrar (nombre del archivo en la carpeta de copias).</param>
public sealed record HistoryClearResult(int Events, int Sessions, string? BackupFile);
