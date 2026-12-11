using System.Globalization;
using System.Text.Json.Nodes;
using Koma.Net;
using Koma.Manga.Sources.Common;

namespace Koma.Manga.Sources.MangaDex;

/// <summary>
/// Catálogo de MangaDex: obras con capítulos en español que se pueden leer (/manga con availableTranslatedLanguage y
/// hasAvailableChapters) y últimos capítulos en español (/chapter ordenado por readableAt). La API no da más de 10.000
/// resultados por búsqueda.
/// </summary>
public sealed partial class MangaDexSource : ICatalogSource
{
    public const int CatalogPageSize = 24;
    private const int MaxResults = 10_000;

    private CatalogFilters? _filters;

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: true, Latest: true, PageSize: CatalogPageSize,
        "Solo obras con capítulos en español (es-la y es) que se pueden leer; los retirados por licencia no aparecen. Datos de MangaDex; los créditos de cada capítulo son de su grupo de scanlation.");

    private static readonly IReadOnlyList<FilterChoice> Types = CatalogChoices.Of(("", "Todos"), ("manga", "Manga"), ("manhwa", "Manhwa"), ("manhua", "Manhua"));
    private static readonly IReadOnlyList<FilterChoice> Demographies = CatalogChoices.Of(("", "Todas"), ("shounen", "Shounen"), ("shoujo", "Shoujo"), ("seinen", "Seinen"), ("josei", "Josei"));
    private static readonly IReadOnlyList<FilterChoice> Statuses = CatalogChoices.Of(("", "Todos"), ("ongoing", "Publicándose"), ("completed", "Finalizado"), ("hiatus", "Pausado"), ("cancelled", "Cancelado"));
    private static readonly IReadOnlyList<FilterChoice> Orders = CatalogChoices.Of(("followedCount", "Más seguidas"), ("latestUploadedChapter", "Último capítulo subido"),
        ("rating", "Puntuación"), ("createdAt", "Añadidas al sitio"), ("title", "Alfabético"), ("relevance", "Relevancia (al buscar)"));
    private static readonly IReadOnlyList<FilterChoice> Directions = CatalogChoices.Of(("desc", "Descendente"), ("asc", "Ascendente"));

    /// <summary>Filtros fijos y las etiquetas de MangaDex (una petición la primera vez; se quedan en memoria).</summary>
    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        var filters = ParseTags(await JsonAsync($"{api}/manga/tag", priority, ct));
        return _filters = filters;
    }

    public static CatalogFilters ParseTags(JsonNode? root)
    {
        var es = StringComparer.Create(CultureInfo.GetCultureInfo("es-ES"), CompareOptions.IgnoreCase);
        // Formato (tira larga, a color…) y contenido (gore, sexual) no son géneros: se dejan fuera del filtro.
        var genres = root.Items("data")
            .Where(t => t.Str("attributes.group") is "genre" or "theme")
            .Select(t => (Id: t.Str("id"), Name: t.Str("attributes.name.en")))
            .Where(t => t.Id is not null && t.Name is not null)
            .Select(t => new FilterChoice(t.Id!, Genres.GetValueOrDefault(t.Name!, t.Name!)))
            .OrderBy(g => g.Label, es).ToList();
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>
        {
            ["type"] = Types, ["demography"] = Demographies, ["status"] = Statuses, ["order_item"] = Orders, ["order_dir"] = Directions,
        };
        return new CatalogFilters(selects, genres);
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        if ((page - 1) * CatalogPageSize >= MaxResults) return new CatalogPage(page, [], false, true);
        return ParseCatalog(await JsonAsync(BuildBrowseUrl(query, api), priority, ct), page);
    }

    public static string BuildBrowseUrl(CatalogQuery query, string api = "https://api.mangadex.org")
    {
        var page = Math.Max(1, query.Page);
        var parts = new List<string>
        {
            $"limit={CatalogPageSize}", $"offset={(page - 1) * CatalogPageSize}", "includes[]=cover_art",
            LanguageQuery("availableTranslatedLanguage"), "hasAvailableChapters=true",
            "contentRating[]=safe", "contentRating[]=suggestive", "contentRating[]=erotica",
        };
        if (!string.IsNullOrWhiteSpace(query.Title)) parts.Add("title=" + Uri.EscapeDataString(query.Title.Trim()));
        if (Pick(query.Status, Statuses) is { } status) parts.Add("status[]=" + status);
        if (Pick(query.Demography, Demographies) is { } demo) parts.Add("publicationDemographic[]=" + demo);
        switch (query.Type)
        {
            case "manga": parts.Add("originalLanguage[]=ja"); break;
            case "manhwa": parts.Add("originalLanguage[]=ko"); break;
            case "manhua": parts.Add("originalLanguage[]=zh"); parts.Add("originalLanguage[]=zh-hk"); break;
        }
        foreach (var g in (query.Genres ?? []).Where(IsUuid)) parts.Add("includedTags[]=" + g);
        foreach (var g in (query.ExcludeGenres ?? []).Where(IsUuid)) parts.Add("excludedTags[]=" + g);
        var order = Pick(query.OrderItem, Orders) ?? (string.IsNullOrWhiteSpace(query.Title) ? "followedCount" : "relevance");
        if (order == "relevance" && string.IsNullOrWhiteSpace(query.Title)) order = "followedCount";
        var dir = query.OrderDir is "asc" ? "asc" : "desc";
        if (order == "title" && query.OrderDir is null) dir = "asc";
        parts.Add($"order[{order}]={dir}");
        return $"{api}/manga?" + string.Join("&", parts);
    }

    private static string? Pick(string? value, IReadOnlyList<FilterChoice> allowed) =>
        !string.IsNullOrEmpty(value) && allowed.Any(c => c.Value == value) ? value : null;

    private static bool IsUuid(string s) => Guid.TryParse(s, out _);

    public static CatalogPage ParseCatalog(JsonNode? root, int page)
    {
        var items = new List<CatalogItem>();
        foreach (var m in root.Items("data"))
        {
            var id = m.Str("id");
            if (id is null) continue;
            var a = m.At("attributes");
            var cover = m.Items("relationships").FirstOrDefault(r => r.Str("type") == "cover_art")?.Str("attributes.fileName");
            items.Add(new CatalogItem(
                id,
                "https://mangadex.org/title/" + id,
                Localized(a.At("title")) ?? Localized(a.At("altTitles.0")) ?? "(sin título)",
                cover is null ? null : $"https://{ImageHost}/covers/{id}/{cover}.256.jpg",
                TypeOf(a.Str("originalLanguage")),
                null,
                StatusOf(a.Str("status")),
                null,
                DemographyOf(a.Str("publicationDemographic")),
                a.Str("contentRating") == "erotica" ? "+18" : null));
        }
        var total = (int)Math.Min(root.Long("total") ?? 0, MaxResults);
        var offset = (int)(root.Long("offset") ?? (page - 1) * CatalogPageSize);
        return new CatalogPage(page, items, offset + items.Count < total, page > 1);
    }

    // ------------------------------------------------------------ últimas subidas

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 5);
        var url = $"{api}/chapter?limit=100&offset={(page - 1) * 100}&{LanguageQuery("translatedLanguage")}&order[readableAt]=desc" +
                  "&includes[]=scanlation_group&includes[]=manga" +
                  "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic";
        return ParseLatest(await JsonAsync(url, priority, ct));
    }

    public static IReadOnlyList<LatestUpload> ParseLatest(JsonNode? root)
    {
        var output = new List<LatestUpload>();
        foreach (var c in root.Items("data"))
        {
            var a = c.At("attributes");
            var id = c.Str("id");
            if (id is null || a.Str("externalUrl") is not null || a.Bool("isUnavailable") || a.Long("pages") is 0) continue;
            var manga = c.Items("relationships").FirstOrDefault(r => r.Str("type") == "manga");
            var mangaId = manga?.Str("id");
            if (mangaId is null) continue;
            var day = SourceJson.Day(a.Str("readableAt") ?? a.Str("publishAt"));
            output.Add(new LatestUpload(
                id, "https://mangadex.org/chapter/" + id, Localized(manga.At("attributes.title")), null, a.Str("chapter") ?? "0", ScanOf(c),
                day, null, mangaId, "https://mangadex.org/title/" + mangaId,
                DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null));
        }
        return output;
    }

    private static string TypeOf(string? language) => language switch { "ko" => "Manhwa", "zh" or "zh-hk" => "Manhua", _ => "Manga" };

    private static string? StatusOf(string? status) => status switch
    {
        "ongoing" => "Publicándose", "completed" => "Finalizado", "hiatus" => "Pausado", "cancelled" => "Cancelado", _ => null,
    };

    private static string? DemographyOf(string? demo) => demo switch
    {
        "shounen" => "Shounen", "shoujo" => "Shoujo", "seinen" => "Seinen", "josei" => "Josei", _ => null,
    };
}
