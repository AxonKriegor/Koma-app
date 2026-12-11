namespace Koma.Contracts.Series;

// ---------- Reproductor de Koma (D-17) ----------

/// <summary>Con qué se reproducen los episodios: el reproductor de Koma (por defecto) o uno externo.</summary>
public enum PlaybackMode
{
    Koma = 0,
    External = 1,
}

/// <summary>Reglas compartidas por el módulo y el reproductor.</summary>
public static class PlaybackRules
{
    /// <summary>Visto al llegar a esta fracción del vídeo (los créditos finales no cuentan).</summary>
    public const double WatchedFraction = 0.9;

    /// <summary>Menos de esto desde el principio no se ofrece «Continuar»: se empieza de cero.</summary>
    public const int ResumeMinSeconds = 30;

    /// <summary>¿Vale la posición guardada para seguir desde ahí?</summary>
    public static bool CanResume(int? positionSeconds, int? durationSeconds) =>
        positionSeconds is { } p && p > ResumeMinSeconds && (durationSeconds is not { } d || d <= 0 || p < d * WatchedFraction);

    /// <summary>¿Cuenta como visto?</summary>
    public static bool IsWatched(int positionSeconds, int durationSeconds) =>
        durationSeconds > 0 && positionSeconds >= durationSeconds * WatchedFraction;

    /// <summary>«T1E5»; los especiales (temporada 0), «SP5». El mismo formato que la ficha.</summary>
    public static string Code(int season, int number) => season == 0 ? $"SP{number}" : $"T{season}E{number}";
}

/// <summary>Un episodio vecino (el siguiente) para el reproductor.</summary>
/// <param name="HasFile">Tiene un archivo asociado: se puede reproducir.</param>
public sealed record EpisodeLink(int EpisodeId, string Code, string Title, bool HasFile);

/// <summary>
/// Lo que el reproductor necesita para abrir un episodio: la ruta (ya comprobada dentro de una carpeta autorizada),
/// los textos de la cabecera, la posición guardada y el siguiente episodio.
/// </summary>
/// <param name="Code">«T1E05» (o «E05» en especiales sin temporada).</param>
/// <param name="PositionSeconds">Dónde se dejó, o null.</param>
/// <param name="DurationSeconds">Duración que midió el reproductor la última vez, o null.</param>
public sealed record EpisodePlayback(
    int EpisodeId,
    int SeriesId,
    string SeriesTitle,
    string Code,
    string EpisodeTitle,
    string FilePath,
    int? PositionSeconds,
    int? DurationSeconds,
    bool IsWatched,
    EpisodeLink? Next);

/// <summary>Posición del reproductor para guardar (segundos).</summary>
public sealed record PlaybackPosition(int EpisodeId, int PositionSeconds, int DurationSeconds);

/// <param name="MarkedWatched">Esta vez pasó el umbral y el episodio quedó marcado como visto.</param>
public sealed record PlaybackPositionResult(bool MarkedWatched);

/// <summary>Un episodio a medias para «Continuar viendo» (el más reciente primero).</summary>
/// <param name="PosterFile">Ruta completa de la carátula en la caché, o null.</param>
/// <param name="BackdropFile">Ruta completa del fondo en la caché, o null.</param>
public sealed record ContinueWatchingItem(
    int EpisodeId,
    int SeriesId,
    string SeriesTitle,
    string Code,
    string EpisodeTitle,
    int PositionSeconds,
    int DurationSeconds,
    DateTime UpdatedAt,
    string? PosterFile,
    string? BackdropFile)
{
    /// <summary>De 0 a 1.</summary>
    public double Fraction => DurationSeconds > 0 ? Math.Clamp((double)PositionSeconds / DurationSeconds, 0, 1) : 0;
}
