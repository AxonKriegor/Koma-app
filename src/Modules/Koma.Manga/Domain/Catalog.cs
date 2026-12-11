namespace Koma.Manga.Domain;

/// <summary>
/// Catálogo de capítulos (D-10): un capítulo que existe según un proveedor (la fuente de la serie, el agregado de
/// MangaDex, MangaUpdates o AniList). Clave: serie + proveedor + número. El estado de cada capítulo (Leído, En disco,
/// Disponible…) no se guarda: se calcula cruzando estas filas con LocalChapters y ReadingPositions.
/// </summary>
public class ChapterCatalogEntry
{
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    /// <summary>Valores de <c>Koma.Metadata.CatalogProvider</c> («fuente», «mangadex», «mangaupdates», «anilist»).</summary>
    public required string Provider { get; set; }
    /// <summary>Número normalizado («7», «109.5»).</summary>
    public required string Number { get; set; }
    public string? Volume { get; set; }
    public DateTime? PublishedAt { get; set; }
    /// <summary>Primera vez que el proveedor lo informó.</summary>
    public DateTime SeenAt { get; set; }
}

/// <summary>Última consulta de un proveedor del catálogo para una serie (cuándo, qué devolvió y con qué id externo).</summary>
public class ChapterCatalogSync
{
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public required string Provider { get; set; }
    public DateTime LastSyncAt { get; set; }
    /// <summary>El mayor número que informó (texto normalizado), o null.</summary>
    public string? LatestNumber { get; set; }
    public CatalogSyncStatus Status { get; set; }
    /// <summary>Id de la serie en el proveedor (UUID de MangaDex, id de MangaUpdates, id de AniList): no se vuelve a buscar.</summary>
    public string? ExternalId { get; set; }
    /// <summary>Motivo del último fallo o «no encontrada», para la ficha.</summary>
    public string? Detail { get; set; }
}

public enum CatalogSyncStatus
{
    Ok,
    /// <summary>El proveedor no tiene esta serie (no se insiste hasta la próxima vuelta larga).</summary>
    NotFound,
    /// <summary>Falló la consulta (red, límite de peticiones…); se reintenta en la próxima vuelta.</summary>
    Error,
    /// <summary>No aplica (p. ej. AniList sin total porque la obra no terminó).</summary>
    Skipped,
}
