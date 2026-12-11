using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// LeerCapitulo (leercapitulo.co). Ficha: /manga/{id}/{slug}/, con todos los capítulos (a.lc-chapter-row: número y fecha)
/// y los datos en ul.lc-facts. Capítulo: /leer/{id}/{slug}/{número}/; las páginas son &lt;img data-src&gt; en main#lcPages,
/// en servidores con nombres que cambian.
/// </summary>
public sealed partial class LeerCapituloSource(IHttpFetcher web, string domain = "leercapitulo.co")
    : SiteSource(web, SourceCatalog.LeerCapitulo, domain)
{
    [GeneratedRegex(@"^/manga/(?<id>[a-z0-9]+)/(?<slug>[^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRegex();

    [GeneratedRegex(@"^/leer/(?<id>[a-z0-9]+)/(?<slug>[^/]+)/(?<n>\d+(?:\.\d+)?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    protected override Regex SeriesPath => SeriesRegex();
    protected override Regex ChapterPath => ChapterRegex();
    protected override string SeriesHint => "/manga/…";
    protected override string ChapterHint => "/leer/…";

    /// <summary>El sitio usa www. y barra final.</summary>
    public override string NormalizeUrl(string url) => $"https://www.{Domain}{new Uri(url.Trim()).AbsolutePath.TrimEnd('/')}/";

    protected override Task<MangaInfo> ReadSeriesAsync(string html, string url, NetPriority priority, CancellationToken ct) =>
        Task.FromResult(ParseSeries(html, url));

    protected override ChapterInfo ReadChapter(string html, string url) => ParseChapter(html, url);

    public static MangaInfo ParseSeries(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var h1 = doc.Nodes("//article//h1").FirstOrDefault()
            ?? throw new SourceException("No se encontró el título en la ficha de LeerCapitulo (¿cambió la web?).");
        var sm = SeriesRegex().Match(new Uri(url).AbsolutePath);
        var manga = new MangaInfo(SourceCatalog.LeerCapitulo, url, sm.Groups["id"].Value)
        {
            Title = HtmlDoc.Text(h1).TrimEnd('.'),
            CoverUrl = Absolute(doc.First("//div[contains(@class,'lc-cover-lg')]//img/@src"), url),
        };
        if (doc.First("following-sibling::p[1]", h1) is { } alt)
            manga.Synonyms.AddRange(alt.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(20));
        foreach (var li in doc.Nodes("//ul[contains(@class,'lc-facts')]/li"))
        {
            var key = doc.First("span[@class='k']", li) ?? "";
            var value = HtmlDoc.Text(li)[Math.Min(key.Length, HtmlDoc.Text(li).Length)..].Trim();
            switch (key)
            {
                case "Estado": manga.Status = Status(value); break;
                case "Tipo": manga.Type = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant()); break;
                case "Autor": manga.Authors.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "Dibujo": manga.Artists.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
            }
        }
        foreach (var g in doc.Texts("//article//a[contains(@class,'badge')]")) AddGenre(manga, g);

        foreach (var a in doc.Nodes("//div[@id='chapterList']/a[contains(@class,'lc-chapter-row')]"))
        {
            var href = HtmlDoc.Attr(a, "href");
            if (href is null || ChapterRegex().Match(href) is not { Success: true } cm) continue;
            var number = Number(doc.First("span[@class='n']", a) ?? cm.Groups["n"].Value);
            if (number is null) continue;
            AddVersion(manga, number, null, new MangaVersion($"{cm.Groups["id"].Value}-{cm.Groups["n"].Value}", Absolute(href, url)!, null, null,
                SourceJson.Day(doc.First("span[@class='d']", a))));
        }
        return manga;
    }

    public static ChapterInfo ParseChapter(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var cm = ChapterRegex().Match(new Uri(url).AbsolutePath);
        var chapter = new ChapterInfo(SourceCatalog.LeerCapitulo, url)
        {
            UploadId = $"{cm.Groups["id"].Value}-{cm.Groups["n"].Value}",
            ChapterNumber = Number(cm.Groups["n"].Value),
            MangaId = cm.Groups["id"].Value,
        };
        if (doc.Nodes("//a[contains(@class,'lc-rbtn--title')]").FirstOrDefault() is { } back)
        {
            chapter.MangaTitle = HtmlDoc.Text(back).TrimStart('‹', ' ').TrimEnd('.');
            chapter.MangaUrl = Absolute(HtmlDoc.Attr(back, "href"), url);
        }
        var index = 0;
        foreach (var img in doc.Nodes("//main[@id='lcPages']//img"))
        {
            if (SourceJson.CleanUrl(HtmlDoc.Attr(img, "data-src") ?? HtmlDoc.Attr(img, "src")) is { } clean && chapter.Pages.All(p => p.ImageUrl != clean))
                chapter.Pages.Add(new PageInfo(++index, clean));
        }
        return chapter;
    }
}
