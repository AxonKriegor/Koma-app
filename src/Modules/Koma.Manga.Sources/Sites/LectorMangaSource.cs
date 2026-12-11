using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// LectorManga (lector-mangas.lat, web Astro; lectormanga1.com y otros dominios redirigen a él). Ficha: /comics/{slug},
/// con todos los capítulos en <c>div[data-chapter-num]</c> y el grupo de traducción en la tabla de información.
/// Capítulo: /comics/{slug}/capitulo-{n}; las páginas son &lt;img class="reader-page-img"&gt; (media.ikigaicomics.lat).
/// </summary>
public sealed partial class LectorMangaSource(IHttpFetcher web, string domain = "lector-mangas.lat")
    : SiteSource(web, SourceCatalog.LectorManga, domain, ["lectormanga1.com", "lectormangaas.com", "lectormangass.net"])
{
    [GeneratedRegex(@"^/comics/(?!genre/)(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRegex();

    [GeneratedRegex(@"^/comics/(?<slug>[^/]+)/(?:capitulo|chapter)-(?<n>\d+(?:\.\d+)?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    protected override Regex SeriesPath => SeriesRegex();
    protected override Regex ChapterPath => ChapterRegex();
    protected override string SeriesHint => "/comics/…";
    protected override string ChapterHint => "/comics/…/capitulo-N";

    public override string NormalizeUrl(string url) => base.NormalizeUrl(url).TrimEnd('/');

    protected override Task<MangaInfo> ReadSeriesAsync(string html, string url, NetPriority priority, CancellationToken ct) =>
        Task.FromResult(ParseSeries(html, url));

    protected override ChapterInfo ReadChapter(string html, string url) => ParseChapter(html, url);

    /// <summary>Valor de la tabla «Información» («Tipo:», «Estado:»…).</summary>
    private static string? Info(HtmlDoc doc, string label) =>
        doc.Nodes($"//ul[contains(@class,'serie-seo-info')]/li[strong[starts-with(normalize-space(.),'{label}')]]").FirstOrDefault() is { } li
            ? HtmlDoc.Text(li)[(label.Length)..].Trim().TrimStart(':').Trim() is { Length: > 0 } v ? v : null
            : null;

    public static MangaInfo ParseSeries(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var title = doc.First("//h1[contains(@class,'info-title')]")
            ?? throw new SourceException("No se encontró el título en la ficha de LectorManga (¿cambió la web?).");
        var slug = SeriesRegex().Match(new Uri(url).AbsolutePath).Groups["slug"].Value;
        var manga = new MangaInfo(SourceCatalog.LectorManga, url, slug)
        {
            Title = title,
            CoverUrl = doc.First("//meta[@property='og:image']/@content"),
            Description = doc.First("//div[contains(@class,'info-desc-text')]"),
            Type = Info(doc, "Tipo") is { } t && t != "Comics" ? t : null,
            Status = Status(Info(doc, "Estado")),
        };
        foreach (var g in doc.Texts("//div[contains(@class,'genre-chips-wrap')]//span[contains(@class,'v-chip__content')]")) AddGenre(manga, g);
        var scan = Info(doc, "Equipo de traducción");

        var host = new Uri(url).Host;
        foreach (var row in doc.Nodes("//div[@id='chapters-list']/div[@data-chapter-num]"))
        {
            var number = Number(HtmlDoc.Attr(row, "data-chapter-num"));
            var href = doc.Nodes(".//a[@href]", row).Select(a => HtmlDoc.Attr(a, "href")).FirstOrDefault();
            if (number is null || href is null || ChapterRegex().Match(href) is not { Success: true } cm) continue;
            AddVersion(manga, number, null, new MangaVersion($"{cm.Groups["slug"].Value}-{cm.Groups["n"].Value}", $"https://{host}{href}", scan, null, null));
        }
        return manga;
    }

    public static ChapterInfo ParseChapter(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var cm = ChapterRegex().Match(new Uri(url).AbsolutePath);
        var slug = cm.Groups["slug"].Value;
        var chapter = new ChapterInfo(SourceCatalog.LectorManga, url)
        {
            UploadId = $"{slug}-{cm.Groups["n"].Value}",
            ChapterNumber = Number(doc.First("//span[contains(@class,'reader-h1-cap')]") ?? cm.Groups["n"].Value),
            MangaTitle = doc.First("//span[contains(@class,'reader-h1-serie')]"),
            MangaUrl = $"https://{new Uri(url).Host}/comics/{slug}",
            MangaId = slug,
        };
        var index = 0;
        foreach (var src in doc.Nodes("//img[contains(@class,'reader-page-img')]/@src").Select(HtmlDoc.Text).Distinct())
        {
            if (SourceJson.CleanUrl(src) is { } clean) chapter.Pages.Add(new PageInfo(++index, clean));
        }
        return chapter;
    }
}
