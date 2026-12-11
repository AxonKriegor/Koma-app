using Koma.Net;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.MangaOni;

/// <summary>
/// Catálogo de MangaOni: su directorio (/directorio?genero=…&amp;p=N) con los filtros de su propio formulario (un género a
/// la vez). No tiene búsqueda por título sin JavaScript ni «últimas subidas» en una página propia.
/// </summary>
public sealed partial class MangaOniSource : ICatalogSource
{
    // Los valores de los filtros que pide el sitio → claves de Explorar.
    private static readonly (string Param, string Key)[] Params =
        [("estado", "status"), ("filtro", "order_item"), ("tipo", "type"), ("adulto", "adult"), ("orden", "order_dir")];

    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: false, ExcludeGenres: false, Latest: false, PageSize: 24,
        "MangaOni no permite buscar por título desde fuera de su web: usa los filtros o pega la URL de la ficha en Añadir.", SingleGenre: true);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        return _filters = ParseDirectoryFilters(await HtmlAsync($"https://{domain}/directorio", priority, ct));
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var html = await HtmlAsync(BuildBrowseUrl(query, domain), priority, ct);
        _filters ??= ParseDirectoryFilters(html);
        return ParseDirectory(html, Math.Max(1, query.Page));
    }

    public Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LatestUpload>>([]);

    public static string BuildBrowseUrl(CatalogQuery query, string domain = "manga-oni.com")
    {
        static string V(string? v) => string.IsNullOrWhiteSpace(v) ? "false" : Uri.EscapeDataString(v.Trim());
        var genre = query.Genres is { Count: > 0 } g ? g[0] : null;
        var page = Math.Max(1, query.Page);
        return $"https://{domain}/directorio?genero={V(genre)}&estado={V(query.Status)}&filtro={(string.IsNullOrWhiteSpace(query.OrderItem) ? "id" : V(query.OrderItem))}" +
               $"&tipo={V(query.Type)}&adulto={V(query.Adult)}&orden={(query.OrderDir is "asc" ? "asc" : "desc")}" + (page > 1 ? $"&p={page}" : "");
    }

    /// <summary>Opciones del formulario del directorio («false» = todos).</summary>
    public static CatalogFilters ParseDirectoryFilters(string html)
    {
        var doc = new HtmlDoc(html);
        List<FilterChoice> Options(string name) => doc.Nodes($"//nav[@id='filtro']//select[@name='{name}']/option")
            .Select(o => (Value: HtmlDoc.Attr(o, "value") ?? "", Label: HtmlDoc.Text(o)))
            .Select(o => o.Value == "false" ? new FilterChoice("", name == "adulto" ? "Mostrar todo" : "Todos") : new FilterChoice(o.Value, o.Label))
            .ToList();
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
        foreach (var (param, key) in Params)
        {
            var options = Options(param);
            if (key == "type") options = options.Where(o => o.Value != "4").ToList(); // novelas de texto: no se descargan
            if (options.Count > 0) selects[key] = options;
        }
        var genres = Options("genero").Where(o => o.Value.Length > 0).ToList();
        return new CatalogFilters(selects, genres);
    }

    public CatalogPage ParseDirectory(string html, int page)
    {
        var doc = new HtmlDoc(html);
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>();
        foreach (var a in doc.Nodes("//div[@id='article-div']//a[@itemprop='url'][@href]"))
        {
            var href = HtmlDoc.Attr(a, "href")!;
            if (Recognize(href) != UrlKind.Series) continue; // novelas y enlaces que no son fichas
            var url = NormalizeUrl(href);
            if (!seen.Add(url)) continue;
            var title = doc.First([".//span[contains(@class,'_2uHIS')]", ".//img/@alt"], a) ?? "(sin título)";
            var cover = doc.First([".//img/@data-src", ".//img/@src"], a);
            var kind = doc.First(".//b", a);
            items.Add(new CatalogItem(null, url, title, cover is null ? null : UrlResolver.Resolve(cover, $"https://{domain}/"),
                kind switch { null => null, "oneshot" => "One shot", _ => char.ToUpperInvariant(kind[0]) + kind[1..] },
                null, null, null, null, null));
        }
        var hasNext = doc.Nodes($"//a[contains(@href, 'p={page + 1}')]").Count > 0;
        return new CatalogPage(page, items, hasNext, page > 1);
    }
}
