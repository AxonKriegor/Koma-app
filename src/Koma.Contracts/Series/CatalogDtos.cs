namespace Koma.Contracts.Series;

// Catálogo, ficha y seguimiento. Viajan por JSON-RPC: solo datos, sin lógica salvo
// propiedades calculadas (que se envían pero no se leen al recibir).

/// <summary>Metadatos editables de una serie.</summary>
public sealed record SeriesInput(
    string Title,
    string? OriginalTitle,
    int? FirstAirYear,
    int? LastAirYear,
    string? OriginCountry,
    string? OriginalLanguage,
    AirStatus AirStatus,
    int? DefaultRuntimeMinutes,
    IReadOnlyList<string> Genres,
    string? Overview);

/// <summary>Alta a mano: «8, 8, 6» episodios por temporada y, si se quiere, los títulos pegados línea a línea.</summary>
public sealed record NewSeriesRequest(
    SeriesInput Series,
    PersonalStatus Status,
    string SeasonSpec,
    string? EpisodeTitles);

public sealed record EpisodeBatchRequest(
    int SeriesId,
    int SeasonNumber,
    int EpisodeCount,
    string? EpisodeTitles,
    DateOnly? FirstAirDate,
    AirInterval Interval,
    int? RuntimeMinutes,
    bool OverwriteExisting);

public sealed record EpisodeBatchResult(int SeasonId, int Created, int Updated);

public sealed record EpisodeUpdate(int EpisodeId, string Title, DateOnly? AirDate, bool AirDateProvisional, int? RuntimeMinutes, string? Overview);

/// <summary>Estado mínimo de un episodio para calcular el progreso.</summary>
public sealed record EpisodeState(int Id, int Season, int Number, DateOnly? AirDate, DateTime? WatchedAt)
{
    public bool IsWatched => WatchedAt is not null;
}

/// <summary>Progreso personal sobre lo emitido (los episodios con fecha futura no cuentan para el porcentaje).</summary>
public sealed record ProgressSummary(
    int Total,
    int Available,
    int Watched,
    int Pending,
    int Upcoming,
    int Percent,
    EpisodeState? Next,
    EpisodeState? LastWatched)
{
    /// <summary>Hay episodios disponibles y todos están vistos.</summary>
    public bool IsComplete => Available > 0 && Pending == 0;
}

/// <param name="PosterFile">Nombre del archivo en la caché de carátulas (lo que guarda series.db).</param>
/// <param name="PosterPath">Ruta completa de esa carátula, para mostrarla (el shell la lee; nunca la escribe).</param>
/// <param name="IsAnime">Anime según sus metadatos (país JP y género de animación); el shell lo afina con el enlace de AniList.</param>
public sealed record SeriesCard(
    int Id,
    string Title,
    string? OriginalTitle,
    int? FirstAirYear,
    int? LastAirYear,
    AirStatus AirStatus,
    IReadOnlyList<string> Genres,
    PersonalStatus Status,
    int? Rating,
    int SeasonCount,
    ProgressSummary Progress,
    string? PosterFile,
    DateTime AddedAt,
    DateTime? LastWatchedAt,
    int LocalEpisodes = 0,
    string? PosterPath = null,
    bool IsAnime = false,
    int? TmdbId = null);

/// <summary>Archivo principal de un episodio, para la ficha.</summary>
public sealed record EpisodeFileInfo(int FileId, string FullPath, string FileName, long SizeBytes, string Extension, string? Quality, FileStatus Status, int TotalFiles);

/// <param name="IsAired">Emitido según su fecha (o sin fecha): solo estos se pueden marcar como vistos.</param>
/// <param name="PositionSeconds">Dónde se dejó en el reproductor de Koma (sin ver todavía), o null.</param>
/// <param name="DurationSeconds">Duración medida por el reproductor, o null.</param>
public sealed record EpisodeDetail(
    int Id,
    int Season,
    int Number,
    string Title,
    string? Overview,
    DateOnly? AirDate,
    bool AirDateProvisional,
    int? RuntimeMinutes,
    DateTime? WatchedAt,
    string Notes,
    EpisodeFileInfo? File = null,
    bool IsAired = true,
    bool IsOrphaned = false,
    int? PositionSeconds = null,
    int? DurationSeconds = null);

public sealed record SeasonDetail(int Id, int Number, string? Name, IReadOnlyList<EpisodeDetail> Episodes);

public sealed record SeriesDetail(
    int Id,
    string Title,
    string? OriginalTitle,
    string? Overview,
    int? FirstAirYear,
    int? LastAirYear,
    string? OriginCountry,
    string? OriginalLanguage,
    AirStatus AirStatus,
    int? DefaultRuntimeMinutes,
    IReadOnlyList<string> Genres,
    SeriesSource Source,
    int? TmdbId,
    string? PosterFile,
    DateTime AddedAt,
    PersonalStatus Status,
    int? Rating,
    DateOnly? StartedAt,
    DateOnly? FinishedAt,
    string Notes,
    IReadOnlyList<SeasonDetail> Seasons,
    DateTime? MetadataUpdatedAt = null,
    string? BackdropFile = null,
    string? PosterPath = null,
    string? BackdropPath = null,
    bool IsAnime = false,
    IReadOnlyList<string>? LockedFields = null)
{
    public SeriesInput ToInput() => new(Title, OriginalTitle, FirstAirYear, LastAirYear, OriginCountry, OriginalLanguage,
        AirStatus, DefaultRuntimeMinutes, Genres, Overview);
}

public sealed record SearchHit(int SeriesId, int? EpisodeId, string SeriesTitle, string? Subtitle, int? Season, int? Episode, string? EpisodeTitle);

// ---------- Seguimiento ----------

public sealed record EpisodeWatchState(int EpisodeId, DateTime? WatchedAt);

public sealed record SeriesTrackingSnapshot(int SeriesId, PersonalStatus Status, DateOnly? StartedAt, DateOnly? FinishedAt);

/// <summary>Cambio de estado de visto, con lo necesario para deshacerlo (se devuelve tal cual a <c>UndoWatchAsync</c>).</summary>
public sealed record WatchChange(
    int SeriesId,
    IReadOnlyList<EpisodeWatchState> Before,
    IReadOnlyList<EpisodeWatchState> After,
    SeriesTrackingSnapshot TrackingBefore,
    SeriesTrackingSnapshot TrackingAfter)
{
    public int ChangedCount => After.Count;
}
