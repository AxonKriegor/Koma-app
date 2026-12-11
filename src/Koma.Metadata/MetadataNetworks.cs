using Koma.Net;

namespace Koma.Metadata;

/// <summary>
/// Identificadores de red (<see cref="SourceNetwork.For"/>) de los proveedores de metadatos y sus perfiles sugeridos.
/// Quien arma la app registra los perfiles (<see cref="Profiles"/>) y entrega a cada cliente su <see cref="IHttpFetcher"/>.
/// </summary>
public static class MetadataNetworks
{
    public const string AniList = "anilist";
    /// <summary>Portadas del CDN de AniList: aparte de la API, para que no gasten su cupo ni esperen su turno.</summary>
    public const string AniListImages = "anilist-img";
    public const string Tmdb = "tmdb";
    /// <summary>Imágenes de TMDB (image.tmdb.org): sin clave y con un tope de tamaño propio.</summary>
    public const string TmdbImages = "tmdb-img";
    public const string MangaDex = "mangadex";
    public const string MangaUpdates = "mangaupdates";
    /// <summary>Traductor de las descripciones («Traducir» en la ficha).</summary>
    public const string Translate = "translate";

    /// <summary>Tamaño máximo de una imagen de TMDB.</summary>
    public const long MaxImageBytes = 10L << 20;

    private static readonly IReadOnlyDictionary<string, string> AcceptJson = new Dictionary<string, string> { ["Accept"] = "application/json" };

    /// <summary>
    /// Perfiles de red sugeridos. <paramref name="userAgent"/> es la identificación de la app (MangaDex y AniList piden
    /// una propia, no la de un navegador), p. ej. «Koma/0.1».
    /// <list type="bullet">
    /// <item>AniList: 30 peticiones por minuto (0,5/s) como tope; además el cliente respeta X-RateLimit-* y Retry-After.</item>
    /// <item>TMDB: 20 por segundo (su límite documentado), JSON.</item>
    /// <item>MangaDex: 5 por segundo como tope (regla de su API).</item>
    /// <item>MangaUpdates: 1 por segundo como tope (no publica un límite: se es prudente).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyDictionary<string, SourceProfile> Profiles(string userAgent) => new Dictionary<string, SourceProfile>(StringComparer.Ordinal)
    {
        [AniList] = new(UserAgent: userAgent, MaxRequestsPerSecond: 0.5, Headers: AcceptJson),
        [AniListImages] = new(UserAgent: userAgent, MaxRequestsPerSecond: 4, MaxBodyBytes: MaxImageBytes),
        [Tmdb] = new(UserAgent: userAgent, RequestsPerSecond: 20, Headers: AcceptJson),
        [TmdbImages] = new(UserAgent: userAgent, RequestsPerSecond: 20, MaxBodyBytes: MaxImageBytes),
        [MangaDex] = new(UserAgent: userAgent, MaxRequestsPerSecond: 5, Headers: AcceptJson),
        [MangaUpdates] = new(UserAgent: userAgent, MaxRequestsPerSecond: 1, Headers: AcceptJson),
        [Translate] = new(UserAgent: userAgent, MaxRequestsPerSecond: 2, Headers: AcceptJson),
    };
}
