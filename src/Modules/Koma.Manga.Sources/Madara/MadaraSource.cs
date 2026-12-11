using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.XPath;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Madara;

/// <summary>Un sitio WordPress con el tema Madara añadido por el usuario.</summary>
public sealed record MadaraSiteInfo(int Id, string Name, string BaseUrl)
{
    public string SourceId => SourceCatalog.MadaraPrefix + Id;
    public string Host => new Uri(BaseUrl).Host.ToLowerInvariant();
}

/// <summary>
/// Extractor genérico de sitios WordPress Madara (Nartag y los que añada el usuario). Fichas /manga/{slug}/ (o /series/,
/// /manhwa/…) y capítulos /manga/{slug}/{capítulo}/. La lista de capítulos viene en la ficha o se pide como la web:
/// POST a {ficha}ajax/chapters/ y, en versiones antiguas del tema, a wp-admin/admin-ajax.php (manga_get_chapters).
/// Tolerante a las variantes del tema: prueba varios selectores para cada dato.
/// </summary>
public sealed partial class MadaraSource(IHttpFetcher web, MadaraSiteInfo site) : IMangaSource
{
    private static readonly HashSet<string> Prefixes = new(StringComparer.OrdinalIgnoreCase)
        { "manga", "series", "manhwa", "manhua", "comic", "comics", "webtoon", "webtoons", "read", "obra", "obras", "proyecto", "proyectos" };

    private static readonly HashSet<string> NotChapters = new(StringComparer.OrdinalIgnoreCase) { "ajax", "feed", "page", "amp" };

    // «#267» también: «Shangri-La Frontier #267 - El lobo… - Parte 11» es el capítulo 267, no el 11.
    [GeneratedRegex(@"(?:cap[ií]tulo|chapter|cap|ch|episodio|ep|#)[\s._-]*(?<n>\d+(?:[.,_-]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberInText();

    [GeneratedRegex(@"(?<n>\d+(?:[.,]\d+)?)(?!.*\d)")]
    private static partial Regex LastNumber();

    public MadaraSiteInfo Site => site;

    public SourceDescriptor Descriptor => new(site.SourceId, site.Name, site.Host, SourceFamily.Madara, "Español", "2 peticiones/s",
        "Servidores del sitio", []);

    private (string Prefix, string Slug, string? Chapter)? Parse(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host != site.Host && host != "www." + site.Host && "www." + host != site.Host) return null;
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !Prefixes.Contains(parts[0])) return null;
        if (parts.Length == 2) return (parts[0], parts[1], null);
        if (NotChapters.Contains(parts[2])) return null;
        return (parts[0], parts[1], parts[2]);
    }

    public UrlKind? Recognize(string url) => Parse(url) switch
    {
        null => null,
        { Chapter: null } => UrlKind.Series,
        _ => UrlKind.Chapter,
    };

    public string NormalizeUrl(string url)
    {
        var p = Parse(url) ?? throw new SourceException("La URL no es de " + site.Name + ".");
        var root = site.BaseUrl.TrimEnd('/');
        return p.Chapter is null ? $"{root}/{p.Prefix}/{p.Slug}/" : $"{root}/{p.Prefix}/{p.Slug}/{p.Chapter}/";
    }

    // ===================================================================== ficha

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException($"La URL no es la ficha de una serie de {site.Name} (/manga/…/).");
        url = NormalizeUrl(url);
        var html = await HtmlAsync(url, priority, ct);
        var manga = ParseSeries(html, url, site.SourceId, site.Name);
        if (manga.Chapters.Count == 0)
        {
            // Versión actual del tema: POST a {ficha}ajax/chapters/.
            var r = await web.PostFormAsync(url + "ajax/chapters/", "", Ajax(url), priority, ct);
            if (r.IsChallenge) throw Blocked(r);
            if (r.Ok) AddChapters(manga, r.Text, site.Name);
        }
        if (manga.Chapters.Count == 0 && MangaIdOf(html) is { } id)
        {
            // Versiones antiguas: admin-ajax.php.
            var r = await web.PostFormAsync(site.BaseUrl.TrimEnd('/') + "/wp-admin/admin-ajax.php", "action=manga_get_chapters&manga=" + id, Ajax(url), priority, ct);
            if (r.IsChallenge) throw Blocked(r);
            if (r.Ok) AddChapters(manga, r.Text, site.Name);
        }
        return manga;
    }

    private Dictionary<string, string> Ajax(string referer) => new() { ["X-Requested-With"] = "XMLHttpRequest", ["Referer"] = referer, ["Origin"] = site.BaseUrl.TrimEnd('/') };

    public static string? MangaIdOf(string html)
    {
        var doc = new HtmlDoc(html);
        return doc.First("//*[@id='manga-chapters-holder']/@data-id")
            ?? (Regex.Match(html, @"""manga_id""\s*:\s*""?(\d+)") is { Success: true } m ? m.Groups[1].Value : null);
    }

    /// <param name="scan">El sitio es el propio grupo que traduce: su nombre va como «scan» de cada capítulo.</param>
    public static MangaInfo ParseSeries(string html, string url, string sourceId, string? scan = null)
    {
        var doc = new HtmlDoc(html);
        var title = doc.First(["//div[contains(@class,'post-title')]//h1", "//div[contains(@class,'post-title')]//h3", "//h1", "//meta[@property='og:title']/@content"]);
        if (title is null) throw new SourceException("No se encontró el título en la ficha (¿es un sitio Madara?).");
        var slug = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[1];
        var manga = new MangaInfo(sourceId, url, MangaIdOf(html) ?? slug)
        {
            Title = Regex.Replace(title, @"\s+(HOT|NEW|NUEVO)$", ""),
            CoverUrl = ImageOf(doc, "//div[contains(@class,'summary_image')]//img"),
            Description = doc.First(["//div[contains(@class,'description-summary')]//div[contains(@class,'summary__content')]",
                "//div[contains(@class,'summary__content')]", "//div[contains(@class,'manga-excerpt')]", "//meta[@property='og:description']/@content"]),
        };
        foreach (var item in doc.Nodes("//div[contains(@class,'post-content_item')]"))
        {
            var heading = (doc.First(".//div[contains(@class,'summary-heading')]", item) ?? "").ToLowerInvariant();
            var content = doc.Nodes(".//div[contains(@class,'summary-content')]", item).FirstOrDefault();
            if (content is null) continue;
            var text = HtmlDoc.Text(content);
            if (heading.Contains("status") || heading.Contains("estado"))
                manga.Status = text.ToLowerInvariant() switch
                {
                    var s when s.Contains("ongoing") || s.Contains("emisi") || s.Contains("curso") || s.Contains("activo") => "Publicándose",
                    var s when s.Contains("complet") || s.Contains("finaliz") || s.Contains("terminad") => "Finalizado",
                    var s when s.Contains("hiatus") || s.Contains("pausa") => "Pausado",
                    var s when s.Contains("cancel") || s.Contains("abandon") => "Cancelado",
                    _ => text,
                };
            else if (heading.Contains("type") || heading.Contains("tipo")) manga.Type = text;
            else if (heading.Contains("alternative") || heading.Contains("alternativ"))
                manga.Synonyms.AddRange(text.Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5));
        }
        manga.Genres.AddRange(doc.Texts("//div[contains(@class,'genres-content')]/a"));
        manga.Authors.AddRange(doc.Texts("//div[contains(@class,'author-content')]/a"));
        manga.Artists.AddRange(doc.Texts("//div[contains(@class,'artist-content')]/a"));
        AddChapters(manga, html, scan);
        return manga;
    }

    /// <summary>Capítulos de la ficha o de la respuesta de ajax (li.wp-manga-chapter).</summary>
    public static void AddChapters(MangaInfo manga, string html, string? scan = null)
    {
        var doc = new HtmlDoc(html);
        foreach (var li in doc.Nodes("//li[contains(@class,'wp-manga-chapter')]"))
        {
            var link = doc.Nodes(".//a[@href]", li).FirstOrDefault();
            if (link is null) continue;
            var href = HtmlDoc.Attr(link, "href")?.Trim();
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var hu)) continue;
            var text = HtmlDoc.Text(link);
            var segment = hu.AbsolutePath.TrimEnd('/').Split('/')[^1];
            var number = NumberOf(text) ?? NumberOf(segment.Replace('-', ' '));
            if (number is null) continue;
            var chapter = manga.Chapters.FirstOrDefault(c => c.Number == number);
            if (chapter is null) manga.Chapters.Add(chapter = new MangaChapter(number, TitleOf(text)));
            if (chapter.Versions.Any(v => v.UploadId == segment)) continue;
            var date = DateOf(doc.First(".//span[contains(@class,'chapter-release-date')]", li));
            chapter.Versions.Add(new MangaVersion(segment, href, scan, null, date));
        }
    }

    /// <summary>«Capitulo 176», «Capítulo 12.5 - Título», «capitulo-12-5» → «176», «12.5».</summary>
    public static string? NumberOf(string text)
    {
        var m = NumberInText().Match(text);
        var raw = m.Success ? m.Groups["n"].Value : LastNumber().Match(text) is { Success: true } l ? l.Groups["n"].Value : null;
        if (raw is null) return null;
        raw = Regex.Replace(raw, "[,_-]", ".");
        return ChapterNumber.TryParse(raw, out var n) ? n.Text : null;
    }

    private static string? TitleOf(string text)
    {
        var m = Regex.Match(text, @"\d\s*[-–—:]\s*(?<t>.+)$");
        return m.Success ? m.Groups["t"].Value.Trim() : null;
    }

    private static readonly string[] Months = ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];

    /// <summary>«junio 1, 2026», «1 junio, 2026», «June 1, 2026», «01/06/2026» → «2026-06-01»; las relativas («hace 2 días»), null.</summary>
    public static string? DateOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().ToLowerInvariant();
        for (var i = 0; i < Months.Length; i++) t = t.Replace(Months[i], CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[i].ToLowerInvariant());
        string[] formats = ["MMMM d, yyyy", "d MMMM, yyyy", "d MMMM yyyy", "MMMM d yyyy", "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "MMM d, yyyy"];
        return DateTime.TryParseExact(t, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    // ===================================================================== capítulo

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException($"La URL no es un capítulo de {site.Name}.");
        url = NormalizeUrl(url);
        var chapter = ParseChapter(await HtmlAsync(url, priority, ct), url, site.SourceId);
        chapter.ScanName ??= site.Name;
        return chapter;
    }

    public static ChapterInfo ParseChapter(string html, string url, string sourceId)
    {
        var doc = new HtmlDoc(html);
        var segment = new Uri(url).AbsolutePath.TrimEnd('/').Split('/')[^1];
        var chapter = new ChapterInfo(sourceId, url) { UploadId = segment };
        var heading = doc.First("//*[@id='chapter-heading']") ?? "";
        chapter.ChapterNumber = NumberOf(heading) ?? NumberOf(segment.Replace('-', ' '));
        var crumbs = doc.Nodes("//ol[contains(@class,'breadcrumb')]/li/a");
        if (crumbs.Count >= 2)
        {
            chapter.MangaUrl = HtmlDoc.Attr(crumbs[1], "href")?.Trim();
            chapter.MangaTitle = HtmlDoc.Text(crumbs[1]);
        }
        else
        {
            var parts = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            chapter.MangaUrl = $"{new Uri(url).GetLeftPart(UriPartial.Authority)}/{parts[0]}/{parts[1]}/";
        }
        chapter.MangaId = doc.First("//*[@id='manga-reading-nav-head']/@data-id");

        var index = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Primero las imágenes propias del capítulo; el área de lectura puede traer además logos o anuncios.
        var images = doc.Nodes("//img[contains(@class,'wp-manga-chapter-img')]");
        if (images.Count == 0) images = doc.Nodes("//div[contains(@class,'reading-content')]//img");
        foreach (var img in images)
        {
            var src = Src(img);
            if (src is null || !seen.Add(src)) continue;
            chapter.Pages.Add(new PageInfo(++index, src));
        }
        if (chapter.Pages.Count == 0)
            throw new SourceException("No se encontraron las imágenes del capítulo (puede que el sitio las cargue con un script o pida iniciar sesión).");
        return chapter;
    }

    private static string? ImageOf(HtmlDoc doc, string xpath) => doc.Nodes(xpath).FirstOrDefault() is { } img ? Src(img) : null;

    /// <summary>La imagen real (los temas con carga diferida la ponen en data-src o data-lazy-src).</summary>
    private static string? Src(XPathNavigator img)
    {
        foreach (var attr in new[] { "data-src", "data-lazy-src", "data-cfsrc", "src" })
        {
            var v = HtmlDoc.Attr(img, attr)?.Trim();
            if (!string.IsNullOrEmpty(v) && !v.StartsWith("data:", StringComparison.Ordinal) && Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                return u.AbsoluteUri;
        }
        return null;
    }

    // ===================================================================== resto

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "tema WordPress Madara" };
        try
        {
            if (Recognize(url) == UrlKind.Series)
            {
                var m = await GetSeriesAsync(url, NetPriority.Interactive, true, ct);
                report.Manga = report.Title = m.Title;
                report.ImagesFound = m.Chapters.Count;
                report.Strategies.Add(KeyValuePair.Create("capítulos", m.Chapters.Count));
                if (m.Chapters.Count == 0) report.Errors.Add("No se encontraron capítulos (ni en la ficha ni pidiéndolos como la web).");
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

    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) => new Dictionary<string, string> { ["Referer"] = site.BaseUrl.TrimEnd('/') + "/" };

    /// <summary>Cada sitio sirve las imágenes desde su dominio o un CDN propio: cualquier https público.</summary>
    public bool IsAllowedImageUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";

    private static SourceException Blocked(WebResponse r) => new(r.Describe(), null, r.Status) { IsBlocked = true };

    private async Task<string> HtmlAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, priority: priority, ct: ct);
        if (!r.Ok)
            throw new SourceException(r.Status == 404 ? $"{site.Name} no encuentra esa página." : r.Describe(), null, r.Status)
                { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        return r.Text;
    }

    /// <summary>¿Parece un sitio Madara? (lo comprueba Configuración › Fuentes al añadirlo).</summary>
    public static bool LooksLikeMadara(string html) =>
        html.Contains("wp-manga", StringComparison.OrdinalIgnoreCase) || html.Contains("madara", StringComparison.OrdinalIgnoreCase);
}
