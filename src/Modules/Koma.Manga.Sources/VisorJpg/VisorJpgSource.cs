using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Sites;

namespace Koma.Manga.Sources.VisorJpg;

/// <summary>
/// VisorJPG (visorjpg.lat, web SvelteKit; lectorjpg.com y taurusmanga.com redirigen a él). Sus páginas no traen el
/// contenido en HTML: la ficha y el capítulo se piden como los datos de su ruta (<c>/series/{slug}/__data.json</c> y
/// <c>/read/{slug}/{id}/__data.json</c>, en el formato «devalue» de SvelteKit, lo mismo que pide su web al navegar), y el
/// catálogo y las novedades a su API pública (<c>api.visorjpg.lat</c>). Todo son GET sin sesión, sin claves y sin
/// verificaciones; si alguna vez pidiera una, la fuente queda bloqueada. Imágenes en media.lectorjpg.com.
/// </summary>
public sealed partial class VisorJpgSource(IHttpFetcher web, string domain = "visorjpg.lat") : IMangaSource
{
    private static readonly string[] Aliases = ["lectorjpg.com", "taurusmanga.com"];

    [GeneratedRegex(@"^/series/(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRegex();

    [GeneratedRegex(@"^/read/(?<slug>[^/]+)/(?<id>\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    public string Domain => domain;

    /// <summary>La API está en el subdominio «api.» del sitio.</summary>
    private string Api => $"https://api.{domain}";

    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.VisorJpg)! with { Domain = domain };

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host != domain && !Aliases.Contains(host)) return null;
        if (ChapterRegex().IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (SeriesRegex().IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    /// <summary>https, el dominio principal y la ruta sin consulta ni barra final.</summary>
    public string NormalizeUrl(string url) => $"https://{domain}{new Uri(url.Trim()).AbsolutePath.TrimEnd('/')}";

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException("La URL no es la ficha de una serie de VisorJPG (/series/…).");
        url = NormalizeUrl(url);
        var slug = SeriesRegex().Match(new Uri(url).AbsolutePath).Groups["slug"].Value;
        return ParseSeries(await TextAsync($"https://{domain}/series/{slug}/__data.json?x-sveltekit-invalidated=01", priority, ct), url, domain);
    }

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException("La URL no es un capítulo de VisorJPG (/read/…).");
        url = NormalizeUrl(url);
        var chapter = ParseChapter(await TextAsync($"https://{domain}{new Uri(url).AbsolutePath}/__data.json?x-sveltekit-invalidated=01", priority, ct), url, domain);
        if (chapter.Pages.Count == 0) throw new SourceException("El capítulo de VisorJPG no tiene páginas (¿cambió la web?).");
        return chapter;
    }

    // ------------------------------------------------------------ datos de la ruta (SvelteKit)

    /// <summary>
    /// Los datos de una ruta de SvelteKit (<c>{"type":"data","nodes":[…]}</c>): cada nodo trae su lista «devalue» (la misma
    /// idea que los datos de Nuxt: los objetos guardan índices a otros elementos). Devuelve el primer nodo que tiene la clave.
    /// </summary>
    public static JsonNode? RouteData(string json, string key)
    {
        var root = SourceJson.Parse(json);
        if (root.Str("type") == "redirect") throw new SourceException("VisorJPG redirigió la página (¿la serie cambió de dirección?).");
        foreach (var node in root.Items("nodes"))
        {
            if (node.Str("type") != "data" || node["data"] is not JsonArray data) continue;
            if (NuxtPayload.Resolve(data.ToJsonString()) is JsonObject o && o.ContainsKey(key)) return o;
        }
        return null;
    }

    public static MangaInfo ParseSeries(string json, string url, string domain = "visorjpg.lat")
    {
        var s = RouteData(json, "serie")?["serie"] ?? throw new SourceException("VisorJPG no devolvió la serie (¿cambió la web?).");
        var slug = s.Str("slug") ?? SeriesRegex().Match(new Uri(url).AbsolutePath).Groups["slug"].Value;
        var manga = new MangaInfo(SourceCatalog.VisorJpg, $"https://{domain}/series/{slug}", s.Str("id") ?? slug)
        {
            Title = s.Str("name"),
            Description = s.Str("description"),
            CoverUrl = SourceJson.CleanUrl(s.Str("cover_url")),
            Status = StatusOf(s.Str("status")),
            Type = TypeOf(s.Str("type")),
        };
        foreach (var g in s.Items("genres").Select(g => g.Str("name")).OfType<string>()) SiteSource.AddGenre(manga, g);
        manga.IsAdult = s.Bool("is_nsfw") || AdultContent.AnyAdult(manga.Genres);

        // Varias temporadas: el número de capítulo puede repetirse; se indica la temporada en la etiqueta.
        var seasons = s.Items("seasons").ToList();
        var chapters = new List<(ChapterNumber Number, string? Label, MangaVersion Version)>();
        foreach (var season in seasons)
        {
            var label = seasons.Count > 1 ? $"Temporada {season.Str("number") ?? "?"}" : null;
            foreach (var c in season.Items("chapters"))
            {
                if (c.Str("status") is { } st && st != "ready") continue; // programados o en proceso
                if (c.Str("id") is not { } id || !ChapterNumber.TryParse(c.Str("number"), out var n)) continue;
                var name = c.Str("name");
                chapters.Add((n, name is null ? label : label is null ? name : $"{label} · {name}",
                    new MangaVersion(id, $"https://{domain}/read/{slug}/{id}", null, null, SourceJson.Day(c.Str("published_at") ?? c.Str("created_at")))));
            }
        }
        foreach (var (n, label, version) in chapters.OrderByDescending(c => c.Number.Value)) SiteSource.AddVersion(manga, n.Text, label, version);
        return manga;
    }

    public static ChapterInfo ParseChapter(string json, string url, string domain = "visorjpg.lat")
    {
        var data = RouteData(json, "currentChapter") ?? throw new SourceException("VisorJPG no devolvió el capítulo (¿cambió la web?).");
        var current = data["currentChapter"];
        var serie = data["serie"];
        var m = ChapterRegex().Match(new Uri(url).AbsolutePath);
        var slug = serie.Str("slug") ?? m.Groups["slug"].Value;
        var chapter = new ChapterInfo(SourceCatalog.VisorJpg, url)
        {
            UploadId = current.Str("id") ?? m.Groups["id"].Value,
            ChapterNumber = SiteSource.Number(current.Str("number")),
            ChapterTitle = current.Str("name"),
            MangaTitle = serie.Str("name"),
            MangaId = serie.Str("id"),
            MangaUrl = $"https://{domain}/series/{slug}",
            PublishedAt = SourceJson.Day(current.Str("published_at") ?? current.Str("created_at")),
            PrevUrl = data["prevChapter"].Str("id") is { } prev ? $"https://{domain}/read/{slug}/{prev}" : null,
            NextUrl = data["nextChapter"].Str("id") is { } next ? $"https://{domain}/read/{slug}/{next}" : null,
        };
        var index = 0;
        foreach (var image in current.Items("images"))
        {
            // Hoy son URL sueltas; por si pasan a objetos, también «url».
            if (SourceJson.CleanUrl(image.Str() ?? image.Str("url") ?? image.Str("image_url")) is { } clean && chapter.Pages.All(p => p.ImageUrl != clean))
                chapter.Pages.Add(new PageInfo(++index, clean));
        }
        return chapter;
    }

    /// <summary>«on-going», «completed»… → las palabras de la app.</summary>
    public static string? StatusOf(string? status) => SiteSource.Status(status?.Replace("-", "", StringComparison.Ordinal));

    /// <summary>«manhwa» → «Manhwa».</summary>
    public static string? TypeOf(string? type) => string.IsNullOrWhiteSpace(type) ? null : char.ToUpperInvariant(type[0]) + type[1..];

    // ------------------------------------------------------------ resto de IMangaSource

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "datos de la ruta (SvelteKit) · API pública" };
        try
        {
            if (Recognize(url) == UrlKind.Series)
            {
                var m = await GetSeriesAsync(url, NetPriority.Interactive, true, ct);
                report.Manga = report.Title = m.Title;
                report.ImagesFound = m.Chapters.Count;
                report.Strategies.Add(KeyValuePair.Create("capítulos", m.Chapters.Count));
            }
            else
            {
                var c = await AnalyzeChapterAsync(url, NetPriority.Interactive, ct);
                report.Manga = c.MangaTitle;
                report.Chapter = c.ChapterNumber;
                report.ImagesFound = c.PageCount;
                report.Hosts = c.Hosts;
            }
            report.HtmlOk = true;
            report.HttpStatus = 200;
        }
        catch (SourceException e)
        {
            report.HttpStatus = e.Status == 0 ? null : e.Status;
            report.Errors.Add(e.Message);
        }
        return report;
    }

    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) => new Dictionary<string, string> { ["Referer"] = $"https://{domain}/" };

    /// <summary>Las imágenes las indica cada capítulo (hoy media.lectorjpg.com): cualquier https.</summary>
    public bool IsAllowedImageUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https";

    private async Task<string> TextAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, new Dictionary<string, string> { ["Referer"] = $"https://{domain}/" }, "application/json", priority, ct);
        if (!r.Ok)
            throw new SourceException(r.Status == 404 ? "VisorJPG no encuentra esa serie o capítulo." : r.Describe(), null, r.Status)
                { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        return r.Text;
    }

    private async Task<JsonNode> JsonAsync(string url, NetPriority priority, CancellationToken ct) =>
        SourceJson.Parse(await TextAsync(url, priority, ct)) ?? throw new SourceException("VisorJPG devolvió una respuesta que no es JSON (¿cambió su API?).");
}
