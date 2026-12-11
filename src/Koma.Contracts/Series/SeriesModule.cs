namespace Koma.Contracts.Series;

/// <summary>
/// Identidad del módulo Series (<c>Koma.exe --module series</c>, único escritor de <c>series.db</c>) y nombres de sus
/// operaciones en las notificaciones de progreso (<see cref="ProgressNotification.Operation"/>).
/// </summary>
public static class SeriesModule
{
    /// <summary>El mismo valor que <see cref="ModuleIds.Series"/>: va en el pipe, en el mutex y en <c>--module</c>.</summary>
    public const string Id = ModuleIds.Series;

    /// <summary>Módulo en la tabla <c>ExternalIds</c> de core.db (columna <c>Module</c>).</summary>
    public const string ExternalIdModule = "series";

    /// <summary>Proveedor AniList en <c>ExternalIds</c> (columna <c>Provider</c>).</summary>
    public const string AniListProvider = "anilist";

    /// <summary>Proveedor TMDB en <c>ExternalIds</c> (el id también vive en series.db, columna <c>Series.TmdbId</c>).</summary>
    public const string TmdbProvider = "tmdb";
}

/// <summary>Valores de <see cref="ProgressNotification.Operation"/> que manda el módulo Series.</summary>
public static class SeriesOperations
{
    /// <summary>Avance del escaneo: <c>Done</c> = archivos examinados, <c>Message</c> = etapa y vídeos encontrados.</summary>
    public const string Scan = "escaneo";

    /// <summary>Un hecho del escaneo para el registro («No disponible: …», «Movido: a → b»): el texto va en <c>Message</c>.</summary>
    public const string ScanEvent = "escaneo.evento";

    /// <summary>Escaneo terminado (completado, cancelado o fallido): <c>Message</c> lleva el resumen.</summary>
    public const string ScanFinished = "escaneo.fin";

    /// <summary>Actualización de metadatos de TMDB de todas las series: <c>Done</c> de <c>Total</c>.</summary>
    public const string MetadataRefresh = "metadatos";

    /// <summary>
    /// El reproductor externo se cerró: <c>Key</c> es el id de la sesión. Nunca significa «visto»; la vista puede
    /// ofrecer marcarlo.
    /// </summary>
    public const string PlayerClosed = "reproducción.cerrada";

    /// <summary>
    /// El reproductor de Koma guardó la posición: <c>Key</c> es el id del episodio, <c>Done</c> y <c>Total</c> la posición y
    /// la duración en segundos, y <c>Message</c> es <see cref="PlaybackWatchedMessage"/> si con esto quedó visto.
    /// </summary>
    public const string PlaybackPosition = "reproducción.posición";

    public const string PlaybackWatchedMessage = "visto";
}
