namespace Koma.Contracts.Series;

// TMDB (series), AniList (anime), reproductor externo e identificadores externos.

/// <summary>
/// Una fila para la tabla <c>ExternalIds</c> de core.db: <c>("series", 12, "anilist", "101922")</c>. El módulo Series no
/// escribe core.db (la escribe el shell): devuelve este dato en los resultados y el shell lo guarda.
/// </summary>
public sealed record ExternalIdRecord(string Module, long LocalId, string Provider, string ExternalId)
{
    public static ExternalIdRecord AniList(int seriesId, int aniListId) =>
        new(SeriesModule.ExternalIdModule, seriesId, SeriesModule.AniListProvider, aniListId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static ExternalIdRecord Tmdb(int seriesId, int tmdbId) =>
        new(SeriesModule.ExternalIdModule, seriesId, SeriesModule.TmdbProvider, tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

// ---------- TMDB ----------

/// <param name="Attribution">Texto obligatorio de TMDB para mostrar en Ajustes y en la búsqueda.</param>
public sealed record TmdbStatus(bool IsConfigured, string Language, IReadOnlyList<string> Languages, string Attribution);

/// <summary>Resultado de búsqueda, indicando si ya está en el catálogo.</summary>
public sealed record TmdbCandidate(
    int TmdbId,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Overview,
    string? PosterPath,
    string? Country,
    int? ExistingSeriesId);

public sealed record MetadataResult(
    int SeriesId,
    bool Created,
    int SeasonsAdded,
    int EpisodesAdded,
    int EpisodesUpdated,
    int EpisodesOrphaned,
    bool ImagesUpdated,
    ExternalIdRecord? ExternalId = null);

/// <summary>Importar desde TMDB: el resultado, o la serie que ya existe (por TMDB o creada a mano) con el motivo.</summary>
public sealed record TmdbImportResult(MetadataResult? Result, int? ExistingSeriesId, string? Message);

public sealed record RefreshAllResult(int Updated, int Failed);

// ---------- AniList (anime) ----------

public sealed record AniListCandidate(
    int AniListId,
    string Title,
    string? EnglishTitle,
    string? NativeTitle,
    string? Format,
    string? Status,
    int? Year,
    int? Episodes,
    string? CoverUrl,
    string? Description);

/// <summary>Enlace de una serie con su obra de AniList, tal como lo guarda el shell en <c>ExternalIds</c>.</summary>
/// <param name="SeasonNumber">Temporada local a la que corresponden los episodios de AniList; null = la última regular.</param>
public sealed record AniListLink(int SeriesId, int AniListId, int? SeasonNumber = null);

/// <summary>Una emisión anunciada por AniList (<c>AiringSchedule</c>), con el episodio local si ya existe.</summary>
public sealed record AniListAiringInfo(int SeriesId, string SeriesTitle, int AniListId, int SeasonNumber, int Episode, DateTimeOffset AiringAt, int? EpisodeId);

/// <param name="ExternalId">Lo que el shell debe guardar en core.db › ExternalIds.</param>
/// <param name="FieldsCompleted">Datos vacíos de la serie que se completaron (sinopsis, título original, duración…).</param>
/// <param name="TitlesUpdated">Episodios que tenían el nombre genérico («Episodio 3») y recibieron el de AniList.</param>
public sealed record AniListLinkResult(
    int SeriesId,
    int AniListId,
    string Title,
    int SeasonNumber,
    int EpisodesAdded,
    int DatesUpdated,
    int FieldsCompleted,
    ExternalIdRecord ExternalId,
    IReadOnlyList<AniListAiringInfo> Airing,
    int TitlesUpdated = 0);

public sealed record AiringRefreshResult(IReadOnlyList<AniListAiringInfo> Airing, int DatesUpdated, int EpisodesAdded, int Failed, IReadOnlyList<string> Errors);

/// <summary>Resultado de buscar la carátula de una serie en AniList.</summary>
public enum CoverSearchOutcome
{
    /// <summary>Se encontró y se guardó (y, si no lo estaba, la serie quedó enlazada).</summary>
    Found,
    /// <summary>Ya tenía carátula (propia, de TMDB o de AniList): no se toca.</summary>
    HasCover,
    /// <summary>Ninguna obra de AniList encaja con seguridad: no se enlaza.</summary>
    NotFound,
    /// <summary>Error con esta serie; se puede seguir con las demás.</summary>
    Failed,
    /// <summary>Sin conexión o con el cupo de AniList agotado: no tiene sentido seguir ahora.</summary>
    Unavailable,
}

/// <param name="Title">Obra de AniList elegida.</param>
/// <param name="ExternalId">Enlace nuevo que el shell debe guardar en core.db › ExternalIds (null si ya estaba enlazada o no se enlazó).</param>
public sealed record CoverSearchResult(int SeriesId, CoverSearchOutcome Outcome, string? Title = null, ExternalIdRecord? ExternalId = null, string? Error = null);

// ---------- Reproductor ----------

/// <summary>Reproductor externo configurado. La ruta del vídeo se añade siempre como último argumento.</summary>
public sealed record PlayerSettings(PlayerKind Kind, string ExecutablePath, IReadOnlyList<string> Arguments)
{
    public string DisplayName => Kind switch
    {
        PlayerKind.Vlc or PlayerKind.MpcHc => "Reproductor externo",
        _ => System.IO.Path.GetFileNameWithoutExtension(ExecutablePath) is { Length: > 0 } n ? n : "Reproductor",
    };
}

public sealed record DetectedPlayer(PlayerKind Kind, string ExecutablePath, IReadOnlyList<string> DefaultArguments);

/// <param name="Effective">El que se usará: el configurado o, si no hay, el primero detectado (en el orden de <see cref="PlayerKind"/>).</param>
public sealed record PlayerInfo(PlayerSettings? Effective, bool IsConfigured, IReadOnlyList<DetectedPlayer> Detected);

/// <summary>
/// Resultado de abrir un episodio en el reproductor externo. Abrir nunca marca como visto: el cierre llega como
/// notificación (<see cref="SeriesOperations.PlayerClosed"/>) y la vista puede ofrecer marcarlo.
/// </summary>
public sealed record PlaybackResult(bool Started, long? SessionId, string? PlayerName, string? FilePath, PlaybackError? Error, string? Message);
