using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// Catálogo de AnimeBBG con su búsqueda avanzada (/obras/buscar/): una URL GET normal con
/// ?q=…&amp;demo[]=…&amp;origins[]=…&amp;status[]=…&amp;genres[]=…&amp;order=…&amp;page=N (la misma que su web pone en la barra
/// de direcciones), 20 por página. Las opciones salen de las fichas de filtro de esa página. Las obras para adultos
/// solo se ven con la sesión iniciada: no se ofrecen. Novedades: «Últimas actualizaciones › Publicados» de la portada
/// (la pestaña «Próximos» son capítulos programados y no cuenta).
/// </summary>
public sealed partial class AnimeBbgSource : ICatalogSource
{
    // Facetas del sitio → claves de Explorar.
    private static readonly (string Facet, string Key)[] Facets = [("origins", "type"), ("demo", "demography"), ("status", "status")];

    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 20);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        return _filters = ParseFilters(await HtmlAsync($"https://{Domain}/obras/buscar/", priority, ct));
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var html = await HtmlAsync(BuildBrowseUrl(query, Domain), priority, ct);
        if (_filters is null && ParseFilters(html) is { Genres.Count: > 0 } f) _filters = f;
        return ParseCatalog(html, Math.Max(1, query.Page), Domain);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string domain = "animebbg.net")
    {
        var parts = new List<string>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{key}={Uri.EscapeDataString(value.Trim())}");
        }
        Add("q", query.Title);
        Add("demo%5B%5D", query.Demography);
        Add("origins%5B%5D", query.Type);
        Add("status%5B%5D", query.Status);
        foreach (var g in query.Genres ?? []) Add("genres%5B%5D", g);
        if (query.OrderItem is { Length: > 0 } order && order != "relevance") Add("order", order);
        if (query.Page > 1) parts.Add($"page={query.Page}");
        return $"https://{domain}/obras/buscar/" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
    }

    /// <summary>Fichas de filtro (button.cf-chip[data-facet]) y la lista de orden de la búsqueda avanzada.</summary>
    public static CatalogFilters ParseFilters(string html)
    {
        var doc = new HtmlDoc(html);
        List<FilterChoice> Chips(string facet) => doc.Nodes($"//button[contains(@class,'cf-chip')][@data-facet='{facet}'][@data-value]")
            .Select(b => new FilterChoice(HtmlDoc.Attr(b, "data-value")!, HtmlDoc.Text(b))).Where(c => c.Label.Length > 0).DistinctBy(c => c.Value).ToList();
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
        foreach (var (facet, key) in Facets)
        {
            var chips = Chips(facet);
            if (chips.Count > 0) selects[key] = [new FilterChoice("", key == "demography" ? "Todas" : "Todos"), .. chips];
        }
        var order = doc.Nodes("//select[contains(@class,'js-searchSort')]/option")
            .Select(o => new FilterChoice(HtmlDoc.Attr(o, "value") ?? "", HtmlDoc.Text(o))).Where(o => o.Value.Length > 0).ToList();
        if (order.Count > 0) selects["order_item"] = order;
        return new CatalogFilters(selects, Chips("genres"));
    }

    [GeneratedRegex(@"(?<n>\d+)\s*cap", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterCount();

    /// <summary>Resultados de la búsqueda (div.search-comic): tipo, estado, demografía, capítulos, puntuación y aviso.</summary>
    public static CatalogPage ParseCatalog(string html, int page, string domain = "animebbg.net")
    {
        var doc = new HtmlDoc(html);
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>();
        foreach (var card in doc.Nodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' search-comic ')]"))
        {
            var href = doc.First(".//a[contains(@class,'search-comic-link')]/@href", card);
            if (href is null || SeriesRegex().Match(href.Split('?')[0]) is not { Success: true } m) continue;
            var id = m.Groups["id"].Value;
            if (!seen.Add(id)) continue;
            var meta = doc.Texts(".//div[contains(@class,'search-comic-meta')]/span", card);
            var chapters = meta.Select(t => ChapterCount().Match(t)).FirstOrDefault(x => x.Success);
            var score = doc.First(".//span[contains(@class,'search-comic-stat')][.//i[contains(@class,'fa-star')]]", card)?.Replace(',', '.');
            var warnings = doc.Texts(".//span[contains(@class,'abbgBib-row-pill-warn')]", card);
            items.Add(new CatalogItem(id, $"https://{domain}/obras/{m.Groups["slug"].Value}.{id}/",
                doc.First(".//a[contains(@class,'search-comic-link')]", card) ?? "(sin título)",
                SourceJson.CleanUrl(doc.First(".//picture//img/@src", card)),
                doc.First(".//span[contains(@class,'abbgBib-row-pill-origin')]", card),
                score is not null && double.TryParse(score, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? score : null,
                Status(doc.First(".//span[contains(@class,'abbgBib-row-pill-status')]", card)),
                chapters is not null ? int.Parse(chapters.Groups["n"].Value, CultureInfo.InvariantCulture) : null,
                doc.First(".//span[contains(@class,'abbgBib-row-pill-demo')]", card),
                MatureOf(warnings.Concat(doc.Texts(".//a[contains(@class,'abbgBib-row-tag')]", card)))));
        }
        var hasNext = doc.Nodes("//a[contains(@class,'pageNav-jump--next')]").Count > 0 || HasPage(doc, page + 1);
        return new CatalogPage(page, items, hasNext, page > 1);
    }

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await HtmlAsync($"https://{Domain}/", priority, ct), Domain);

    /// <summary>Tarjetas de «Publicados» (h2-upd-card): la obra y sus últimos capítulos con la fecha exacta (time/@datetime).</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(string html, string domain = "animebbg.net")
    {
        var doc = new HtmlDoc(html);
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>();
        foreach (var card in doc.Nodes("//div[@data-win='pub' and contains(@class,'h2-upd-grid')]//div[contains(concat(' ', normalize-space(@class), ' '), ' h2-upd-card ')]"))
        {
            var seriesHref = doc.First(".//h3[contains(@class,'h2-upd-title')]/a/@href", card);
            if (seriesHref is null || SeriesRegex().Match(seriesHref) is not { Success: true } sm) continue;
            var title = doc.First(".//h3[contains(@class,'h2-upd-title')]/a", card);
            var cover = SourceJson.CleanUrl(doc.First(".//picture//img/@src", card));
            var type = doc.First(".//span[contains(@class,'h2-upd-origin')]", card);
            foreach (var a in doc.Nodes(".//li[contains(@class,'h2-upd-ch')]/a[@href]", card))
            {
                var href = HtmlDoc.Attr(a, "href")!;
                if (ChapterRegex().Match(href) is not { Success: true } cm) continue;
                var number = Number(doc.First(".//span[@class='num']", a));
                var upload = cm.Groups["ch"].Value;
                if (number is null || !seen.Add(upload)) continue;
                // «2026-10-13T18:13:07-0600»: el día del propio sitio (los diez primeros caracteres).
                var date = doc.First(".//time/@datetime", a);
                var day = date is { Length: >= 10 } && DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d : (DateOnly?)null;
                output.Add(new LatestUpload(upload, $"https://{domain}{href}", title, type, number, null, DayText(day), cover,
                    sm.Groups["id"].Value, $"https://{domain}{seriesHref}", day));
            }
        }
        return output;
    }
}
