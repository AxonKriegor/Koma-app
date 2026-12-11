using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Common;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// AnimeBBG (animebbg.net, foro XenForo con catálogo de obras). Ficha: /obras/{slug}.{id}/; la lista completa de capítulos
/// va en los datos estructurados (JSON-LD ComicSeries → hasPart), y la tabla visible (paginada) aporta fecha y grupo de
/// los más recientes. Capítulo: /obras/{slug}.{id}/leer/{capítulo}/; páginas en &lt;img class="abbgReader-img"&gt;.
/// </summary>
public sealed partial class AnimeBbgSource(IHttpFetcher web, string domain = "animebbg.net")
    : SiteSource(web, SourceCatalog.AnimeBbg, domain)
{
    [GeneratedRegex(@"^/obras/(?<slug>[^/]+)\.(?<id>\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRegex();

    [GeneratedRegex(@"^/obras/(?<slug>[^/]+)\.(?<id>\d+)/leer/(?<ch>\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    [GeneratedRegex(@"cap(?:[ií]tulo|\.)\s*(?<n>\d+(?:[.,]\d+)?)\s*(?::\s*(?<t>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Heading();

    protected override Regex SeriesPath => SeriesRegex();
    protected override Regex ChapterPath => ChapterRegex();
    protected override string SeriesHint => "/obras/…";
    protected override string ChapterHint => "/obras/…/leer/…";

    public override string NormalizeUrl(string url) => base.NormalizeUrl(url).TrimEnd('/') + "/";

    protected override Task<MangaInfo> ReadSeriesAsync(string html, string url, NetPriority priority, CancellationToken ct) =>
        Task.FromResult(ParseSeries(html, url));

    protected override ChapterInfo ReadChapter(string html, string url) => ParseChapter(html, url);

    public static MangaInfo ParseSeries(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var ld = doc.Nodes("//script[@type='application/ld+json']").Select(n => SourceJson.Parse(n.Value))
            .FirstOrDefault(j => j.Items("@type").Any(t => t.Str() == "ComicSeries"));
        var title = ld.Str("name") ?? doc.First("//meta[@property='og:title']/@content")
            ?? throw new SourceException("No se encontró el título en la ficha de AnimeBBG (¿cambió la web?).");
        var sm = SeriesRegex().Match(new Uri(url).AbsolutePath);
        var manga = new MangaInfo(SourceCatalog.AnimeBbg, url, sm.Groups["id"].Value)
        {
            Title = title,
            CoverUrl = ld.Str("image") ?? doc.First("//meta[@property='og:image']/@content"),
            Description = doc.First("//div[contains(@class,'abbgFicha-synopsis')]/div[contains(@class,'bbWrapper')]"),
            Status = Status(doc.First("//span[contains(@class,'abbgChip--status')]")),
            Type = doc.First("//span[contains(@class,'abbgChip--status')]/preceding-sibling::span[@title][1]/@title"),
        };
        manga.Authors.AddRange(ld.Items("author").Select(a => a.Str("name")).OfType<string>());
        manga.Synonyms.AddRange(ld.Items("alternateName").Select(a => a.Str()).OfType<string>().Where(s => s != title));
        foreach (var g in ld.Items("genre").Select(g => g.Str()).OfType<string>()) AddGenre(manga, g);
        foreach (var g in doc.Texts("//span[@class='abbgChip']")) AddGenre(manga, g); // demografía

        foreach (var issue in ld.Items("hasPart"))
        {
            var href = issue.Str("url");
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var u) || ChapterRegex().Match(u.AbsolutePath) is not { Success: true } cm) continue;
            var hm = Heading().Match(issue.Str("name") ?? "");
            var number = Number(issue.Str("issueNumber") ?? (hm.Success ? hm.Groups["n"].Value : null));
            if (number is null) continue;
            var id = cm.Groups["ch"].Value;
            // La tabla visible solo trae la página actual: fecha y grupo cuando están.
            var row = doc.Nodes($"//li[@id='cap-{id}']").FirstOrDefault();
            var date = row is null ? null : SourceJson.Day(doc.First(".//time/@datetime", row));
            var group = row is null ? null : doc.First(".//span[contains(@class,'abbgChRow-meta') and not(contains(@class,'abbgChRow-user'))]", row);
            AddVersion(manga, number, hm.Groups["t"].Value, new MangaVersion(id, href, group is null or "Sin asignar" ? null : group, null, date));
        }
        return manga;
    }

    public static ChapterInfo ParseChapter(string html, string url)
    {
        var doc = new HtmlDoc(html);
        // Acceso anticipado de pago: la web muestra «Capítulo bloqueado» (se desbloquea con Créditos de una cuenta) y una
        // cuenta atrás hasta que queda libre. Koma no compra capítulos: se avisa cuándo se libera.
        if (html.Contains("reader_paywall", StringComparison.Ordinal) || doc.First("//div[contains(@class,'abbgUnlock')]/@data-cost") is not null)
        {
            var free = doc.First("//div[contains(@class,'abbgUnlock-date')]")?.Split(',')[0].Trim();
            throw new SourceException("Capítulo bloqueado en AnimeBBG (acceso anticipado de pago). " +
                (free is { Length: > 0 } ? $"{free}: vuelve a intentarlo desde esa fecha." : "Se libera unos días después: vuelve a intentarlo más adelante."));
        }
        var cm = ChapterRegex().Match(new Uri(url).AbsolutePath);
        var chapter = new ChapterInfo(SourceCatalog.AnimeBbg, url)
        {
            UploadId = cm.Groups["ch"].Value,
            MangaId = cm.Groups["id"].Value,
            MangaUrl = $"https://{new Uri(url).Host}/obras/{cm.Groups["slug"].Value}.{cm.Groups["id"].Value}/",
        };
        // «Air Gear · Cap. 358»
        if (doc.First("//h1[contains(@class,'p-title-value')]") is { } h1)
        {
            var dot = h1.LastIndexOf(" · ", StringComparison.Ordinal);
            chapter.MangaTitle = dot > 0 ? h1[..dot] : h1;
            if (Heading().Match(dot > 0 ? h1[(dot + 3)..] : h1) is { Success: true } hm)
            {
                chapter.ChapterNumber = Number(hm.Groups["n"].Value);
                if (hm.Groups["t"].Success) chapter.ChapterTitle = hm.Groups["t"].Value.Trim();
            }
        }
        var index = 0;
        foreach (var src in doc.Nodes("//img[contains(@class,'abbgReader-img')]/@src").Select(HtmlDoc.Text).Distinct())
        {
            if (SourceJson.CleanUrl(src) is { } clean) chapter.Pages.Add(new PageInfo(++index, clean));
        }
        return chapter;
    }
}
