using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Sites;

namespace Koma.Manga.Sources.VisorJpg;

/// <summary>
/// Catálogo de VisorJPG con su API pública: <c>api.visorjpg.lat/search?perPage=28&amp;name=…&amp;genres[]=…</c>, paginada con
/// cursor (cada respuesta trae el de la página siguiente; se guardan para poder pedir la página N). Los géneros salen de la
/// función remota de su web (<c>/_app/remote/…/getGenres</c>): su nombre cambia si el sitio se actualiza, y entonces Explorar
/// sigue sin la lista de géneros. Novedades: <c>/home/lastest-updates</c> (12 series con sus 4 últimos capítulos).
/// </summary>
public sealed partial class VisorJpgSource : ICatalogSource
{
    public const int PerPage = 28;

    /// <summary>Función remota de SvelteKit que lista los géneros (la que usa /series del sitio, octubre de 2026).</summary>
    private const string GenresFunction = "xkl77u/getGenres";

    private CatalogFilters? _filters;
    private readonly ConcurrentDictionary<string, string> _cursors = new(StringComparer.Ordinal);

    public CatalogFeatures CatalogFeatures { get; } = new(Search: true, ExcludeGenres: false, Latest: true, PageSize: PerPage);

    public async Task<CatalogFilters> FiltersAsync(bool refresh = false, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!refresh && _filters is { } known) return known;
        var r = await web.GetAsync($"https://{domain}/_app/remote/{GenresFunction}", new Dictionary<string, string> { ["Referer"] = $"https://{domain}/series" },
            "application/json", priority, ct);
        if (r.IsChallenge) throw new SourceException(r.Describe(), null, r.Status) { IsBlocked = true };
        // Sin la lista (la función cambió de nombre): el catálogo funciona igual, solo sin géneros.
        return _filters = r.Ok ? ParseGenres(r.Text) : CatalogChoices.Empty;
    }

    /// <summary>Respuesta de la función remota: <c>{"type":"result","result":"&lt;devalue&gt;"}</c> con la lista de géneros.</summary>
    public static CatalogFilters ParseGenres(string json)
    {
        var result = SourceJson.Parse(json).Str("result");
        var genres = (result is null ? null : NuxtPayload.Resolve(result)).Items()
            .Select(g => (Slug: g.Str("slug"), Name: g.Str("name"))).Where(g => g.Slug is not null && g.Name is not null)
            .Select(g => new FilterChoice(g.Slug!, g.Name!)).DistinctBy(g => g.Value).OrderBy(g => g.Label, StringComparer.CurrentCulture).ToList();
        return new CatalogFilters(new Dictionary<string, IReadOnlyList<FilterChoice>>(), genres);
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        // El cursor de la página pedida: lo dejó la anterior; si falta, se recorre desde la última conocida (máx. 50).
        var from = page;
        while (from > 1 && !_cursors.ContainsKey(CursorKey(query, from))) from--;
        if (page - from > 50) throw new SourceException("VisorJPG pagina con cursor: vuelve a la primera página y avanza desde ahí.");
        CatalogPage? result = null;
        for (var p = from; p <= page; p++)
        {
            var cursor = p > 1 ? _cursors.GetValueOrDefault(CursorKey(query, p)) : null;
            var root = await JsonAsync(BuildBrowseUrl(query, cursor, Api), priority, ct);
            result = ParseCatalog(root, p, domain);
            if (NextCursor(root) is { } next) _cursors[CursorKey(query, p + 1)] = next;
            else if (p < page) return new CatalogPage(page, [], false, true);
        }
        return result!;
    }

    private static string CursorKey(CatalogQuery q, int page) =>
        $"{q.Title?.Trim().ToLowerInvariant()}|{string.Join(",", (q.Genres ?? []).Order(StringComparer.Ordinal))}|{page}";

    public static string BuildBrowseUrl(CatalogQuery query, string? cursor = null, string api = "https://api.visorjpg.lat")
    {
        var url = $"{api}/search?perPage={PerPage}";
        if (!string.IsNullOrWhiteSpace(query.Title)) url += "&name=" + Uri.EscapeDataString(query.Title.Trim());
        foreach (var g in query.Genres ?? []) url += "&genres%5B%5D=" + Uri.EscapeDataString(g);
        if (!string.IsNullOrEmpty(cursor)) url += "&cursor=" + Uri.EscapeDataString(cursor);
        return url;
    }

    public static string? NextCursor(JsonNode? root) => root.Str("next_cursor");

    /// <summary>Resultados de /search: id, nombre, slug, tipo, portada y sus primeros géneros («limited_genres»).</summary>
    public static CatalogPage ParseCatalog(JsonNode? root, int page, string domain = "visorjpg.lat")
    {
        var items = new List<CatalogItem>();
        foreach (var s in root.Items("data"))
        {
            if (s.Str("id") is not { } id || s.Str("slug") is not { } slug) continue;
            var genres = s.Items("limited_genres").SelectMany(g => new[] { g.Str("name"), g.Str("slug") });
            items.Add(new CatalogItem(id, $"https://{domain}/series/{slug}", s.Str("name") ?? slug, SourceJson.CleanUrl(s.Str("cover_url")),
                TypeOf(s.Str("type")), null, StatusOf(s.Str("status")), null, null, SiteSource.MatureOf(genres)));
        }
        return new CatalogPage(page, items, NextCursor(root) is not null, page > 1);
    }

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page = 1, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        page > 1 ? [] : ParseLatest(await JsonAsync($"{Api}/home/lastest-updates", priority, ct), domain);

    /// <summary>Series actualizadas con sus últimos capítulos («latest_chapters»), con el id de la serie para cruzarla.</summary>
    public static IReadOnlyList<LatestUpload> ParseLatest(JsonNode? root, string domain = "visorjpg.lat")
    {
        var output = new List<LatestUpload>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in root.Items("data"))
        {
            if (s.Str("id") is not { } seriesId || s.Str("slug") is not { } slug) continue;
            foreach (var c in s.Items("latest_chapters"))
            {
                if (c.Str("status") is { } st && st != "ready") continue;
                if (c.Str("id") is not { } id || !ChapterNumber.TryParse(c.Str("number"), out var n) || !seen.Add(id)) continue;
                var day = SourceJson.Day(c.Str("published_at") ?? c.Str("created_at"));
                output.Add(new LatestUpload(id, $"https://{domain}/read/{slug}/{id}", s.Str("name"), TypeOf(s.Str("type")), n.Text, null, day,
                    SourceJson.CleanUrl(s.Str("cover_url")), seriesId, $"https://{domain}/series/{slug}",
                    DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null));
            }
        }
        return output;
    }
}
