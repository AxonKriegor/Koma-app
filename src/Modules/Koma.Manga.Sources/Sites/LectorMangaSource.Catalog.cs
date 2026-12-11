using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// Catálogo de LectorManga: /comics?page=N (24 por página) con su búsqueda (?search=…) y los filtros que su servidor
/// entiende sin JavaScript: un género (?genres={nombre}, el formato de su propia paginación) o un estado (?statuses=…),
/// no los dos a la vez (juntos responde 502). El orden de su web (?sort=) no lo aplica el servidor: no se ofrece.
/// Novedades: «Nuevos Capítulos» de la portada (24 series con sus últimos capítulos y la antigüedad: «32s», «9d»…).
/// </summary>
public sealed partial class LectorMangaSource : ICatalogSource
{
    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 24,
        "LectorManga admite un solo filtro a la vez: la búsqueda, un género o el estado (en ese orden de prioridad).", SingleGenre: true);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        return _filters = ParseFilters(await HtmlAsync($"https://{Domain}/comics", priority, ct));
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var html = await HtmlAsync(BuildBrowseUrl(query, Domain), priority, ct);
        if (_filters is null && ParseFilters(html) is { Genres.Count: > 0 } f) _filters = f;
        return ParseCatalog(html, Math.Max(1, query.Page), Domain);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string domain = "lector-mangas.lat")
    {
        var page = Math.Max(1, query.Page);
        var filter = !string.IsNullOrWhiteSpace(query.Title) ? "search=" + Uri.EscapeDataString(query.Title.Trim())
            : query.Genres is { Count: > 0 } g ? "genres=" + Uri.EscapeDataString(g[0])
            : !string.IsNullOrWhiteSpace(query.Status) ? "statuses=" + Uri.EscapeDataString(query.Status)
            : null;
        var parts = new[] { page > 1 ? $"page={page}" : null, filter }.Where(p => p is not null).ToList();
        return $"https://{domain}/comics" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
    }

    /// <summary>Opciones del modal «Filtrar cómics» (casillas de géneros y estados).</summary>
    public static CatalogFilters ParseFilters(string html)
    {
        var doc = new HtmlDoc(html);
        List<FilterChoice> Boxes(string css) => doc.Nodes($"//input[contains(@class,'{css}')]")
            .Select(i => (Value: HtmlDoc.Attr(i, "data-label") ?? HtmlDoc.Attr(i, "value"), Label: HtmlDoc.Attr(i, "data-label") ?? HtmlDoc.Attr(i, "value")))
            .Where(i => i.Value is not null).Select(i => new FilterChoice(i.Value!, i.Label!)).DistinctBy(c => c.Value).ToList();
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
        var statuses = Boxes("filter-status-checkbox");
        if (statuses.Count > 0) selects["status"] = [new FilterChoice("", "Todos"), .. statuses];
        // La paginación del sitio filtra por el nombre del género («genres=Romance»), no por su slug.
        return new CatalogFilters(selects, Boxes("filter-genre-checkbox"));
    }

    [GeneratedRegex(@"(?<n>\d+)\s*Cap", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterCount();

    /// <summary>Tarjetas de .manga-grid: portada, estado, nº de capítulos, puntuación y los primeros géneros.</summary>
    public static CatalogPage ParseCatalog(string html, int page, string domain = "lector-mangas.lat")
    {
        var doc = new HtmlDoc(html);
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in doc.Nodes("//div[contains(@class,'manga-grid')]/div[.//a[contains(@class,'card-cover-link')]]"))
        {
            var href = doc.First(".//a[contains(@class,'card-cover-link')]/@href", card);
            if (href is null || SeriesRegex().Match(href) is not { Success: true } m) continue;
            var slug = m.Groups["slug"].Value;
            if (!seen.Add(slug)) continue;
            var genres = doc.Texts(".//a[contains(@href,'/comics/genre/')]", card);
            var chapters = doc.Texts(".//div[contains(@class,'text-caption')]", card).Select(t => ChapterCount().Match(t)).FirstOrDefault(x => x.Success);
            var score = doc.First(".//div[contains(@class,'stats-icons')]/div[1]//span[contains(@class,'text-caption')]", card);
            items.Add(new CatalogItem(slug, $"https://{domain}/comics/{slug}",
                doc.First([".//a[contains(@class,'card-cover-link')]/@title", ".//a[contains(@class,'zs-link')]"], card) ?? "(sin título)",
                SourceJson.CleanUrl(doc.First(".//img[contains(@class,'card-cover-img')]/@src", card)), null,
                score is not null && double.TryParse(score, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? score : null,
                Status(doc.First(".//div[contains(@class,'status-overlay')]//a", card)),
                chapters is not null ? int.Parse(chapters.Groups["n"].Value, CultureInfo.InvariantCulture) : null,
                null, MatureOf(genres)));
        }
        var hasNext = doc.Nodes("//a[@aria-label='Next page']").Count > 0;
        return new CatalogPage(page, items, hasNext, page > 1);
    }

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await HtmlAsync($"https://{Domain}/", priority, ct), DateTimeOffset.Now, Domain);

    [GeneratedRegex(@"url\('(?<u>[^']+)'\)")]
    private static partial Regex BackgroundUrl();

    /// <summary>«Nuevos Capítulos» de la portada (vista de tarjetas, #nr-grid-view): cada serie con sus últimos capítulos.</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(string html, DateTimeOffset now, string domain = "lector-mangas.lat")
    {
        var doc = new HtmlDoc(html);
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in doc.Nodes("//div[@id='nr-grid-view']//div[@data-manga-slug]"))
        {
            var slug = HtmlDoc.Attr(card, "data-manga-slug")!;
            var title = doc.First(".//div[contains(@class,'nr-card-info')]/a", card);
            var style = doc.First(".//div[contains(@class,'v-image__image')]/@style", card);
            var cover = style is not null && BackgroundUrl().Match(style) is { Success: true } bm ? SourceJson.CleanUrl(bm.Groups["u"].Value) : null;
            foreach (var a in doc.Nodes(".//a[contains(@class,'nr-chapter-btn')]", card))
            {
                var href = HtmlDoc.Attr(a, "href");
                if (href is null || ChapterRegex().Match(href) is not { Success: true } m) continue;
                var number = Number(m.Groups["n"].Value);
                var upload = $"{m.Groups["slug"].Value}-{m.Groups["n"].Value}";
                if (number is null || !seen.Add(upload)) continue;
                var day = DayOf(doc.First(".//div[contains(@class,'text-caption')]", a), now);
                output.Add(new LatestUpload(upload, $"https://{domain}{href}", title, null, number, null, DayText(day), cover,
                    slug, $"https://{domain}/comics/{slug}", day));
            }
        }
        return output;
    }
}
