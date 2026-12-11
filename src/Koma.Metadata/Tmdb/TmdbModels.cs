using System.Text.Json.Serialization;

namespace Koma.Metadata.Tmdb;

// Respuestas de la API v3 de TMDB (solo los campos que se usan, imágenes incluidas). JSON en snake_case.

public sealed record TmdbSearchPage(List<TmdbSearchResult>? Results);

public sealed record TmdbSearchResult(
    int Id,
    string? Name,
    string? OriginalName,
    string? FirstAirDate,
    string? Overview,
    string? PosterPath,
    List<string>? OriginCountry);

public sealed record TmdbSeries(
    int Id,
    string? Name,
    string? OriginalName,
    string? Overview,
    string? FirstAirDate,
    string? LastAirDate,
    string? Status,
    List<string>? OriginCountry,
    string? OriginalLanguage,
    List<TmdbGenre>? Genres,
    string? PosterPath,
    string? BackdropPath,
    List<TmdbSeasonSummary>? Seasons,
    List<int>? EpisodeRunTime);

public sealed record TmdbGenre(int Id, string? Name);

public sealed record TmdbSeasonSummary(int SeasonNumber, string? Name, string? AirDate, int EpisodeCount);

public sealed record TmdbSeason(int SeasonNumber, string? Name, string? AirDate, List<TmdbEpisode>? Episodes);

public sealed record TmdbEpisode(int Id, int EpisodeNumber, string? Name, string? Overview, string? AirDate, int? Runtime);

/// <summary>Imágenes de una serie (tv/{id}/images).</summary>
public sealed record TmdbImages(List<TmdbImage>? Posters, List<TmdbImage>? Backdrops, List<TmdbImage>? Logos);

/// <param name="Iso6391">Idioma del texto de la imagen (null = sin texto).</param>
public sealed record TmdbImage(string? FilePath, int Width, int Height, [property: JsonPropertyName("iso_639_1")] string? Iso6391, double VoteAverage);
