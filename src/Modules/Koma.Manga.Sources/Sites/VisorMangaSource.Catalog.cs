using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// Catálogo de VisorManga: /biblioteca?page=N (28 por página), la búsqueda de su cabecera (/biblioteca?search=…) y los
/// géneros de la barra lateral (/genero/{slug}, uno a la vez y sin combinarse con la búsqueda). Novedades: «Últimos
/// capítulos agregados» de la portada (sin fecha).
/// </summary>
public sealed partial class VisorMangaSource : ICatalogSource
{
    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 28,
        "VisorManga filtra por un género a la vez y la búsqueda por título no se combina con el género.", SingleGenre: true);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        return _filters = ParseFilters(await HtmlAsync($"https://{Domain}/biblioteca", priority, ct));
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var html = await HtmlAsync(BuildBrowseUrl(query, Domain), priority, ct);
        if (_filters is null && ParseFilters(html) is { Genres.Count: > 0 } f) _filters = f;
        return ParseCatalog(html, Math.Max(1, query.Page), Domain);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string domain = "visormanga.com")
    {
        var page = Math.Max(1, query.Page);
        if (!string.IsNullOrWhiteSpace(query.Title))
            return $"https://{domain}/biblioteca?search={Uri.EscapeDataString(query.Title.Trim())}" + (page > 1 ? $"&page={page}" : "");
        var path = query.Genres is { Count: > 0 } g ? "genero/" + Uri.EscapeDataString(g[0]) : "biblioteca";
        return $"https://{domain}/{path}" + (page > 1 ? $"?page={page}" : "");
    }

    /// <summary>Los géneros de la barra lateral (enlaces /genero/{slug}).</summary>
    public static CatalogFilters ParseFilters(string html)
    {
        var doc = new HtmlDoc(html);
        var genres = new List<FilterChoice>();
        foreach (var a in doc.Nodes("//a[contains(@href,'/genero/')]"))
        {
            var slug = HtmlDoc.Attr(a, "href")?.TrimEnd('/').Split('/')[^1];
            var label = HtmlDoc.Text(a);
            if (!string.IsNullOrEmpty(slug) && label.Length > 0 && genres.All(x => x.Value != slug)) genres.Add(new FilterChoice(slug, label));
        }
        return new CatalogFilters(new Dictionary<string, IReadOnlyList<FilterChoice>>(), genres.OrderBy(x => x.Label, StringComparer.CurrentCulture).ToList());
    }

    /// <summary>Tarjetas de la biblioteca (div.manga_portada con un enlace a la ficha; la barra lateral no cuenta).</summary>
    public static CatalogPage ParseCatalog(string html, int page, string domain = "visormanga.com")
    {
        var doc = new HtmlDoc(html);
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.Nodes("//div[contains(@class,'manga_portada')]//a[contains(@href,'/manga/')]"))
        {
            if (!Uri.TryCreate(HtmlDoc.Attr(a, "href"), UriKind.Absolute, out var u) || SeriesRegex().Match(u.AbsolutePath) is not { Success: true } m) continue;
            var slug = m.Groups["slug"].Value;
            if (!seen.Add(slug)) continue;
            items.Add(new CatalogItem(slug, $"https://{domain}/manga/{slug}",
                doc.First([".//span[contains(@class,'chapter-title-updated')]", "@title"], a) ?? "(sin título)",
                SourceJson.CleanUrl(doc.First(".//img/@src", a)), doc.First(".//span[contains(@class,'manga-type-updated')]", a),
                null, null, null, null, null));
        }
        return new CatalogPage(page, items, HasPage(doc, page + 1), page > 1);
    }

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await HtmlAsync($"https://{Domain}/", priority, ct), Domain);

    /// <summary>«Últimos capítulos agregados» de la portada: /leer/{slug}-{número}, la serie es /manga/{slug}.</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(string html, string domain = "visormanga.com")
    {
        var doc = new HtmlDoc(html);
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.Nodes("//div[contains(@class,'last-chapters-content')]//a[contains(@href,'/leer/')]"))
        {
            if (!Uri.TryCreate(HtmlDoc.Attr(a, "href"), UriKind.Absolute, out var u) || ChapterRegex().Match(u.AbsolutePath) is not { Success: true } m) continue;
            var number = Number(m.Groups["n"].Value);
            var upload = u.AbsolutePath.Trim('/')["leer/".Length..];
            if (number is null || !seen.Add(upload)) continue;
            var slug = m.Groups["slug"].Value;
            output.Add(new LatestUpload(upload, $"https://{domain}/leer/{upload}",
                doc.First([".//span[contains(@class,'chapter-title-updated')]", "@title"], a), null, number, null, null,
                SourceJson.CleanUrl(doc.First(".//img/@src", a)), slug, $"https://{domain}/manga/{slug}"));
        }
        return output;
    }
}
