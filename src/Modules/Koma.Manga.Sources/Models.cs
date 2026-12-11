using Koma.Net;

namespace Koma.Manga.Sources;

/// <summary>Una página del visor: su posición (1..N) y la URL de la imagen descubierta en el HTML.</summary>
public sealed record PageInfo(int Index, string ImageUrl, int? SourceIndex = null)
{
    public string Host => UrlResolver.Host(ImageUrl);
}

/// <summary>Un capítulo concreto (una «subida») tal como se leyó del sitio (como ChapterInfo de PHP).</summary>
public sealed class ChapterInfo(string source, string sourceUrl)
{
    public string Source { get; } = source;
    public string SourceUrl { get; } = sourceUrl;
    public string? UploadId { get; set; }
    public string? MangaId { get; set; }
    public string? MangaTitle { get; set; }
    public string? MangaUrl { get; set; }
    /// <summary>Texto original: "145", "109.5".</summary>
    public string? ChapterNumber { get; set; }
    public string? ChapterTitle { get; set; }
    public string? ScanName { get; set; }
    public string? ScanUrl { get; set; }
    /// <summary>yyyy-MM-dd.</summary>
    public string? PublishedAt { get; set; }
    /// <summary>Lo que declara el sitio (TOTAL_PAGES).</summary>
    public int? ExpectedPageCount { get; set; }
    public string? PrevUrl { get; set; }
    public string? NextUrl { get; set; }
    public List<PageInfo> Pages { get; } = [];
    public List<string> Warnings { get; set; } = [];
    /// <summary>Tipo, portada, autores, géneros… de la ficha del manga.</summary>
    public Dictionary<string, object?> Metadata { get; } = [];

    public int PageCount => Pages.Count;

    /// <summary>Host → páginas, de más a menos.</summary>
    public IReadOnlyList<KeyValuePair<string, int>> Hosts =>
        Pages.GroupBy(p => p.Host).Select(g => KeyValuePair.Create(g.Key, g.Count())).OrderByDescending(kv => kv.Value).ToList();

    public string DisplayName
    {
        get
        {
            var s = $"{MangaTitle ?? "Desconocido"} - Capítulo {ChapterNumber ?? "?"}".Trim();
            return string.IsNullOrEmpty(ChapterTitle) ? s : $"{s}: {ChapterTitle}";
        }
    }
}

/// <summary>Una versión (scan) de un capítulo en la ficha del manga.</summary>
public sealed record MangaVersion(string UploadId, string Url, string? ScanName, string? ScanUrl, string? Date);

/// <summary>Un número de capítulo de la ficha con sus versiones.</summary>
public sealed class MangaChapter(string number, string? label)
{
    public string Number { get; } = number;
    public string? Label { get; } = label;
    public List<MangaVersion> Versions { get; } = [];

    /// <summary>La primera del scan preferido (contiene el texto, sin distinguir mayúsculas), o la primera.</summary>
    public MangaVersion? PreferredVersion(string preferredScan = "")
    {
        if (Versions.Count == 0)
        {
            return null;
        }
        var scan = preferredScan.Trim();
        return (scan.Length > 0 ? Versions.FirstOrDefault(v => v.ScanName?.Contains(scan, StringComparison.CurrentCultureIgnoreCase) == true) : null)
            ?? Versions[0];
    }
}

/// <summary>La ficha de un manga (como MangaInfo de PHP).</summary>
public sealed class MangaInfo(string source, string url, string? id)
{
    public string Source { get; } = source;
    public string Url { get; } = url;
    public string? Id { get; } = id;
    public string? Title { get; set; }
    public string? Type { get; set; }
    public string? CoverUrl { get; set; }
    public string? Description { get; set; }
    public string? Status { get; set; }
    public string? Demography { get; set; }
    public List<string> Genres { get; set; } = [];
    public List<string> Authors { get; set; } = [];
    public List<string> Artists { get; set; } = [];
    public List<string> Synonyms { get; set; } = [];
    /// <summary>La fuente la declara para adultos (MangaDex «erotica»/«pornographic», ManhwaWeb «erótico»).</summary>
    public bool IsAdult { get; set; }
    /// <summary>En el orden en que los muestra el sitio (normalmente del más reciente al primero).</summary>
    public List<MangaChapter> Chapters { get; } = [];

    public int VersionCount => Chapters.Sum(c => c.Versions.Count);

    public (MangaChapter Chapter, MangaVersion Version)? FindVersion(string uploadId)
    {
        foreach (var c in Chapters)
        {
            foreach (var v in c.Versions)
            {
                if (v.UploadId == uploadId)
                {
                    return (c, v);
                }
            }
        }
        return null;
    }
}

/// <summary>Qué se encontró al analizar una página y con qué estrategia (Diagnóstico de fuente).</summary>
public sealed class DiagnosticReport(string url = "")
{
    public string Url { get; set; } = url;
    public int? HttpStatus { get; set; }
    public int HtmlBytes { get; set; }
    public bool HtmlOk { get; set; }
    public bool FromCache { get; set; }
    public bool ViewerFound { get; set; }
    public int ScriptsFound { get; set; }
    public int ImgTagsTotal { get; set; }
    public int ImagesFound { get; set; }
    public string? StrategyUsed { get; set; }
    /// <summary>Páginas que devolvió cada estrategia (en orden).</summary>
    public List<KeyValuePair<string, int>> Strategies { get; } = [];
    public int? ExpectedTotal { get; set; }
    public string? Title { get; set; }
    public string? Chapter { get; set; }
    public string? Manga { get; set; }
    public List<(string Url, string Reason)> Discarded { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; } = [];
    public IReadOnlyList<KeyValuePair<string, int>> Hosts { get; set; } = [];

    public bool Ok => Errors.Count == 0 && ImagesFound > 0;

    /// <summary>Texto legible (pantalla Diagnóstico y registro).</summary>
    public List<string> Lines()
    {
        static string Yes(bool b) => b ? "SÍ" : "NO";
        var lines = new List<string>
        {
            "URL: " + Url,
            "HTTP: " + (HttpStatus?.ToString() ?? "-") + (FromCache ? " (desde caché)" : ""),
            $"HTML analizado: {(HtmlOk ? "OK" : "ERROR")} ({HtmlBytes} bytes)",
            "Título: " + (Title ?? "NO DETECTADO"),
            "Manga: " + (Manga ?? "NO DETECTADO"),
            "Capítulo: " + (Chapter ?? "NO DETECTADO"),
            "Visor encontrado: " + Yes(ViewerFound),
            "Etiquetas <img> en el HTML: " + ImgTagsTotal,
            "Imágenes del capítulo encontradas: " + ImagesFound,
            "Total declarado por el sitio: " + (ExpectedTotal?.ToString() ?? "NO DETERMINADO"),
            "Scripts encontrados: " + ScriptsFound,
            "Estrategia usada: " + (StrategyUsed ?? "ninguna"),
        };
        lines.AddRange(Strategies.Select(s => $"  - {s.Key}: {s.Value}"));
        lines.AddRange(Hosts.Select(h => $"  Servidor {h.Key}: {h.Value} páginas"));
        lines.AddRange(Discarded.Select(d => $"  Descartada: {d.Url} ({d.Reason})"));
        lines.AddRange(Warnings.Select(w => "AVISO: " + w));
        lines.AddRange(Errors.Select(e => "ERROR: " + e));
        return lines;
    }
}

/// <summary>Error al leer el sitio, con su diagnóstico si lo hay.</summary>
public sealed class SourceException(string message, DiagnosticReport? report = null, int status = 0) : Exception(message)
{
    public DiagnosticReport? Report { get; } = report;
    public int Status { get; } = status;
    /// <summary>Segundos que pidió esperar el sitio (Retry-After de un 429/503); null si no lo dijo.</summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>El sitio pidió una verificación anti-bot: la fuente queda bloqueada y no se reintenta.</summary>
    public bool IsBlocked { get; init; }
}

// ------------------------------------------------------------ catálogo (Explorar)

/// <summary>Una tarjeta de la galería del sitio.</summary>
public sealed record CatalogItem(
    string? Id, string Url, string Title, string? Cover, string? Type, string? Score, string? Status, int? Chapters,
    string? Demography, string? Mature);

public sealed record CatalogPage(int Page, IReadOnlyList<CatalogItem> Items, bool HasNext, bool HasPrev);

public sealed record FilterChoice(string Value, string Label)
{
    /// <summary>Lo que muestra una lista desplegable.</summary>
    public override string ToString() => Label;
}

/// <summary>Opciones de los filtros, leídas del formulario del sitio (se adaptan solas si cambian).</summary>
public sealed record CatalogFilters(IReadOnlyDictionary<string, IReadOnlyList<FilterChoice>> Selects, IReadOnlyList<FilterChoice> Genres)
{
    public IReadOnlyList<FilterChoice> Of(string key) => Selects.TryGetValue(key, out var v) ? v : [];
}

/// <summary>
/// Una subida de «Últimas subidas». <paramref name="SeriesKey"/> y <paramref name="SeriesUrl"/> identifican la serie cuando
/// la fuente los da (MangaDex, ManhwaWeb, Madara); ZonaTMO solo da el título y se cruza por él.
/// </summary>
public sealed record LatestUpload(string UploadId, string Url, string? Title, string? Type, string? Chapter, string? Scan, string? Age, string? Cover,
    string? SeriesKey = null, string? SeriesUrl = null, DateOnly? PublishedAt = null);

/// <summary>Resultado de la búsqueda en el índice completo del sitio.</summary>
public sealed record IndexHit(string Id, string Type, string Title, string Url);

/// <summary>Filtros de la galería (los mismos que la API PHP).</summary>
public sealed record CatalogQuery(
    string? Title = null, string? FilterBy = null, string? Type = null, string? Demography = null, string? Status = null,
    string? OrderItem = null, string? OrderDir = null, IReadOnlyList<string>? Genres = null, IReadOnlyList<string>? ExcludeGenres = null,
    int Page = 1, string? Adult = null)
{
    /// <summary>Clave del filtro en la configuración → valores.</summary>
    public IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> Values()
    {
        static IReadOnlyList<string> One(string? v) => string.IsNullOrWhiteSpace(v) ? [] : [v];
        yield return KeyValuePair.Create("title", One(Title));
        yield return KeyValuePair.Create("filter_by", One(FilterBy));
        yield return KeyValuePair.Create("type", One(Type));
        yield return KeyValuePair.Create("demography", One(Demography));
        yield return KeyValuePair.Create("status", One(Status));
        yield return KeyValuePair.Create("order_item", One(OrderItem));
        yield return KeyValuePair.Create("order_dir", One(OrderDir));
        yield return KeyValuePair.Create("genres", Genres ?? []);
        yield return KeyValuePair.Create("exclude_genres", ExcludeGenres ?? []);
        yield return KeyValuePair.Create("adult", One(Adult));
        yield return KeyValuePair.Create("page", (IReadOnlyList<string>)[Math.Max(1, Page).ToString()]);
    }
}
