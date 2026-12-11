using System.Net;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// VisorManga (visormanga.com, PHP propio). Ficha: /manga/{slug} con todos los capítulos («Capítulo 103.00 : título»).
/// Capítulo: /leer/{slug}-{número}; las páginas van en &lt;img data-src&gt; dentro de #image-alls (servidor v2.imgvtmo.com).
/// </summary>
public sealed partial class VisorMangaSource(IHttpFetcher web, string domain = "visormanga.com")
    : SiteSource(web, SourceCatalog.VisorManga, domain)
{
    [GeneratedRegex(@"^/manga/(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRegex();

    [GeneratedRegex(@"^/leer/(?<slug>[^/]+)-(?<n>\d+(?:\.\d+)?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    [GeneratedRegex(@"cap[ií]tulo\s+(?<n>\d+(?:\.\d+)?)\s*(?::\s*(?<t>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Heading();

    protected override Regex SeriesPath => SeriesRegex();
    protected override Regex ChapterPath => ChapterRegex();
    protected override string SeriesHint => "/manga/…";
    protected override string ChapterHint => "/leer/…";

    protected override Task<MangaInfo> ReadSeriesAsync(string html, string url, NetPriority priority, CancellationToken ct) =>
        Task.FromResult(ParseSeries(html, url));

    protected override ChapterInfo ReadChapter(string html, string url) => ParseChapter(html, url);

    public static MangaInfo ParseSeries(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var title = doc.First("//h1[contains(@class,'h1-title-manga')]")
            ?? throw new SourceException("No se encontró el título en la ficha de VisorManga (¿cambió la web?).");
        var slug = SeriesRegex().Match(new Uri(url).AbsolutePath).Groups["slug"].Value;
        var manga = new MangaInfo(SourceCatalog.VisorManga, url, slug)
        {
            Title = Regex.Replace(title, @"\s*\(\d{4}\)\s*$", ""),
            CoverUrl = doc.First("//meta[@property='og:image']/@content"),
            // La sinopsis viene codificada dos veces («&amp;#039;»).
            Description = doc.First("//div[@class='sinopsis']/p") is { } d ? WebUtility.HtmlDecode(d) : null,
        };
        foreach (var g in doc.Texts("//span[contains(@class,'genre-entrada')]")) AddGenre(manga, g);

        foreach (var a in doc.Nodes("//li[contains(@class,'li-manga-chapter')]/a"))
        {
            var href = HtmlDoc.Attr(a, "href");
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var u) || ChapterRegex().Match(u.AbsolutePath) is not { Success: true } cm) continue;
            var hm = Heading().Match(doc.First(".//span[contains(@class,'chapter-li-a')]", a) ?? "");
            var number = Number(hm.Success ? hm.Groups["n"].Value : cm.Groups["n"].Value);
            if (number is null) continue;
            var path = u.AbsolutePath.Trim('/');
            AddVersion(manga, number, hm.Groups["t"].Value, new MangaVersion(path[(path.IndexOf('/') + 1)..], $"https://{new Uri(url).Host}/{path}", null, null, null));
        }
        return manga;
    }

    public static ChapterInfo ParseChapter(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var cm = ChapterRegex().Match(new Uri(url).AbsolutePath);
        var chapter = new ChapterInfo(SourceCatalog.VisorManga, url)
        {
            UploadId = $"{cm.Groups["slug"].Value}-{cm.Groups["n"].Value}",
            ChapterNumber = Number(cm.Groups["n"].Value),
        };
        // Migas: Inicio › Biblioteca › {serie} › Capítulo N.
        if (doc.Nodes("//ol[contains(@class,'breadcrumb')]/li/a[contains(@href,'/manga/')]").FirstOrDefault() is { } serie)
        {
            chapter.MangaTitle = HtmlDoc.Text(serie);
            chapter.MangaUrl = HtmlDoc.Attr(serie, "href");
            chapter.MangaId = chapter.MangaUrl is null ? null : SeriesRegex().Match(new Uri(chapter.MangaUrl).AbsolutePath).Groups["slug"].Value;
        }
        var nav = doc.Nodes("(//div[contains(@class,'select-pagination')])[1]//a[contains(@href,'/leer/')]");
        chapter.PrevUrl = nav.Where(a => HtmlDoc.Text(a).Contains("Anterior")).Select(a => HtmlDoc.Attr(a, "href")).FirstOrDefault();
        chapter.NextUrl = nav.Where(a => HtmlDoc.Text(a).Contains("Siguiente")).Select(a => HtmlDoc.Attr(a, "href")).FirstOrDefault();

        var index = 0;
        foreach (var src in doc.Nodes("//div[@id='image-alls']//img/@data-src").Select(HtmlDoc.Text).Distinct())
        {
            if (src.Contains("/uploads/", StringComparison.OrdinalIgnoreCase) || SourceJson.CleanUrl(src) is not { } clean) continue;
            chapter.Pages.Add(new PageInfo(++index, clean));
        }
        return chapter;
    }
}
