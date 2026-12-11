using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// Catálogo de LeerCapitulo: el formulario de /manga/ (?q=…&amp;genre=…&amp;type=…&amp;status=…&amp;sort=…&amp;page=N, 30 por
/// página; todos los filtros se combinan). Las opciones se leen del propio formulario (un género a la vez).
/// Novedades: «Últimos capítulos agregados» de la portada (unas 90 series con sus capítulos y la antigüedad: «5 mins»).
/// </summary>
public sealed partial class LeerCapituloSource : ICatalogSource
{
    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 30, SingleGenre: true);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        return _filters = ParseFilters(await HtmlAsync($"https://www.{Domain}/manga/", priority, ct));
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var html = await HtmlAsync(BuildBrowseUrl(query, Domain), priority, ct);
        if (_filters is null && ParseFilters(html) is { Genres.Count: > 0 } f) _filters = f;
        return ParseCatalog(html, Math.Max(1, query.Page), Domain);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string domain = "leercapitulo.co")
    {
        var page = Math.Max(1, query.Page);
        var parts = new List<string>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{key}={Uri.EscapeDataString(value.Trim())}");
        }
        Add("q", query.Title);
        Add("genre", query.Genres is { Count: > 0 } g ? g[0] : null);
        Add("type", query.Type);
        Add("status", query.Status);
        Add("sort", query.OrderItem is "za" ? "za" : null);
        if (page > 1) parts.Add($"page={page}");
        return $"https://www.{domain}/manga/" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
    }

    [GeneratedRegex(@"[?&](?<k>genre|type|status)=(?<v>[^&]+)")]
    private static partial Regex OptionValue();

    /// <summary>
    /// Opciones del formulario de /manga/. Las listas guardan una URL («/manga/?genre=action»): el valor es lo que va tras
    /// el «=». Los estados vienen en inglés y se muestran con las palabras de la app.
    /// </summary>
    public static CatalogFilters ParseFilters(string html)
    {
        var doc = new HtmlDoc(html);
        List<FilterChoice> Options(string name) => doc.Nodes($"//form[@data-filter-form]//select[@name='{name}']/option")
            .Select(o => (Value: HtmlDoc.Attr(o, "value") ?? "", Label: HtmlDoc.Text(o)))
            .Select(o => o.Value.Length == 0 ? new FilterChoice("", o.Label)
                : OptionValue().Match(o.Value) is { Success: true } m ? new FilterChoice(Uri.UnescapeDataString(m.Groups["v"].Value), o.Label)
                : new FilterChoice(o.Value, o.Label))
            .DistinctBy(o => o.Value).ToList();
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
        if (Options("type") is { Count: > 0 } types) selects["type"] = types;
        if (Options("status") is { Count: > 0 } statuses)
            selects["status"] = statuses.Select(s => s.Value.Length == 0 ? s : s with { Label = Status(s.Label) ?? s.Label }).ToList();
        if (Options("sort") is { Count: > 0 } sort) selects["order_item"] = sort;
        return new CatalogFilters(selects, Options("genre").Where(o => o.Value.Length > 0).ToList());
    }

    /// <summary>Tarjetas article.lc-card: portada, tipo, último capítulo y estado.</summary>
    public static CatalogPage ParseCatalog(string html, int page, string domain = "leercapitulo.co")
    {
        var doc = new HtmlDoc(html);
        var pageUrl = $"https://www.{domain}/manga/";
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in doc.Nodes("//article[contains(@class,'lc-card')]"))
        {
            var href = doc.First([".//a[contains(@class,'lc-card-name')]/@href", ".//a[contains(@class,'lc-card-cover')]/@href"], card);
            if (href is null || Absolute(href, pageUrl) is not { } url || SeriesRegex().Match(new Uri(url).AbsolutePath) is not { Success: true } m) continue;
            var id = m.Groups["id"].Value;
            if (!seen.Add(id)) continue;
            var type = doc.First(".//span[contains(@class,'lc-card-badge')]", card);
            items.Add(new CatalogItem(id, $"https://www.{domain}{new Uri(url).AbsolutePath.TrimEnd('/')}/",
                doc.First(".//a[contains(@class,'lc-card-name')]", card) ?? "(sin título)",
                Absolute(doc.First(".//a[contains(@class,'lc-card-cover')]//img/@src", card), pageUrl),
                type is null ? null : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(type.ToLowerInvariant()), null,
                Status(doc.First(".//div[contains(@class,'lc-card-body')]/span[contains(@class,'lc-muted')]", card)), null, null, null));
        }
        return new CatalogPage(page, items, HasPage(doc, page + 1), page > 1);
    }

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await HtmlAsync($"https://www.{Domain}/", priority, ct), DateTimeOffset.Now, Domain);

    /// <summary>«Últimos capítulos agregados» de la portada (article.lc-release): la serie y sus capítulos recientes.</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(string html, DateTimeOffset now, string domain = "leercapitulo.co")
    {
        var doc = new HtmlDoc(html);
        var pageUrl = $"https://www.{domain}/";
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in doc.Nodes("//article[contains(@class,'lc-release')]"))
        {
            var seriesUrl = Absolute(doc.First(".//a[contains(@class,'lc-release-title')]/@href", card), pageUrl);
            var title = doc.First(".//a[contains(@class,'lc-release-title')]", card);
            var cover = Absolute(doc.First(".//a[contains(@class,'lc-release-cover')]//img/@src", card), pageUrl);
            foreach (var li in doc.Nodes(".//ul[contains(@class,'lc-chapter-list')]/li", card))
            {
                var href = doc.First(".//a[contains(@class,'lc-chapter-link')]/@href", li);
                if (href is null || ChapterRegex().Match(href) is not { Success: true } m) continue;
                var number = Number(m.Groups["n"].Value);
                var upload = $"{m.Groups["id"].Value}-{m.Groups["n"].Value}";
                if (number is null || !seen.Add(upload)) continue;
                var day = DayOf(doc.First(".//span[contains(@class,'lc-chapter-time')]", li), now);
                output.Add(new LatestUpload(upload, Absolute(href, pageUrl)!, title, null, number, null, DayText(day), cover,
                    m.Groups["id"].Value, seriesUrl, day));
            }
        }
        return output;
    }
}
