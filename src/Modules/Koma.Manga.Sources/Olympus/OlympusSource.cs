using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;

namespace Koma.Manga.Sources.Olympus;

/// <summary>
/// Olympus Scans (web en Nuxt). La ficha (/series/comic-{slug}) y el capítulo (/capitulo/{id}/comic-{slug}) traen sus
/// datos en la propia página (__NUXT_DATA__), con las URL de las imágenes; la lista de capítulos la sirve el panel del
/// sitio (/api/series/{slug}/chapters, de 40 en 40), el mismo que usa la web. El dominio cambia a menudo: se configura.
/// </summary>
public sealed partial class OlympusSource(IHttpFetcher web, string domain = "olympusxyz.com") : IMangaSource
{
    [GeneratedRegex(@"^/series/(?<type>comic|novela)-(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesPath();

    [GeneratedRegex(@"^/capitulo/(?<id>\d+)/(?<type>comic|novela)-(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterPath();

    [GeneratedRegex(@"BACKEND_URL""?\s*:\s*""(https://[^""]+)""")]
    private static partial Regex Backend();

    public static readonly string[] ImageHosts = ["imagesolymp.xyz"];

    private string? _panel;

    public string Domain => domain;
    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.Olympus)! with { Domain = domain };

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host != domain && host != "www." + domain) return null;
        if (ChapterPath().IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (SeriesPath().IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    public string NormalizeUrl(string url) => $"https://{domain}{new Uri(url.Trim()).AbsolutePath.TrimEnd('/')}";

    // ===================================================================== ficha

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException("La URL no es la ficha de una serie de Olympus (/series/comic-…).");
        url = NormalizeUrl(url);
        var m = SeriesPath().Match(new Uri(url).AbsolutePath);
        if (m.Groups["type"].Value.Equals("novela", StringComparison.OrdinalIgnoreCase))
            throw new SourceException("Es una novela de texto: Koma solo descarga manga, manhwa y manhua por ahora.");
        var html = await HtmlAsync(url, priority, ct);
        var manga = ParseSeries(html, url, domain);
        var slug = m.Groups["slug"].Value;
        var panel = PanelOf(html);
        for (var page = 1; page <= 100; page++)
        {
            var json = await JsonAsync($"{panel}/api/series/{Uri.EscapeDataString(slug)}/chapters?page={page}&direction=desc&type=comic", priority, ct);
            var last = AddChapters(manga, json, slug, domain);
            if (page >= last) break;
        }
        return manga;
    }

    /// <summary>Datos de la serie desde la página (sin la lista de capítulos).</summary>
    public static MangaInfo ParseSeries(string html, string url, string domain = "olympusxyz.com")
    {
        var path = new Uri(url).AbsolutePath.TrimEnd('/');
        var data = NuxtPayload.FromHtml(html).At("data") is JsonObject all
            ? all.FirstOrDefault(kv => kv.Key.TrimEnd('/') == path).Value.At("data") ?? all.Select(kv => kv.Value.At("data")).FirstOrDefault(v => v.Str("slug") is not null)
            : null;
        if (data is null) throw new SourceException("No se encontraron los datos de la serie en la página de Olympus (¿cambió la web?).");
        var id = data.Str("id") ?? throw new SourceException("La página de Olympus no trae el id de la serie.");
        var manga = new MangaInfo(SourceCatalog.Olympus, url, id)
        {
            Title = data.Str("name"),
            Description = data.Str("summary"),
            CoverUrl = data.Str("cover"),
            Type = "Manhwa",
            Status = data.Str("status.name")?.ToLowerInvariant() switch
            {
                "activo" or "en emisión" or "en curso" => "Publicándose",
                "finalizado" or "completado" => "Finalizado",
                "pausado" or "en pausa" => "Pausado",
                "abandonado" or "cancelado" => "Cancelado",
                _ => data.Str("status.name"),
            },
        };
        foreach (var g in data.Items("genres").Select(g => g.Str("name")).OfType<string>()) manga.Genres.Add(g);
        return manga;
    }

    /// <summary>Una página de la lista de capítulos del panel. Devuelve la última página.</summary>
    public static int AddChapters(MangaInfo manga, JsonNode? json, string slug, string domain = "olympusxyz.com")
    {
        foreach (var c in json.Items("data"))
        {
            var id = c.Str("id");
            var number = c.Str("name");
            if (id is null || number is null || !ChapterNumber.TryParse(number, out _)) continue;
            var chapter = manga.Chapters.FirstOrDefault(x => x.Number == number);
            if (chapter is null) manga.Chapters.Add(chapter = new MangaChapter(number, null));
            if (chapter.Versions.Any(v => v.UploadId == id)) continue;
            chapter.Versions.Add(new MangaVersion(id, $"https://{domain}/capitulo/{id}/comic-{slug}", c.Str("team.name") ?? "Olympus", null, SourceJson.Day(c.Str("published_at"))));
        }
        return (int)(json.Long("meta.last_page") ?? 1);
    }

    private string PanelOf(string html)
    {
        if (Backend().Match(html) is { Success: true } m) _panel = m.Groups[1].Value.TrimEnd('/');
        return _panel ?? $"https://panel.{domain}";
    }

    // ===================================================================== capítulo

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException("La URL no es un capítulo de Olympus (/capitulo/…).");
        url = NormalizeUrl(url);
        return ParseChapter(await HtmlAsync(url, priority, ct), url, domain);
    }

    public static ChapterInfo ParseChapter(string html, string url, string domain = "olympusxyz.com")
    {
        var path = new Uri(url).AbsolutePath.TrimEnd('/');
        var m = ChapterPath().Match(path);
        var data = NuxtPayload.FromHtml(html).At("data") is JsonObject all
            ? all.FirstOrDefault(kv => kv.Key.TrimEnd('/') == path).Value ?? all.Select(kv => kv.Value).FirstOrDefault(v => v.At("chapter") is not null)
            : null;
        var c = data.At("chapter") ?? throw new SourceException("No se encontraron los datos del capítulo en la página de Olympus (¿cambió la web?).");
        var slug = data.Str("comic.slug") ?? m.Groups["slug"].Value;
        var chapter = new ChapterInfo(SourceCatalog.Olympus, url)
        {
            UploadId = c.Str("id") ?? m.Groups["id"].Value,
            ChapterNumber = c.Str("name"),
            ChapterTitle = c.Str("title"),
            ScanName = c.Str("team.name") ?? "Olympus",
            PublishedAt = SourceJson.Day(c.Str("published_at")),
            MangaId = data.Str("series_id") ?? data.Str("comic.id"),
            MangaTitle = data.Str("comic.name"),
            MangaUrl = $"https://{domain}/series/comic-{slug}",
            PrevUrl = data.Str("prev_chapter.id") is { } p ? $"https://{domain}/capitulo/{p}/comic-{slug}" : null,
            NextUrl = data.Str("next_chapter.id") is { } n ? $"https://{domain}/capitulo/{n}/comic-{slug}" : null,
        };
        var index = 0;
        foreach (var img in c.Items("pages").Select(p => SourceJson.CleanUrl(p.Str())).OfType<string>()) chapter.Pages.Add(new PageInfo(++index, img));
        if (chapter.Pages.Count == 0) throw new SourceException("La página del capítulo de Olympus no trae imágenes.");
        return chapter;
    }

    // ===================================================================== resto

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "datos de Nuxt de la página + panel del sitio" };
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

    public bool IsAllowedImageUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https"
        && ImageHosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    private async Task<string> HtmlAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, priority: priority, ct: ct);
        if (!r.Ok)
            throw new SourceException(r.Status == 404 ? "Olympus no encuentra esa página (¿cambió de dominio o se borró?)." : r.Describe(), null, r.Status)
                { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        return r.Text;
    }

    private async Task<JsonNode?> JsonAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["Referer"] = $"https://{domain}/", ["Origin"] = $"https://{domain}" };
        var r = await web.GetAsync(url, headers, "application/json", priority, ct);
        if (!r.Ok) throw new SourceException("La lista de capítulos de Olympus falló: " + r.Describe(), null, r.Status) { IsBlocked = r.IsChallenge };
        return SourceJson.Parse(r.Text) ?? throw new SourceException("El panel de Olympus devolvió una respuesta que no es JSON.");
    }
}
