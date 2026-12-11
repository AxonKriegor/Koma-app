using System.Collections.Concurrent;
using Koma.Net;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.ZonaTmo;

/// <summary>
/// ZonaTMO: reconoce y normaliza URLs, descarga el HTML con el acceso a la red de la fuente y delega el análisis en
/// <see cref="ZonaTmoExtractor"/> (puro, probado con el HTML real). En memoria y por poco tiempo: las fichas ya analizadas
/// y el HTML de los capítulos analizados desde la interfaz (la cola que los descarga después no los vuelve a pedir).
/// </summary>
public sealed class ZonaTmoSource : IMangaSource, ICatalogSource, IFullIndexSource
{
    /// <summary>Claves obligatorias en zonatmo.json.</summary>
    public static readonly IReadOnlyList<string> RequiredKeys =
    [
        "domains", "url_patterns.chapter", "url_patterns.manga", "image_hosts",
        "chapter.page_strategies", "chapter.image_attributes", "chapter.title_regex",
        "manga.chapter_items_xpath", "manga.version_link_xpath",
    ];

    private const int MaxMangas = 64;

    private readonly IHttpFetcher _web;
    private readonly Func<TimeSpan> _cacheTtl;
    private readonly HtmlCache _html = new();
    private readonly ConcurrentDictionary<string, (DateTime At, MangaInfo Manga)> _mangas = new(StringComparer.Ordinal);

    /// <param name="cacheDir">Carpeta de caché de la app (filtros del catálogo e índice completo); null: solo en memoria.</param>
    public ZonaTmoSource(SourceConfig config, IHttpFetcher web, Func<TimeSpan>? cacheTtl = null, string? cacheDir = null)
    {
        Config = config;
        _web = web;
        _cacheTtl = cacheTtl ?? (() => TimeSpan.FromMinutes(10));
        Extractor = new ZonaTmoExtractor(config);
        Catalog = new ZonaTmoCatalog(config, web, cacheDir);
    }

    public SourceConfig Config { get; }
    public ZonaTmoExtractor Extractor { get; }
    public ZonaTmoCatalog Catalog { get; }
    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.ZonaTmo)!;

    // ------------------------------------------------------------ catálogo (Explorar y Novedades)

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: true, Latest: true, PageSize: 24);

    public Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        Catalog.FiltersAsync(refresh, priority, ct);

    public Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        Catalog.BrowseAsync(query, priority, ct);

    public Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        Catalog.LatestAsync(page, priority, ct);

    public (int Count, DateTimeOffset? FetchedAt) IndexInfo() => Catalog.IndexInfo();

    public Task<(int Count, DateTimeOffset? FetchedAt)> RefreshIndexAsync(NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        Catalog.RefreshIndexAsync(priority, ct);

    public Task<IReadOnlyList<IndexHit>> SearchIndexAsync(string query, int limit = 80, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        Catalog.SearchAsync(query, limit, priority, ct);

    /// <summary>¿Es una URL http(s) de uno de los dominios de la fuente?</summary>
    public bool Supports(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        return Config.List("domains").Any(d => string.Equals(d, u.Host, StringComparison.OrdinalIgnoreCase));
    }

    public UrlKind? Recognize(string url)
    {
        if (!Supports(url)) return null;
        if (Extractor.MatchUrl(url, "chapter") is not null) return UrlKind.Chapter;
        if (Extractor.MatchUrl(url, "manga") is not null) return UrlKind.Series;
        return null;
    }

    /// <summary>https + host canónico, sin consulta ni fragmento ni barra final.</summary>
    public string NormalizeUrl(string url)
    {
        var u = new Uri(url.Trim());
        var host = Config.String("canonical_host", u.Host);
        return "https://" + host + u.AbsolutePath.TrimEnd('/');
    }

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter)
            throw new SourceException("La URL no corresponde a un capítulo de ZonaTMO (se espera /view_uploads/NNN).");
        url = NormalizeUrl(url);
        var report = new DiagnosticReport(url);
        var html = await FetchAsync(url, report, readCache: true, keep: priority == NetPriority.Interactive, priority, ct);
        var (chapter, parsed) = Extractor.ParseChapter(html, url, report);
        if (!parsed.Ok)
        {
            _html.Remove(url); // la página guardada no sirve: no volver a usarla
            throw new SourceException(parsed.Errors.FirstOrDefault() ?? "No fue posible detectar las imágenes.", parsed, parsed.HttpStatus ?? 0);
        }
        if (chapter.MangaUrl is not null)
        {
            try
            {
                Extractor.ApplyMangaInfo(chapter, await GetSeriesAsync(chapter.MangaUrl, priority, ct: ct));
            }
            catch (SourceException e)
            {
                chapter.Warnings.Add("No se pudo leer la ficha del manga: " + e.Message);
            }
        }
        return chapter;
    }

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series)
            throw new SourceException("La URL no corresponde a la ficha de un manga de ZonaTMO (/library/tipo/id/nombre).");
        url = NormalizeUrl(url);
        var ttl = _cacheTtl();
        if (!fresh && _mangas.TryGetValue(url, out var memo) && DateTime.UtcNow - memo.At < ttl) return memo.Manga;
        var report = new DiagnosticReport(url);
        var html = await FetchAsync(url, report, readCache: false, keep: false, priority, ct);
        var manga = Extractor.ParseManga(html, url);
        if (manga.Title is null && manga.Chapters.Count == 0)
            throw new SourceException("No se pudo interpretar la ficha del manga (sin título ni capítulos).", report);
        if (_mangas.Count >= MaxMangas)
        {
            foreach (var old in _mangas.OrderBy(kv => kv.Value.At).Take(_mangas.Count - MaxMangas + 1).Select(kv => kv.Key).ToList())
                _mangas.TryRemove(old, out _);
        }
        _mangas[url] = (DateTime.UtcNow, manga);
        return manga;
    }

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var kind = Recognize(url);
        var report = new DiagnosticReport(url);
        if (kind is null)
        {
            report.Errors.Add("URL no reconocida como capítulo ni como manga de ZonaTMO.");
            return report;
        }
        url = NormalizeUrl(url);
        report.Url = url;
        string html;
        try
        {
            html = await FetchAsync(url, report, readCache: false, keep: false, NetPriority.Interactive, ct);
        }
        catch (SourceException e)
        {
            if (!report.Errors.Contains(e.Message)) report.Errors.Add(e.Message);
            return report;
        }
        if (kind == UrlKind.Chapter)
        {
            Extractor.ParseChapter(html, url, report);
        }
        else
        {
            var manga = Extractor.ParseManga(html, url);
            report.HtmlBytes = System.Text.Encoding.UTF8.GetByteCount(html);
            report.HtmlOk = true;
            report.Manga = report.Title = manga.Title;
            report.ImagesFound = manga.Chapters.Count;
            report.StrategyUsed = "lista de capítulos de la ficha";
            report.Strategies.Add(KeyValuePair.Create("capítulos", manga.Chapters.Count));
            report.Strategies.Add(KeyValuePair.Create("versiones", manga.VersionCount));
            if (manga.Chapters.Count == 0) report.Errors.Add("No se encontraron capítulos en la ficha.");
        }
        return report;
    }

    /// <summary>Cabeceras para descargar las imágenes de un capítulo ({chapter_url} → la URL del visor).</summary>
    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) =>
        Config.Pairs("image_headers").ToDictionary(kv => kv.Key, kv => (SourceConfig.Text(kv.Value) ?? "").Replace("{chapter_url}", chapter.SourceUrl));

    public bool IsAllowedImageUrl(string url) => Extractor.IsAllowedImageHost(url);

    /// <summary>HTML en memoria (entradas y bytes), para Diagnóstico.</summary>
    public (int Entries, long Bytes) HtmlCacheSize => (_html.Count, _html.Bytes);

    private async Task<string> FetchAsync(string url, DiagnosticReport report, bool readCache, bool keep, NetPriority priority, CancellationToken ct)
    {
        if (readCache && _html.TryGet(url, _cacheTtl(), out var hit))
        {
            report.FromCache = true;
            report.HttpStatus = 200;
            return hit;
        }
        var r = await _web.GetAsync(url, priority: priority, ct: ct);
        report.HttpStatus = r.Status;
        if (!r.Ok)
        {
            var message = r.Describe();
            report.Errors.Add(message);
            throw new SourceException(message, report, r.Status) { IsBlocked = r.IsChallenge };
        }
        if (!r.ContentType.Contains("html"))
        {
            var message = $"La respuesta no es HTML ({(r.ContentType.Length > 0 ? r.ContentType : "sin tipo")}).";
            report.Errors.Add(message);
            throw new SourceException(message, report, r.Status);
        }
        var html = r.Text;
        if (keep) _html.Set(url, html, _cacheTtl());
        return html;
    }
}