using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koma.Core.Naming;
using Koma.Net;

namespace Koma.Metadata.MangaUpdates;

/// <summary>Una serie de MangaUpdates (de la búsqueda o de la ficha; los campos de la ficha quedan null en la búsqueda).</summary>
/// <param name="LatestChapter">Último capítulo publicado según MangaUpdates (null si no lo sabe: la API da 0).</param>
/// <param name="HitTitle">Título por el que la encontró la búsqueda (puede ser uno alternativo).</param>
public sealed record MangaUpdatesSeries(long Id, string Title, string? Url, string? Type, int? Year, int? LatestChapter, string? CoverUrl,
    IReadOnlyList<string> Genres, double? Rating, bool? Completed, string? Status, bool? Licensed, IReadOnlyList<string> AssociatedTitles,
    string? HitTitle)
{
    public IEnumerable<string> Titles => new[] { Title, HitTitle }.Concat(AssociatedTitles).OfType<string>().Where(t => t.Length > 0);
}

/// <summary>Una publicación de un grupo de traducción («c.105», «v.12 c.100-102»).</summary>
public sealed record MangaUpdatesRelease(string? Chapter, string? Volume, IReadOnlyList<string> Groups, DateOnly? ReleaseDate)
{
    /// <summary>Número de capítulo (en un tramo «100-102», el último); null si no es un número.</summary>
    public ChapterNumber? Number => MangaUpdatesParser.LastChapterOf(Chapter);
}

/// <summary>Lo que se sabe de lo publicado: último capítulo, grupos que la traducen y publicaciones recientes.</summary>
public sealed record MangaUpdatesLatest(long SeriesId, ChapterNumber? LatestChapter, bool? Completed, IReadOnlyList<string> Groups,
    IReadOnlyList<MangaUpdatesRelease> RecentReleases)
{
    /// <summary>Lo que se pasa a <see cref="ChapterCatalog"/> como proveedor «mangaupdates» (solo el último número).</summary>
    public ProviderReport ToReport() => new(CatalogProvider.MangaUpdates, [], LatestChapter);
}

/// <summary>
/// MangaUpdates (API v1 pública, https://api.mangaupdates.com/v1), sin cuenta: búsqueda de serie, ficha con el último
/// capítulo (<c>latest_chapter</c>) y grupos con sus publicaciones recientes (<c>/series/{id}/groups</c>). Sirve para
/// saber si la fuente va atrasada respecto de lo publicado. Ritmo prudente (perfil <see cref="MetadataNetworks.MangaUpdates"/>).
/// </summary>
/// <remarks>
/// La forma de la API se comprobó contra su OpenAPI (openapi.yaml, 2026). La lectura de las respuestas vive aparte, en
/// <see cref="MangaUpdatesParser"/>, con pruebas de fixture, por si cambia.
/// </remarks>
public sealed class MangaUpdatesClient(IHttpFetcher web, string api = MangaUpdatesClient.Api)
{
    public const string Provider = "mangaupdates";
    public const string Api = "https://api.mangaupdates.com/v1";
    private const string Name = "MangaUpdates";

    /// <summary>Busca series por título (hasta 10).</summary>
    public async Task<IReadOnlyList<MangaUpdatesSeries>> SearchAsync(string title, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title)) return [];
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["search"] = title.Trim(), ["perpage"] = 10 });
        var r = await web.PostJsonAsync($"{api}/series/search", body, priority: priority, ct: ct);
        return MangaUpdatesParser.ParseSearch(Json(r) ?? throw MetadataException.Unreadable(Provider, Name));
    }

    /// <summary>La ficha de una serie; null si no existe.</summary>
    public async Task<MangaUpdatesSeries?> GetSeriesAsync(long id, NetPriority priority = NetPriority.Background, CancellationToken ct = default)
    {
        var r = await web.GetAsync($"{api}/series/{id.ToString(CultureInfo.InvariantCulture)}", accept: "application/json", priority: priority, ct: ct);
        return MangaUpdatesParser.ParseSeries(Json(r));
    }

    /// <summary>Grupos que traducen la serie y sus publicaciones recientes; null si la serie no existe.</summary>
    public async Task<(IReadOnlyList<string> Groups, IReadOnlyList<MangaUpdatesRelease> Releases)?> GetGroupsAsync(long id,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default)
    {
        var r = await web.GetAsync($"{api}/series/{id.ToString(CultureInfo.InvariantCulture)}/groups", accept: "application/json", priority: priority, ct: ct);
        return Json(r) is { } root ? MangaUpdatesParser.ParseGroups(root) : null;
    }

    /// <summary>
    /// Último capítulo publicado (el mayor entre <c>latest_chapter</c> y las publicaciones recientes) y grupos. Dos
    /// peticiones; si la de grupos falla, se devuelve igual sin ellos. null si la serie no existe.
    /// </summary>
    public async Task<MangaUpdatesLatest?> GetLatestAsync(long id, NetPriority priority = NetPriority.Background, CancellationToken ct = default)
    {
        if (await GetSeriesAsync(id, priority, ct) is not { } series) return null;
        (IReadOnlyList<string> Groups, IReadOnlyList<MangaUpdatesRelease> Releases) groups = ([], []);
        try
        {
            groups = await GetGroupsAsync(id, priority, ct) ?? groups;
        }
        catch (MetadataException e) when (e.Kind != MetadataErrorKind.RateLimited)
        {
            // Los grupos son un extra: sin ellos sigue valiendo el último capítulo.
        }
        return MangaUpdatesParser.Latest(series, groups.Groups, groups.Releases);
    }

    /// <summary>La serie cuyo título (o uno alternativo) es prácticamente igual a alguno de la serie; null si ninguna.</summary>
    public async Task<MangaUpdatesSeries?> FindAsync(IReadOnlyList<string> titles, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (titles.Count == 0) return null;
        return PickBest(await SearchAsync(titles[0], priority, ct), titles);
    }

    public static MangaUpdatesSeries? PickBest(IReadOnlyList<MangaUpdatesSeries> found, IReadOnlyList<string> titles, double minSimilarity = 0.9)
    {
        MangaUpdatesSeries? best = null;
        var bestScore = 0.0;
        foreach (var s in found)
        {
            var score = MetadataText.BestSimilarity(titles, s.Titles);
            if (score >= minSimilarity && score > bestScore) (best, bestScore) = (s, score);
        }
        return best;
    }

    private static JsonNode? Json(WebResponse r)
    {
        if (r.Error == NetError.None && r.Status == 404) return null;
        if (!r.Ok) throw MetadataException.From(Provider, Name, r);
        return JsonRead.Parse(r.Text) ?? throw MetadataException.Unreadable(Provider, Name);
    }
}

/// <summary>
/// Lectura de las respuestas de MangaUpdates, aislada para poder ajustarla si la API cambia. Suposiciones (del OpenAPI
/// v1, sin poder probar contra el servicio): <c>series_id</c> es un entero de 64 bits; <c>latest_chapter</c> es entero
/// (0 = desconocido); <c>year</c> es texto; <c>release_date</c> es «aaaa-mm-dd»; <c>chapter</c> de una publicación es
/// texto libre («105», «105.5», «100-102»).
/// </summary>
public static class MangaUpdatesParser
{
    /// <summary>results[].record (+ hit_title) de POST /series/search.</summary>
    public static IReadOnlyList<MangaUpdatesSeries> ParseSearch(JsonNode? root) =>
        root.Items("results").Select(r => Series(r.At("record"), r.Str("hit_title"))).OfType<MangaUpdatesSeries>().ToList();

    /// <summary>La ficha de GET /series/{id}.</summary>
    public static MangaUpdatesSeries? ParseSeries(JsonNode? root) => Series(root, null);

    private static MangaUpdatesSeries? Series(JsonNode? s, string? hit)
    {
        if (s.Long("series_id") is not { } id || id <= 0 || s.Str("title") is not { } title) return null;
        var yearText = s.Str("year");
        var year = yearText is { Length: >= 4 } && int.TryParse(yearText[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : (int?)null;
        return new MangaUpdatesSeries(id, System.Net.WebUtility.HtmlDecode(title),
            MetadataText.SafeUrl(s.Str("url"), "mangaupdates.com"), s.Str("type"), year,
            s.Int("latest_chapter") is > 0 and var latest ? latest : null,
            MetadataText.SafeUrl(s.Str("image.url.original"), "mangaupdates.com"),
            s.Items("genres").Select(g => g.Str("genre")).OfType<string>().ToList(),
            s.Double("bayesian_rating"), s.Bool("completed"), s.Str("status"), s.Bool("licensed"),
            s.Items("associated").Select(a => a.Str("title")).OfType<string>().Select(System.Net.WebUtility.HtmlDecode).OfType<string>().ToList(),
            hit is null ? null : System.Net.WebUtility.HtmlDecode(hit));
    }

    /// <summary>group_list[].name y release_list[] de GET /series/{id}/groups.</summary>
    public static (IReadOnlyList<string> Groups, IReadOnlyList<MangaUpdatesRelease> Releases) ParseGroups(JsonNode? root)
    {
        var groups = root.Items("group_list").Select(g => g.Str("name")).OfType<string>().Select(System.Net.WebUtility.HtmlDecode).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var releases = root.Items("release_list").Select(ParseRelease).ToList();
        return (groups, releases);
    }

    public static MangaUpdatesRelease ParseRelease(JsonNode r) => new(r.Str("chapter"), r.Str("volume"),
        r.Items("groups").Select(g => g.Str("name")).OfType<string>().Select(System.Net.WebUtility.HtmlDecode).OfType<string>().ToList(),
        MetadataText.Date(r.Str("release_date")));

    /// <summary>«105» → 105; «100-102» → 102; «105.5» → 105.5; «Oneshot» → null.</summary>
    public static ChapterNumber? LastChapterOf(string? chapter)
    {
        if (string.IsNullOrWhiteSpace(chapter)) return null;
        var last = chapter.Split(['-', '~', '–'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return ChapterNumber.TryParse(last, out var n) ? n : null;
    }

    /// <summary>Junta la ficha y los grupos: el último capítulo es el mayor de los dos datos.</summary>
    public static MangaUpdatesLatest Latest(MangaUpdatesSeries series, IReadOnlyList<string> groups, IReadOnlyList<MangaUpdatesRelease> releases)
    {
        ChapterNumber? latest = series.LatestChapter is { } l ? ChapterNumber.Parse(l.ToString(CultureInfo.InvariantCulture)) : null;
        foreach (var n in releases.Select(r => r.Number).OfType<ChapterNumber>())
        {
            if (latest is null || n > latest.Value) latest = n;
        }
        var allGroups = groups.Concat(releases.SelectMany(r => r.Groups)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new MangaUpdatesLatest(series.Id, latest, series.Completed, allGroups, releases);
    }

    /// <summary>
    /// Id numérico a partir del identificador corto de la web y de MangaDex (enlace «mu», p. ej. «pb8uwds»).
    /// Suposición sin verificar con el servicio: el id de la API es ese texto leído en base 36. null si no lo parece
    /// (los enlaces antiguos de MangaDex son ids numéricos de la web vieja, que la API no acepta).
    /// </summary>
    public static long? IdFromSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        slug = slug.Trim().ToLowerInvariant();
        if (slug.Length is < 5 or > 12 || slug.All(char.IsAsciiDigit)) return null;
        long value = 0;
        foreach (var c in slug)
        {
            var d = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'z' ? c - 'a' + 10 : -1;
            if (d < 0) return null;
            if (value > (long.MaxValue - d) / 36) return null;
            value = value * 36 + d;
        }
        return value;
    }
}
