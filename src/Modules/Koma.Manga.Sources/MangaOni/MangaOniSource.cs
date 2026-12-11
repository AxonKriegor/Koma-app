using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.MangaOni;

/// <summary>
/// MangaOni (manga-oni.com, PHP propio). Ficha: /manga/{slug}/, con la lista completa de capítulos (número, subidor y
/// fecha en los atributos). Capítulo: /lector/{slug}/{id}/; la lista de páginas va en base64 en <c>var unicap</c>
/// («servidor||["1.webp", …]||…»). Las imágenes vienen del servidor que indique esa variable.
/// </summary>
public sealed partial class MangaOniSource(IHttpFetcher web, string domain = "manga-oni.com") : IMangaSource
{
    // El directorio enlaza las fichas según el tipo: /manga/, /manhwa/, /manhua/ y /oneshot/.
    [GeneratedRegex(@"^/(?<kind>manga|manhwa|manhua|oneshot)/(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesPath();

    [GeneratedRegex(@"^/lector/(?<slug>[^/]+)/(?<id>\d+)(?:/(?:cascada|paginado|\d+))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterPath();

    [GeneratedRegex(@"unicap\s*=\s*['""]([A-Za-z0-9+/=]+)['""]")]
    private static partial Regex Unicap();

    [GeneratedRegex(@"cap[ií]tulo\s+(?<n>\d+(?:[.,]\d+)?)\s*(?:[—–-]+\s*(?<t>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterHeading();

    public string Domain => domain;
    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.MangaOni)! with { Domain = domain };

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host != domain && host != "www." + domain) return null;
        if (ChapterPath().IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (SeriesPath().IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    /// <summary>Capítulo: sin «/cascada/» ni página; ficha: /manga/{slug}/.</summary>
    public string NormalizeUrl(string url)
    {
        var path = new Uri(url.Trim()).AbsolutePath;
        if (ChapterPath().Match(path) is { Success: true } c) return $"https://{domain}/lector/{c.Groups["slug"].Value}/{c.Groups["id"].Value}/";
        if (SeriesPath().Match(path) is { Success: true } s) return $"https://{domain}/{s.Groups["kind"].Value.ToLowerInvariant()}/{s.Groups["slug"].Value}/";
        return $"https://{domain}{path}";
    }

    // ===================================================================== ficha

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException("La URL no es la ficha de un manga de MangaOni (/manga/…).");
        url = NormalizeUrl(url);
        return ParseSeries(await HtmlAsync(url, priority, ct), url);
    }

    public static MangaInfo ParseSeries(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var titleLink = doc.Nodes("//h1[contains(@class,'post-title')]/a").FirstOrDefault();
        var title = titleLink is null ? doc.First("//h1[contains(@class,'post-title')]") : HtmlDoc.Text(titleLink);
        if (title is null) throw new SourceException("No se encontró el título en la ficha de MangaOni (¿cambió la web?).");
        var slug = SeriesPath().Match(new Uri(url).AbsolutePath).Groups["slug"].Value;
        var manga = new MangaInfo(SourceCatalog.MangaOni, url, titleLink is null ? slug : HtmlDoc.Attr(titleLink, "data-id") ?? slug)
        {
            Title = title,
            CoverUrl = doc.First("//a[contains(@class,'portada')]//img/@src") ?? doc.First("//meta[@property='og:image']/@content"),
            Type = doc.First("//a[contains(@class,'portada')]/span") is { } type ? Capital(type) : "Manga",
            Status = doc.First("//div[@id='info-i']//span[contains(@class,'estado') and not(@id='ranking')]"),
        };
        var synopsis = doc.Nodes("//div[@id='sinopsis']").FirstOrDefault();
        if (synopsis is not null) manga.Description = Regex.Replace(HtmlDoc.Text(synopsis), @"^Sinopsis\s*", "").Trim();
        var info = doc.Nodes("//div[@id='info-i']").FirstOrDefault() is { } i ? HtmlDoc.Text(i) : "";
        if (Regex.Match(info, @"Autor:\s*(?<a>.+?)\s*(?:Fecha:|Estado:|$)") is { Success: true } am)
            manga.Authors.AddRange(am.Groups["a"].Value.Split([',', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var g in doc.Texts("//div[@id='categ']/a"))
        {
            if (g is "Shōnen" or "Shounen" or "Shōjo" or "Shoujo" or "Seinen" or "Josei") manga.Demography ??= g.Replace("ō", "ou");
            else manga.Genres.Add(g);
        }

        foreach (var a in doc.Nodes("//div[@id='c_list']/a[contains(@href,'/lector/')]"))
        {
            var href = HtmlDoc.Attr(a, "href");
            var span = doc.Nodes(".//span[contains(@class,'timeago')]", a).FirstOrDefault();
            var heading = doc.First(".//h3", a) ?? "";
            var hm = ChapterHeading().Match(heading);
            var number = span is null ? null : HtmlDoc.Attr(span, "data-num");
            if (number is null && hm.Success) number = hm.Groups["n"].Value.Replace(',', '.');
            if (href is null || number is null || !ChapterNumber.TryParse(number, out _)) continue;
            if (ChapterPath().Match(new Uri(href).AbsolutePath) is not { Success: true } cm) continue;
            var chapter = manga.Chapters.FirstOrDefault(x => x.Number == number);
            if (chapter is null) manga.Chapters.Add(chapter = new MangaChapter(number, hm.Success && hm.Groups["t"].Success ? hm.Groups["t"].Value.Trim() : null));
            var id = cm.Groups["id"].Value;
            if (chapter.Versions.Any(v => v.UploadId == id)) continue;
            var user = span is null ? null : HtmlDoc.Attr(span, "data-user")?.Split("%sep%")[0];
            var date = span is null ? null : SourceJson.Day(HtmlDoc.Attr(span, "datetime"));
            chapter.Versions.Add(new MangaVersion(id, href, string.IsNullOrWhiteSpace(user) ? null : user, null, date));
        }
        return manga;
    }

    // ===================================================================== capítulo

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException("La URL no es un capítulo de MangaOni (/lector/…).");
        url = NormalizeUrl(url);
        return ParseChapter(await HtmlAsync(url, priority, ct), url);
    }

    public static ChapterInfo ParseChapter(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var cm = ChapterPath().Match(new Uri(url).AbsolutePath);
        var chapter = new ChapterInfo(SourceCatalog.MangaOni, url) { UploadId = cm.Groups["id"].Value };
        if (doc.Nodes("//h1/a").FirstOrDefault() is { } h1)
        {
            chapter.MangaTitle = HtmlDoc.Text(h1);
            chapter.MangaUrl = HtmlDoc.Attr(h1, "href");
            chapter.MangaId = HtmlDoc.Attr(h1, "data-id");
        }
        // El capítulo elegido en la lista del lector: «Capítulo 392.5 — Título».
        var selected = doc.First("//select[@id='c_list']/option[@selected]") ?? doc.First("//title") ?? "";
        if (ChapterHeading().Match(selected) is { Success: true } hm)
        {
            chapter.ChapterNumber = hm.Groups["n"].Value.Replace(',', '.');
            if (hm.Groups["t"].Success) chapter.ChapterTitle = Regex.Replace(hm.Groups["t"].Value, @"\s*[—–-]\s*Manga en línea.*$", "").Trim();
        }

        var m = Unicap().Match(html);
        if (!m.Success) throw new SourceException("No se encontró la lista de páginas del capítulo (var unicap) en MangaOni.");
        string decoded;
        try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)); }
        catch (FormatException) { throw new SourceException("La lista de páginas de MangaOni no se pudo leer (base64 dañado)."); }
        var parts = decoded.Split("||"); // «servidor||["1.webp", …]||…»
        if (parts.Length < 2 || SourceJson.Parse(parts[1]) is not JsonArray files || !Uri.TryCreate(parts[0], UriKind.Absolute, out var server))
            throw new SourceException("La lista de páginas de MangaOni tiene un formato desconocido.");
        var index = 0;
        foreach (var file in files.Select(f => f.Str()).OfType<string>())
            chapter.Pages.Add(new PageInfo(++index, new Uri(server, file.Trim()).AbsoluteUri));
        if (chapter.Pages.Count == 0) throw new SourceException("El capítulo de MangaOni no tiene páginas.");
        return chapter;
    }

    // ===================================================================== resto

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "ficha HTML · var unicap del lector" };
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

    /// <summary>El servidor de imágenes lo indica el propio capítulo (y cambia): cualquier https público.</summary>
    public bool IsAllowedImageUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https";

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();

    private async Task<string> HtmlAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, priority: priority, ct: ct);
        if (!r.Ok)
            throw new SourceException(r.Status == 404 ? "MangaOni no encuentra esa página." : r.Describe(), null, r.Status)
                { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        return r.Text;
    }
}
