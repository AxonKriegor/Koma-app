using System.Globalization;
using System.Text.Json.Nodes;
using Koma.Net;
using Koma.Manga.Sources.Common;

namespace Koma.Manga.Sources.ManhwaWeb;

/// <summary>
/// Catálogo de ManhwaWeb con la misma API que usa su web: /manhwa/library (30 por página, la primera es la 0) y
/// /latest/new-manhwa (últimos capítulos). Las novelas de texto no se muestran: no se pueden descargar.
/// </summary>
public sealed partial class ManhwaWebSource : ICatalogSource
{
    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: 30);

    private static readonly CatalogFilters Filters = new(new Dictionary<string, IReadOnlyList<FilterChoice>>
    {
        ["type"] = CatalogChoices.Of(("", "Todos"), ("manhwa", "Manhwa"), ("manga", "Manga"), ("manhua", "Manhua")),
        ["demography"] = CatalogChoices.Of(("", "Todas"), ("seinen", "Seinen"), ("shonen", "Shonen"), ("josei", "Josei"), ("shojo", "Shojo")),
        ["status"] = CatalogChoices.Of(("", "Todos"), ("publicandose", "Publicándose"), ("finalizado", "Finalizado")),
        ["adult"] = CatalogChoices.Of(("", "Todo"), ("no", "Sin +18"), ("si", "Solo +18")),
        ["order_item"] = CatalogChoices.Of(("creacion", "Añadidas al sitio"), ("alfabetico", "Alfabético")),
        ["order_dir"] = CatalogChoices.Of(("desc", "Descendente"), ("asc", "Ascendente")),
    }, []);

    public Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        Task.FromResult(Filters);

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        ParseLibrary(await JsonAsync(BuildBrowseUrl(query, api), priority, ct), Math.Max(1, query.Page), domain);

    public static string BuildBrowseUrl(CatalogQuery query, string api = "https://manhwawebbackend-production.up.railway.app")
    {
        static string Q(string? v, string key) =>
            Filters.Of(key).Any(c => c.Value == v) ? Uri.EscapeDataString(v ?? "") : "";
        var order = Filters.Of("order_item").Any(c => c.Value == query.OrderItem) ? query.OrderItem! : "creacion";
        var dir = query.OrderDir is "asc" ? "asc" : "desc";
        return $"{api}/manhwa/library?buscar={Uri.EscapeDataString(query.Title?.Trim() ?? "")}&estado={Q(query.Status, "status")}&tipo={Q(query.Type, "type")}" +
               $"&erotico={Q(query.Adult, "adult")}&demografia={Q(query.Demography, "demography")}&order_item={order}&order_dir={dir}" +
               $"&page={Math.Max(1, query.Page) - 1}&generes=";
    }

    public static CatalogPage ParseLibrary(JsonNode? root, int page, string domain = "manhwaweb.com")
    {
        var items = new List<CatalogItem>();
        foreach (var s in root.Items("data"))
        {
            var id = s.Str("real_id") ?? s.Str("_id");
            var type = s.Str("_tipo");
            if (id is null || type is "novela" or "novel") continue;
            items.Add(new CatalogItem(
                id, $"https://{domain}/manhwa/{id}", s.Str("name_esp") ?? s.Str("the_real_name") ?? id, SourceJson.CleanUrl(s.Str("_imagen")),
                type is null ? null : char.ToUpperInvariant(type[0]) + type[1..], null,
                s.Str("_status") switch { "publicandose" => "Publicándose", "finalizado" => "Finalizado", "pausado" => "Pausado", var x => x },
                s.Long("_numero_cap") is > 0 and var n ? (int)n : null, Demography(s.Str("_demografi")), s.Str("_erotico") == "si" ? "+18" : null));
        }
        return new CatalogPage(page, items, root.Bool("next"), page > 1);
    }

    private static string? Demography(string? d) => d switch
    {
        null => null, "shonen" => "Shonen", "seinen" => "Seinen", "josei" => "Josei", "shojo" => "Shojo",
        _ => char.ToUpperInvariant(d[0]) + d[1..],
    };

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await JsonAsync($"{api}/latest/new-manhwa", priority, ct), domain);

    /// <summary>Los últimos capítulos (las listas «_manhwas» y «manhwas_esp»; las RAW sin traducir no).</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(JsonNode? root, string domain = "manhwaweb.com")
    {
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>();
        foreach (var e in root.Items("manhwas._manhwas").Concat(root.Items("manhwas.manhwas_esp")))
        {
            var id = e.Str("id_manhwa") ?? e.Str("id_rel");
            var chapter = e.Str("chapter");
            if (id is null || chapter is null || e.Str("_tipo") is "novela" or "novel" || !seen.Add(id + "-" + chapter)) continue;
            var day = SourceJson.DayFromMillis(e.Long("create"));
            output.Add(new LatestUpload(
                $"{id}-{chapter}", $"https://{domain}/leer/{id}-{chapter}", e.Str("name_manhwa")?.Trim(), e.Str("_tipo"), chapter, e.Str("gru_name"),
                day, SourceJson.CleanUrl(e.Str("img")), id, $"https://{domain}/manhwa/{id}",
                DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null));
        }
        return output;
    }
}
