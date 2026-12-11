using Koma.Net;

namespace Koma.Manga.Sources;

/// <summary>Qué admite el catálogo de una fuente (Explorar muestra solo esos filtros).</summary>
/// <param name="Search">Buscar por título.</param>
/// <param name="ExcludeGenres">Excluir géneros (además de incluirlos).</param>
/// <param name="Latest">Tiene «últimas subidas» (Novedades).</param>
/// <param name="Note">Aviso para mostrar encima del catálogo (créditos, límites).</param>
/// <param name="SingleGenre">El sitio solo admite un género a la vez.</param>
public sealed record CatalogFeatures(bool Search, bool ExcludeGenres, bool Latest, int PageSize, string? Note = null, bool SingleGenre = false);

/// <summary>
/// Catálogo de una fuente (Explorar) y sus últimas subidas (Novedades). Lo implementan las fuentes que lo permiten sin
/// saltarse ninguna protección; las peticiones van con el ritmo de la fuente.
/// </summary>
public interface ICatalogSource
{
    CatalogFeatures CatalogFeatures { get; }

    /// <summary>Opciones de los filtros (del formulario del sitio o fijas). Vacías si la fuente no tiene filtros.</summary>
    Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default);

    /// <summary>Una página de la galería con estos filtros.</summary>
    Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default);

    /// <summary>Últimas subidas del sitio (página 1 = las más recientes). Vacío si la fuente no las tiene.</summary>
    Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default);
}

/// <summary>Índice completo del sitio descargado una vez y guardado en disco (ZonaTMO: su sitemap).</summary>
public interface IFullIndexSource
{
    /// <summary>Series del índice y cuándo se descargó (null si nunca). No va a la red.</summary>
    (int Count, DateTimeOffset? FetchedAt) IndexInfo();

    /// <summary>Descarga el índice de nuevo (una sola petición grande).</summary>
    Task<(int Count, DateTimeOffset? FetchedAt)> RefreshIndexAsync(NetPriority priority = NetPriority.Background, CancellationToken ct = default);

    /// <summary>Busca por palabras en todas las series del índice (lo descarga si falta).</summary>
    Task<IReadOnlyList<IndexHit>> SearchIndexAsync(string query, int limit = 80, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default);
}

/// <summary>Filtros fijos (los que no se leen del sitio).</summary>
public static class CatalogChoices
{
    public static IReadOnlyList<FilterChoice> Of(params (string Value, string Label)[] items) => items.Select(i => new FilterChoice(i.Value, i.Label)).ToList();

    public static CatalogFilters Empty { get; } = new(new Dictionary<string, IReadOnlyList<FilterChoice>>(), []);
}
