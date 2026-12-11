using System.Globalization;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Madara;

/// <summary>
/// Catálogo de un sitio Madara con la búsqueda del propio tema (?s=…&amp;post_type=wp-manga&amp;m_orderby=…): con el texto
/// vacío lista todas las series en el orden pedido. Las tarjetas traen el último capítulo y su fecha: con el orden
/// «latest» sirven de «últimas subidas» para Novedades.
/// </summary>
public sealed partial class MadaraSource : ICatalogSource
{
    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 10);

    private static readonly CatalogFilters Filters = new(new Dictionary<string, IReadOnlyList<FilterChoice>>
    {
        ["order_item"] = CatalogChoices.Of(("latest", "Última actualización"), ("alphabet", "Alfabético"), ("rating", "Puntuación"),
            ("trending", "Tendencia"), ("views", "Más vistas"), ("new-manga", "Nuevas")),
    }, []);

    public Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        Task.FromResult(Filters);

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var r = await web.GetAsync(BuildBrowseUrl(query, site.BaseUrl), priority: priority, ct: ct);
        if (r.IsChallenge) throw Blocked(r);
        // Pasada la última página, WordPress responde 404: no hay más.
        if (r.Status == 404 && page > 1) return new CatalogPage(page, [], false, true);
        if (!r.Ok) throw new SourceException(r.Describe(), null, r.Status) { RetryAfterSeconds = r.RetryAfterSeconds };
        return ParseCatalog(r.Text, page, CatalogFeatures.PageSize);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string baseUrl)
    {
        var root = baseUrl.TrimEnd('/');
        var page = Math.Max(1, query.Page);
        var order = Filters.Of("order_item").Any(c => c.Value == query.OrderItem) ? query.OrderItem! : "latest";
        if (!string.IsNullOrWhiteSpace(query.Title) && query.OrderItem is null) order = "";
        return $"{root}/{(page > 1 ? $"page/{page}/" : "")}?s={Uri.EscapeDataString(query.Title?.Trim() ?? "")}&post_type=wp-manga" +
               (order.Length > 0 ? "&m_orderby=" + order : "");
    }

    /// <summary>Tarjetas de la búsqueda (c-tabs-item__content) o del listado (page-item-detail).</summary>
    public static CatalogPage ParseCatalog(string html, int page, int pageSize = 10)
    {
        var items = new List<CatalogItem>();
        foreach (var card in Cards(html))
        {
            items.Add(new CatalogItem(card.PostId, card.Url, card.Title, card.Cover, null, card.Score, StatusOf(card.Status), null, null, null));
        }
        return new CatalogPage(page, items, items.Count >= pageSize, page > 1);
    }

    /// <summary>El tema escribe el estado en inglés («OnGoing», «Completed»…).</summary>
    public static string? StatusOf(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "ongoing" or "on going" => "Publicándose",
        "completed" or "complete" or "end" => "Finalizado",
        "on hold" or "hiatus" => "Pausado",
        "canceled" or "cancelled" or "dropped" => "Cancelado",
        _ => status.Trim(),
    };

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default)
    {
        if (page > 3) return [];
        var r = await web.GetAsync(BuildBrowseUrl(new CatalogQuery(OrderItem: "latest", Page: page), site.BaseUrl), priority: priority, ct: ct);
        if (r.IsChallenge) throw Blocked(r);
        if (!r.Ok) throw new SourceException("No se pudieron leer las últimas actualizaciones: " + r.Describe(), null, r.Status) { RetryAfterSeconds = r.RetryAfterSeconds };
        return ParseLatest(r.Text, site.Name);
    }

    /// <summary>El último capítulo de cada tarjeta (con el orden «latest», las series actualizadas más recientemente).</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(string html, string? scan = null)
    {
        var output = new List<LatestUpload>();
        foreach (var card in Cards(html))
        {
            foreach (var (url, text, date) in card.Chapters)
            {
                var segment = new Uri(url).AbsolutePath.TrimEnd('/').Split('/').Last();
                var number = NumberOf(text) ?? NumberOf(segment.Replace('-', ' '));
                if (number is null) continue;
                var day = DateOf(date) ?? SourceJson.Day(date);
                output.Add(new LatestUpload(url, url, card.Title, null, number, scan, day, card.Cover, card.PostId, card.Url,
                    DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null));
            }
        }
        return output;
    }

    private sealed record Card(string Url, string Title, string? Cover, string? PostId, string? Score, string? Status, List<(string Url, string Text, string? Date)> Chapters);

    private static List<Card> Cards(string html)
    {
        var doc = new HtmlDoc(html);
        var output = new List<Card>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = doc.Nodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' c-tabs-item__content ')]"
                            + " | //div[contains(concat(' ', normalize-space(@class), ' '), ' page-item-detail ')]");
        foreach (var node in nodes)
        {
            var href = doc.First([".//div[contains(@class,'post-title')]//a/@href", ".//div[contains(@class,'tab-thumb') or contains(@class,'item-thumb')]//a/@href"], node);
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) continue;
            var url = u.AbsoluteUri;
            if (!seen.Add(url.TrimEnd('/'))) continue;
            var title = doc.First([".//div[contains(@class,'post-title')]//a", ".//a/@title"], node) ?? "(sin título)";
            var cover = doc.First([".//img/@data-src", ".//img/@data-lazy-src", ".//img/@src"], node);
            var chapters = new List<(string, string, string?)>();
            // Listado: varias «chapter-item»; búsqueda: un solo «latest-chap» con la fecha en «post-on».
            foreach (var item in doc.Nodes(".//div[contains(@class,'chapter-item')]", node))
            {
                if (doc.First(".//a/@href", item) is { } ch && doc.First(".//a", item) is { } text)
                    chapters.Add((UrlResolver.Resolve(ch, url), text, doc.First(".//span[contains(@class,'post-on')]", item)));
            }
            if (chapters.Count == 0 && doc.First(".//*[contains(@class,'latest-chap')]//a/@href", node) is { } latest)
            {
                chapters.Add((UrlResolver.Resolve(latest, url), doc.First(".//*[contains(@class,'latest-chap')]//a", node) ?? "",
                    doc.First(".//*[contains(@class,'post-on')]//span", node) ?? doc.First(".//*[contains(@class,'post-on')]", node)));
            }
            output.Add(new Card(url, title, SourceJson.CleanUrl(cover), doc.First(".//*[@data-post-id]/@data-post-id", node),
                doc.First(".//span[contains(@class,'score')]", node),
                doc.First(".//div[contains(@class,'mg_status')]//div[contains(@class,'summary-content')]", node), chapters));
        }
        return output;
    }
}
