namespace Koma.Contracts.Manga;

/// <summary>
/// Descubrir en el módulo Manga: Añadir (analizar una URL de ficha o de capítulo), Explorar (catálogo e índice de cada
/// fuente), Novedades (capítulos nuevos de las series de la biblioteca), Configuración › Fuentes y la campana de avisos.
/// Toda petición a un sitio va por la red de su fuente (ritmo propio, anti-SSRF); ante una verificación anti-bot la fuente
/// queda bloqueada y no se insiste (<see cref="MangaOperations.SourceBlock"/>).
/// </summary>
public interface IMangaDiscoverService
{
    // ===================== Añadir =====================

    /// <summary>Analiza una URL (sin guardar nada): ficha o capítulo, o el motivo por el que no se pudo.</summary>
    Task<MangaAnalysis> AnalyzeUrlAsync(string url, CancellationToken cancellationToken = default);

    /// <summary>Guarda en Mis series la ficha de una URL (la vuelve a leer en la fuente). No pone nada en cola.</summary>
    Task<MangaAddResult> AddSeriesAsync(string url, CancellationToken cancellationToken = default);

    // ===================== Explorar =====================

    Task<IReadOnlyList<MangaExploreSource>> GetExploreSourcesAsync(CancellationToken cancellationToken = default);

    Task<MangaExploreFilters> GetExploreFiltersAsync(string sourceId, bool refresh = false, CancellationToken cancellationToken = default);

    Task<MangaExplorePage> BrowseAsync(string sourceId, MangaExploreQuery query, CancellationToken cancellationToken = default);

    Task<MangaIndexInfo> GetIndexInfoAsync(string sourceId, CancellationToken cancellationToken = default);

    /// <summary>Descarga de nuevo el índice completo de la fuente (ZonaTMO: sitemap).</summary>
    Task<MangaIndexInfo> RefreshIndexAsync(string sourceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaIndexHit>> SearchIndexAsync(string sourceId, string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// La portada de una obra de Explorar o de Añadir como archivo en la caché (R-16: viajan rutas, no imágenes). Se
    /// descarga una vez por la red de la fuente (su ritmo, sus servidores de imágenes y <paramref name="referer"/>, la ficha
    /// de la obra), se comprueba que es una imagen y se reduce. null si no se pudo (la vista deja su marcador).
    /// </summary>
    Task<string?> GetCoverAsync(string sourceId, string coverUrl, string? referer = null, CancellationToken cancellationToken = default);

    // ===================== Novedades =====================

    Task<IReadOnlyList<MangaNewsSeries>> GetNewsAsync(CancellationToken cancellationToken = default);

    Task<int> CountNewsAsync(CancellationToken cancellationToken = default);

    /// <summary>Busca novedades ahora en todas las series seguidas (el progreso llega por <see cref="MangaOperations.News"/>).</summary>
    Task<MangaNewsCheck> CheckNewsAsync(CancellationToken cancellationToken = default);

    /// <summary>Pone en cola lo nuevo de una serie.</summary>
    Task<MangaEnqueueResult?> DownloadNewsAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Descarta lo nuevo de una serie (o de todas con null).</summary>
    Task DismissNewsAsync(int? seriesId, CancellationToken cancellationToken = default);

    Task<MangaNewsSettings> GetNewsSettingsAsync(CancellationToken cancellationToken = default);

    Task SaveNewsSettingsAsync(MangaNewsSettings settings, CancellationToken cancellationToken = default);

    // ===================== Fuentes =====================

    Task<IReadOnlyList<MangaSourceDto>> GetSourcesAsync(CancellationToken cancellationToken = default);

    Task SetSourceEnabledAsync(string sourceId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Cambia el dominio de una fuente que se muda (null = el de siempre). Devuelve el error, o null.</summary>
    Task<string?> SetSourceDomainAsync(string sourceId, string? domain, CancellationToken cancellationToken = default);

    /// <summary>Prueba la fuente (una petición); si responde bien, se levanta su bloqueo.</summary>
    Task<MangaSourceTest> TestSourceAsync(string sourceId, CancellationToken cancellationToken = default);

    /// <summary>Levanta a mano el bloqueo de una fuente (el usuario pasó la verificación en el navegador).</summary>
    Task ClearSourceBlockAsync(string sourceId, CancellationToken cancellationToken = default);

    /// <summary>Añade un sitio WordPress Madara. Devuelve el error, o null.</summary>
    Task<string?> AddMadaraSiteAsync(string name, string url, CancellationToken cancellationToken = default);

    Task RemoveMadaraSiteAsync(string sourceId, CancellationToken cancellationToken = default);

    // ===================== Avisos =====================

    Task<IReadOnlyList<MangaAlertDto>> GetAlertsAsync(int take = 40, CancellationToken cancellationToken = default);

    Task MarkAlertsReadAsync(CancellationToken cancellationToken = default);

    Task ClearAlertsAsync(CancellationToken cancellationToken = default);
}
